using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

using TaskForge.Diagnostics;
using TaskForge.SDK;
using TaskForge.SDK.Jobs;

namespace TaskForge.AI.Agent;

internal static class JobReplay
{
    internal const string Command = "replay";

    private static readonly JsonSerializerOptions ResponseOptions = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false
    };

    internal static async Task<int> RunAsync(HttpClient http, TaskForgeClientOptions options, Guid sourceJobId, TextReader input, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        TaskForgeClient client = new(http, options);
        string applicationId = client.ApplicationId;
        JobReadTools tools = new(client, sourceJobId);
        JobEvidence source;
        try
        {
            source = await tools.ReadJobAsync(cancellationToken);
        }
        catch (JobReadException exception)
        {
            error.WriteLine(exception.Message);
            return 1;
        }

        if (source.Status is not (JobStatus.DeadLettered or JobStatus.Cancelled))
        {
            error.WriteLine("Replay requires a DeadLettered or Cancelled source job.");
            return 1;
        }

        string approval = $"REPLAY {applicationId} {sourceJobId:D}";
        output.WriteLine($"Replay job {sourceJobId:D} ({source.Status}) in application {applicationId}?");
        output.WriteLine("This creates a new job with the original payload and no scheduledAtUtc. It may run immediately and repeat business effects.");
        output.WriteLine($"Type {approval} to approve once, or press Enter to decline.");
        await output.FlushAsync(cancellationToken);
        string? answer = await Task.Run(input.ReadLine, cancellationToken).WaitAsync(cancellationToken);
        if (!string.Equals(answer, approval, StringComparison.Ordinal))
        {
            error.WriteLine("Replay declined. No replay was submitted.");
            return 1;
        }

        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(options.RequestTimeout);
        using HttpRequestMessage request = new(HttpMethod.Post, new Uri(options.BaseUrl, $"/api/jobs/{sourceJobId:D}/retry"))
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new ByteArrayContent([])
        };
        // .NET can resend a bodyless HTTP/1.1 request when the peer closes without returning headers.
        request.Headers.ExpectContinue = false;
        request.Headers.ConnectionClose = true;
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode == HttpStatusCode.Created)
            {
                ReplayCreation? result = await response.Content.ReadFromJsonAsync<ReplayCreation>(ResponseOptions, deadline.Token);
                if (result is not null && result.Id != Guid.Empty && result.Id != sourceJobId
                    && string.Equals(result.ApplicationId, applicationId, StringComparison.Ordinal)
                    && response.Headers.Location?.OriginalString == $"/api/jobs/{result.Id:D}")
                {
                    output.WriteLine(JsonSerializer.Serialize(new { applicationId, sourceJobId, newJobId = result.Id, outcome = "Accepted" }, ResponseOptions));
                    return 0;
                }
            }
            else if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                or HttpStatusCode.NotFound or HttpStatusCode.Conflict)
            {
                error.WriteLine($"TaskForge rejected the replay (HTTP {(int)response.StatusCode}).");
                return 1;
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
        }

        error.WriteLine($"Replay outcome unknown for job {sourceJobId:D} in application {applicationId}. Inspect recent jobs in that application before approving another replay.");
        return cancellationToken.IsCancellationRequested ? 130 : 1;
    }

    private sealed record ReplayCreation(Guid Id, string ApplicationId);
}
