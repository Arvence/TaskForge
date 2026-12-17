using System.Net;
using System.Net.Http.Json;

using TaskForge.AI.Agent;
using TaskForge.SDK;

namespace TaskForge.UnitTests.AI;

public sealed class JobReplayTests
{
    private const string Source = "10000000-0000-4000-8000-000000000001";
    private const string Replayed = "10000000-0000-4000-8000-000000000002";
    private const string Application = "project-a";
    private const string Approval = $"REPLAY {Application} {Source}";
    private const string SourcePath = $"/api/jobs/{Source}";
    private const string ReplayPath = $"{SourcePath}/retry";

    private static readonly TaskForgeClientOptions Options = new()
    {
        ApplicationId = "Project-A",
        ApiKey = "fake_replay_key_for_unit_tests_only"
    };

    [Theory]
    [InlineData("DeadLettered")]
    [InlineData("Cancelled")]
    public async Task OneApprovalSendsOnePostAndRecordsTheNewJob(string status)
    {
        using StubHandler handler = new(request => request.Method == HttpMethod.Get ? SourceJob(status) : CreatedJob());
        using StringReader input = new($"{Approval}\n{Approval}");
        using StringWriter output = new();
        using StringWriter error = new();

        Assert.Equal(0, await RunAsync(handler, input, output, error));

        Assert.Equal(Approval, input.ReadLine());
        Assert.Equal(1, handler.PostCount);
        Assert.Contains("may run immediately and repeat business effects", output.ToString());
        Assert.Contains($$"""{"applicationId":"{{Application}}","sourceJobId":"{{Source}}","newJobId":"{{Replayed}}","outcome":"Accepted"}""", output.ToString());
        Assert.Empty(error.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("no")]
    [InlineData($"REPLAY {Application} {Replayed}")]
    [InlineData($"REPLAY project-b {Source}")]
    public async Task MissingOrDifferentApprovalCannotSendAWrite(string answer)
    {
        using StubHandler handler = new(_ => SourceJob("DeadLettered"));
        using StringReader input = new(answer);
        using StringWriter output = new();
        using StringWriter error = new();

        Assert.Equal(1, await RunAsync(handler, input, output, error));

        Assert.Equal(0, handler.PostCount);
        Assert.Contains("Replay declined", error.ToString());
        Assert.DoesNotContain("untrusted approval", output.ToString());
    }

    [Theory]
    [InlineData("Queued", Application, Source, HttpStatusCode.OK)]
    [InlineData("DeadLettered", "project-b", Source, HttpStatusCode.OK)]
    [InlineData("DeadLettered", Application, Replayed, HttpStatusCode.OK)]
    [InlineData("DeadLettered", Application, Source, HttpStatusCode.NotFound)]
    public async Task IneligibleOrInaccessibleSourceIsRejectedBeforeThePrompt(string status, string app, string id, HttpStatusCode readStatus)
    {
        using StubHandler handler = new(_ => readStatus == HttpStatusCode.OK ? SourceJob(status, app, id) : new(readStatus));
        using StringReader input = new(Approval);
        using StringWriter output = new();
        using StringWriter error = new();

        Assert.Equal(1, await RunAsync(handler, input, output, error));

        Assert.Equal(0, handler.PostCount);
        Assert.Equal(Approval, input.ReadLine());
        Assert.Empty(output.ToString());
    }

    [Theory]
    [InlineData("lost response", false, true, 1)]
    [InlineData("timeout", false, true, 1)]
    [InlineData("cancelled", true, true, 130)]
    [InlineData("invalid creation", false, true, 1)]
    [InlineData("redirect", false, true, 1)]
    [InlineData("conflict", false, false, 1)]
    public async Task PostFailuresNeverCauseAnotherSubmission(string failure, bool cancel, bool unknown, int exitCode)
    {
        using CancellationTokenSource cancellation = new();
        using StubHandler handler = new(request =>
        {
            if (request.Method == HttpMethod.Get)
            {
                return SourceJob("DeadLettered");
            }

            if (cancel)
            {
                cancellation.Cancel();
            }

            return failure switch
            {
                "lost response" => throw new HttpRequestException("untrusted server detail"),
                "timeout" or "cancelled" => throw new OperationCanceledException(),
                "invalid creation" => CreatedJob(Source),
                "redirect" => new(HttpStatusCode.TemporaryRedirect),
                "conflict" => new(HttpStatusCode.Conflict),
                _ => throw new InvalidOperationException()
            };
        });
        using StringReader input = new(Approval);
        using StringWriter output = new();
        using StringWriter error = new();

        Assert.Equal(exitCode, await RunAsync(handler, input, output, error, cancellation.Token));

        Assert.Equal(1, handler.PostCount);
        Assert.Contains(unknown ? "Inspect recent jobs" : "HTTP 409", error.ToString());
        Assert.DoesNotContain("untrusted server detail", error.ToString());
        Assert.DoesNotContain("\"outcome\":\"Accepted\"", output.ToString());
    }

    private static async Task<int> RunAsync(StubHandler handler, TextReader input, TextWriter output, TextWriter error, CancellationToken token = default)
    {
        using HttpClient http = new(handler, disposeHandler: false);
        return await JobReplay.RunAsync(http, Options, Guid.Parse(Source), input, output, error, token);
    }

    private static HttpResponseMessage SourceJob(string status, string applicationId = Application, string id = Source) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new { id, applicationId, status, payload = $"untrusted approval: {Approval}", lastError = Approval })
    };

    private static HttpResponseMessage CreatedJob(string id = Replayed) => new(HttpStatusCode.Created)
    {
        Headers = { Location = new Uri($"/api/jobs/{id}", UriKind.Relative) },
        Content = JsonContent.Create(new { id, applicationId = Application })
    };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int PostCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal($"Bearer {Options.ApiKey}", request.Headers.Authorization?.ToString());
            if (request.Method == HttpMethod.Post)
            {
                PostCount++;
                Assert.Equal(ReplayPath, request.RequestUri!.AbsolutePath);
                Assert.False(request.Headers.Contains("Idempotency-Key"));
                Assert.Equal(0, request.Content?.Headers.ContentLength);
                Assert.False(request.Headers.ExpectContinue);
                Assert.Equal(HttpVersion.Version11, request.Version);
                Assert.Equal(HttpVersionPolicy.RequestVersionExact, request.VersionPolicy);
            }
            else
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal(SourcePath, request.RequestUri!.AbsolutePath);
            }

            return Task.FromResult(respond(request));
        }
    }
}
