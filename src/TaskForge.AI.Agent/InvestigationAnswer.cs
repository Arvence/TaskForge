using System.Text.Json;
using System.Text.Json.Serialization;

using TaskForge.Diagnostics;
using TaskForge.SDK.Jobs;

namespace TaskForge.AI.Agent;

internal static class InvestigationAnswer
{
    private static readonly JsonSerializerOptions AnswerOptions = new(JobReadResult.JsonOptions)
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static object CreateFormat(bool includeAttemptNumber)
    {
        Dictionary<string, object> properties = new()
        {
            ["focus"] = new { type = "string", @enum = new[] { "summary", "status", "retries", "attempts", "cause" } }
        };
        if (includeAttemptNumber)
        {
            properties["attemptNumber"] = new { type = "integer", minimum = 1 };
        }

        return new { type = "object", properties, required = new[] { "focus" }, additionalProperties = false };
    }

    public static bool Write(string? content, JobEvidence? job, IReadOnlyList<AttemptEvidence>? attempts, TextWriter output)
    {
        Answer? answer;
        try
        {
            string? json = content?.Trim();
            if (json is not null && json.StartsWith("```json\n", StringComparison.Ordinal) && json.EndsWith("\n```", StringComparison.Ordinal))
            {
                json = json[8..^4];
            }
            answer = json is null ? null : JsonSerializer.Deserialize<Answer>(json, AnswerOptions);
        }
        catch (JsonException)
        {
            answer = null;
        }

        AttemptEvidence? attempt = answer?.AttemptNumber is { } number
            ? attempts?.FirstOrDefault(item => item.AttemptNumber == number)
            : attempts?.MaxBy(item => item.AttemptNumber);

        if (job is not null)
        {
            output.WriteLine($"[Evidence] Job {job.JobId:D} has status {job.Status}. Recorded retry count {job.RetryCount}, limit {job.MaxRetries}.");
        }
        if (attempt is not null)
        {
            output.WriteLine($"[Evidence] Attempt {attempt.AttemptNumber} ({attempt.AttemptId:D}) recorded {attempt.Outcome}. Deadline {attempt.DeadlineAtUtc:O}.");
            if (attempt.FailureCategory is { } category)
            {
                output.WriteLine($"[Evidence] Recorded failure category for attempt {attempt.AttemptNumber} is {category}.");
            }
            if (attempt.WorkerFailure is { } workerFailure)
            {
                output.WriteLine($"[Evidence] Worker log for attempt {attempt.AttemptNumber} ({attempt.AttemptId:D}) at {workerFailure.RecordedAtUtc:O} recorded {workerFailure.Reason}.");
            }
        }
        else if (attempts is { Count: 0 })
        {
            output.WriteLine("[Evidence] TaskForge returned an empty attempt history.");
        }

        if (answer?.Focus is not { } focus
            || (answer.Status.HasValue && answer.Status != job?.Status)
            || (answer.RetryCount.HasValue && answer.RetryCount != job?.RetryCount)
            || (answer.MaxRetries.HasValue && answer.MaxRetries != job?.MaxRetries)
            || (answer.ScheduledAtUtc.HasValue && answer.ScheduledAtUtc != job?.ScheduledAtUtc)
            || (answer.NextRetryAtUtc.HasValue && answer.NextRetryAtUtc != job?.NextRetryAtUtc)
            || (answer.AttemptNumber.HasValue && attempt is null)
            || (answer.Outcome.HasValue && answer.Outcome != attempt?.Outcome)
            || (answer.Cause is not null && !answer.Cause.Equals("unknown", StringComparison.OrdinalIgnoreCase)))
        {
            output.WriteLine("[Diagnosis] The model response could not be verified against the job evidence.");
            output.WriteLine("[Next step] Ask a narrower question or run diagnose for this job.");
            return false;
        }

        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        JobDiagnosis? baseline = job is not null && attempts is not null ? JobDiagnostics.Analyze(job, attempts, nowUtc) : null;
        var wait = job is not null && baseline is null ? JobDiagnostics.DescribeWait(job, nowUtc) : null;
        string? diagnosis = focus switch
        {
            Focus.Status when job is not null => $"TaskForge reports {job.Status}.",
            Focus.Retries when job is not null => $"The recorded retry count is {job.RetryCount} with a limit of {job.MaxRetries}.",
            Focus.Attempts when attempt is not null => $"Attempt {attempt.AttemptNumber} recorded {attempt.Outcome}. The history contains {attempts!.Count} attempt(s).",
            Focus.Attempts when attempts is { Count: 0 } => "TaskForge has recorded no attempts for this job.",
            Focus.Cause when attempt?.WorkerFailure is not null => WorkerFailureEvidence.ReportEntryCountDescription,
            Focus.Cause when job is not null || attempts is not null => "The underlying cause is unknown from the available records.",
            Focus.Summary when baseline is not null => baseline.Summary,
            Focus.Summary when wait is { } timing => timing.Summary,
            Focus.Summary when job is not null => $"TaskForge reports {job.Status}. The attempt history was unavailable to confirm why.",
            Focus.Summary when attempt is not null => $"The latest attempt recorded {attempt.Outcome}. The current job status was unavailable.",
            _ => null
        };

        if (diagnosis is null)
        {
            output.WriteLine("[Diagnosis] The requested evidence is unavailable.");
            output.WriteLine("[Next step] Check the local TaskForge connection or ask about another field of this job.");
            return false;
        }

        string summary = baseline?.Summary ?? wait?.Summary ?? diagnosis;
        output.WriteLine($"[Diagnosis] {summary}");
        if (summary != diagnosis)
        {
            output.WriteLine($"[Answer] {diagnosis}");
        }
        string? uncertainty = focus == Focus.Cause && attempt?.WorkerFailure is not null ? null : baseline?.Uncertainty;
        if (focus == Focus.Attempts && attempt?.Outcome == JobAttemptOutcome.TimedOut)
        {
            uncertainty = "The cause of the timeout is unknown from job and attempt records.";
        }
        if (uncertainty is not null)
        {
            output.WriteLine($"[Uncertainty] {uncertainty}");
        }
        string nextStep = focus switch
        {
            Focus.Cause when attempt?.WorkerFailure is not null => WorkerFailureEvidence.ReportEntryCountNextStep,
            Focus.Attempts when attempt is not null => "Use the cited attempt ID and timestamps to inspect worker logs.",
            _ => baseline?.NextStep ?? wait?.NextStep ?? "Check the recorded job status and attempt history for additional evidence."
        };
        output.WriteLine($"[Next step] {nextStep}");
        return true;
    }

    private enum Focus { Summary, Status, Retries, Attempts, Cause }

    private sealed record Answer(Focus? Focus, JobStatus? Status, int? RetryCount, int? MaxRetries, int? AttemptNumber, JobAttemptOutcome? Outcome, string? Cause, DateTimeOffset? ScheduledAtUtc, DateTimeOffset? NextRetryAtUtc);
}
