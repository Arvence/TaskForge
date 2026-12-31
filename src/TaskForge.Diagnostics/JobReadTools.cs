using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

using TaskForge.SDK;
using TaskForge.SDK.Jobs;

namespace TaskForge.Diagnostics;

internal sealed class JobReadTools
{
    public const string GetJob = "get_job";
    public const string GetAttempts = "get_attempts";

    private readonly TaskForgeClient client;
    private readonly Guid jobId;
    private readonly SampleWorkerLog? workerLog;

    public JobReadTools(TaskForgeClient client, Guid jobId, SampleWorkerLog? workerLog = null)
    {
        if (jobId == Guid.Empty)
        {
            throw new ArgumentException("A nonempty job ID is required.", nameof(jobId));
        }

        this.client = client;
        this.jobId = jobId;
        this.workerLog = workerLog;
    }

    public async Task<JobReadResult> InvokeAsync(string tool, JsonElement arguments, CancellationToken cancellationToken)
    {
        ValidateCall(tool, arguments);
        JobEvidence job = await ReadJobAsync(cancellationToken);
        return tool == GetJob
            ? new JobReadResult(Job: job)
            : new JobReadResult(Attempts: await ReadAttemptsAsync(cancellationToken));
    }

    internal Guid JobId => jobId;

    internal void ValidateCall(string? tool, JsonElement arguments)
    {
        if (tool is not (GetJob or GetAttempts))
        {
            throw new ArgumentException("Unknown read tool.", nameof(tool));
        }

        if (arguments.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("The tool requires a JSON object with only jobId.", nameof(arguments));
        }

        JsonElement.ObjectEnumerator properties = arguments.EnumerateObject();
        if (!properties.MoveNext()
            || !properties.Current.NameEquals("jobId")
            || properties.Current.Value.ValueKind != JsonValueKind.String
            || !properties.Current.Value.TryGetGuid(out Guid requestedJobId)
            || requestedJobId != jobId
            || properties.MoveNext())
        {
            throw new ArgumentException("The tool requires only the selected jobId.", nameof(arguments));
        }
    }

    internal async Task<(JobEvidence Job, IReadOnlyList<AttemptEvidence>? Attempts)> ReadInvestigationAsync(CancellationToken cancellationToken)
    {
        JobEvidence job = await ReadJobAsync(cancellationToken);
        try
        {
            return (job, await ReadAttemptsAsync(cancellationToken));
        }
        catch (JobReadException exception) when (exception.StatusCode is null || (int)exception.StatusCode >= 500)
        {
            return (job, null);
        }
    }

    internal async Task<JobEvidence> ReadJobAsync(CancellationToken cancellationToken)
    {
        JobResponse job = await ReadAsync(client.GetJobAsync, cancellationToken);
        if (job.Id != jobId || !string.Equals(job.ApplicationId, client.ApplicationId, StringComparison.Ordinal))
        {
            throw new JobReadException(HttpStatusCode.NotFound);
        }

        return new JobEvidence(job.Id, job.Status, job.RetryCount, job.MaxRetries, job.TimeoutSeconds, job.CancellationRequested,
            job.ScheduledAtUtc, job.NextRetryAtUtc, job.StartedAtUtc, job.CompletedAtUtc);
    }

    private async Task<IReadOnlyList<AttemptEvidence>> ReadAttemptsAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<JobAttemptResponse> attempts = await ReadAsync(client.GetAttemptsAsync, cancellationToken);
        List<AttemptEvidence> evidence = new(attempts.Count);
        foreach (JobAttemptResponse attempt in attempts)
        {
            if (attempt is null || attempt.JobId != jobId || attempt.AttemptId == Guid.Empty)
            {
                throw new JobReadException("TaskForge returned invalid attempt evidence for the selected job.");
            }

            AttemptFailureCategory? category = attempt.Outcome is JobAttemptOutcome.Failed or JobAttemptOutcome.PermanentlyFailed
                ? CategoryFor(attempt.ErrorCode)
                : null;
            evidence.Add(new AttemptEvidence(attempt.AttemptId, attempt.AttemptNumber, attempt.Outcome, attempt.StartedAtUtc, attempt.FinishedAtUtc, attempt.DeadlineAtUtc, category));
        }

        if (workerLog is not null)
        {
            await workerLog.AddEvidenceAsync(client.ApplicationId, jobId, evidence, cancellationToken);
        }

        return evidence;
    }

    private static AttemptFailureCategory CategoryFor(string? code) => code?.Trim().ToLowerInvariant() switch
    {
        "invalidpayload" => AttemptFailureCategory.InvalidPayload,
        "unsupportedjobtype" => AttemptFailureCategory.UnsupportedJobType,
        "nonretryablejobexception" => AttemptFailureCategory.NonRetryableFailure,
        _ => AttemptFailureCategory.Unknown
    };

    private async Task<T> ReadAsync<T>(Func<Guid, CancellationToken, Task<T>> read, CancellationToken cancellationToken)
    {
        try
        {
            return await read(jobId, cancellationToken);
        }
        catch (TaskForgeApiException exception) when (exception.StatusCode is { } statusCode)
        {
            throw new JobReadException(statusCode);
        }
        catch (TimeoutException)
        {
            throw new JobReadException("The TaskForge read timed out.");
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException)
        {
            throw new JobReadException("Could not read job evidence from the local TaskForge API.");
        }
    }
}

internal sealed record JobReadResult(JobEvidence? Job = null, IReadOnlyList<AttemptEvidence>? Attempts = null)
{
    public static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };
}

internal sealed record JobEvidence(Guid JobId, JobStatus Status, int RetryCount, int MaxRetries, int TimeoutSeconds, bool CancellationRequested, DateTimeOffset? ScheduledAtUtc, DateTimeOffset? NextRetryAtUtc, DateTimeOffset? StartedAtUtc, DateTimeOffset? CompletedAtUtc);

internal sealed record AttemptEvidence(Guid AttemptId, int AttemptNumber, JobAttemptOutcome Outcome, DateTimeOffset StartedAtUtc, DateTimeOffset? FinishedAtUtc, DateTimeOffset DeadlineAtUtc, AttemptFailureCategory? FailureCategory = null, WorkerFailureEvidence? WorkerFailure = null);

internal enum AttemptFailureCategory
{
    InvalidPayload,
    UnsupportedJobType,
    NonRetryableFailure,
    Unknown
}

internal sealed class JobReadException : Exception
{
    public JobReadException(string message) : base(message)
    {
    }

    public JobReadException(HttpStatusCode statusCode) : base($"TaskForge job read failed (HTTP {(int)statusCode}).")
    {
        StatusCode = statusCode;
    }

    public HttpStatusCode? StatusCode { get; }
}
