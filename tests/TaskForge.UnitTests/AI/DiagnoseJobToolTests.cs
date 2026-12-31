using System.Net;
using System.Text;
using System.Text.Json;

using ModelContextProtocol;
using ModelContextProtocol.Protocol;

using TaskForge.Diagnostics;
using TaskForge.MCP;
using TaskForge.SDK;

namespace TaskForge.UnitTests.AI;

public sealed class DiagnoseJobToolTests
{
    private static readonly Guid JobId = Guid.Parse("10000000-0000-4000-8000-000000000001");

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"jobId":3}""")]
    [InlineData("""{"jobId":"not-a-guid"}""")]
    [InlineData("""{"jobId":"00000000-0000-0000-0000-000000000000"}""")]
    [InlineData("""{"jobId":"10000000-0000-4000-8000-000000000001","applicationId":"other"}""")]
    public async Task InvalidArgumentsCannotReachTaskForge(string arguments)
    {
        using HttpClient http = new(new StubHandler(_ => throw new InvalidOperationException("Unexpected TaskForge request.")));
        CallToolRequestParams request = new()
        {
            Name = "diagnose_job",
            Arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(arguments)
        };

        CallToolResult result = await DiagnoseJobTool.CallAsync(Client(http), request, CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Null(result.StructuredContent);
        Assert.Equal("Provide only jobId as a nonempty GUID.", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    [Fact]
    public async Task UnknownToolCannotReachTaskForge()
    {
        using HttpClient http = new(new StubHandler(_ => throw new InvalidOperationException("Unexpected TaskForge request.")));
        CallToolRequestParams request = new() { Name = "replay_job" };

        await Assert.ThrowsAsync<McpProtocolException>(async () => await DiagnoseJobTool.CallAsync(Client(http), request, CancellationToken.None));
    }

    [Theory]
    [InlineData("Queued", "scheduled to become eligible for assignment")]
    [InlineData("DeadLettered", "The worker reported an unsupported job type.")]
    public async Task ToolReturnsTheSameSanitizedDiagnosisAsDirectCSharp(string status, string explanation)
    {
        DateTimeOffset? scheduledAtUtc = status == "Queued" ? DateTimeOffset.UtcNow.AddHours(1) : null;
        string job = JsonSerializer.Serialize(new { id = JobId, applicationId = "diagnostics", status, scheduledAtUtc, payload = "sensitive marker" });
        string attempts = status == "Queued" ? "[]" : $$"""
            [{"jobId":"{{JobId}}","attemptId":"10000000-0000-4000-8000-000000000011","attemptNumber":1,
              "outcome":"PermanentlyFailed","errorCode":"unsupportedjobtype","errorMessage":"sensitive marker"}]
            """;
        using HttpClient http = new(new StubHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            return Json(request.RequestUri!.AbsolutePath.EndsWith("/attempts", StringComparison.Ordinal) ? attempts : job);
        }));
        TaskForgeClient client = Client(http);

        JobDiagnosis direct = await JobDiagnostics.DiagnoseAsync(new JobReadTools(client, JobId), CancellationToken.None);
        CallToolResult result = await DiagnoseJobTool.CallAsync(client, Request(), CancellationToken.None);

        Assert.False(result.IsError ?? false);
        string expected = JsonSerializer.Serialize(direct, JobReadResult.JsonOptions);
        Assert.Equal(expected, result.StructuredContent?.GetRawText());
        Assert.Equal(expected, Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        Assert.Contains(explanation, direct.Summary);
        Assert.DoesNotContain("sensitive marker", expected);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task FailedReadsReturnASanitizedToolError(HttpStatusCode status)
    {
        using HttpClient http = new(new StubHandler(_ => Json("""{"detail":"sensitive server detail"}""", status)));

        CallToolResult result = await DiagnoseJobTool.CallAsync(Client(http), Request(), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Null(result.StructuredContent);
        Assert.Equal($"TaskForge job read failed (HTTP {(int)status}).", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    private static CallToolRequestParams Request() => new()
    {
        Name = "diagnose_job",
        Arguments = new Dictionary<string, JsonElement> { ["jobId"] = JsonSerializer.SerializeToElement(JobId) }
    };

    private static TaskForgeClient Client(HttpClient http) =>
        new(http, new TaskForgeClientOptions { ApplicationId = "diagnostics", ApiKey = "fake_diagnostic_api_key_for_tests" });

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(send(request));
    }
}
