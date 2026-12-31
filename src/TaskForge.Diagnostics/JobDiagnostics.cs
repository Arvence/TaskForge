using TaskForge.SDK.Jobs;

namespace TaskForge.Diagnostics;

internal static class JobDiagnostics
{
    public const string Command = "diagnose";

    public static async Task<JobDiagnosis> DiagnoseAsync(JobReadTools tools, CancellationToken cancellationToken)
    {
        (JobEvidence job, IReadOnlyList<AttemptEvidence>? attempts) = await tools.ReadInvestigationAsync(cancellationToken);
        return Analyze(job, attempts, DateTimeOffset.UtcNow);
    }

    internal static JobDiagnosis Analyze(JobEvidence job, IReadOnlyList<AttemptEvidence>? attempts, DateTimeOffset nowUtc)
    {
        AttemptEvidence? latest = attempts?.MaxBy(attempt => attempt.AttemptNumber);
        var wait = DescribeWait(job, nowUtc);

        JobDiagnosis Result(DiagnosisReason reason, string summary, string nextStep, string? uncertainty = null) =>
            new(reason, summary, job, latest, uncertainty, nextStep);

        JobDiagnosis Conflicting(string uncertainty) => Result(DiagnosisReason.ConflictingEvidence,
            "The job and attempt records disagree.", "Read the job and its attempts again to confirm the latest state.", uncertainty);

        if (attempts is null)
        {
            return Result(DiagnosisReason.InsufficientEvidence, wait?.Summary ?? $"TaskForge reports {job.Status}.",
                "Check TaskForge connectivity and read the attempt history again.", "Attempt history could not be verified.");
        }

        if (latest is null && (job.StartedAtUtc.HasValue || job.Status is JobStatus.Processing or JobStatus.Completed or JobStatus.DeadLettered or JobStatus.Retrying))
        {
            return Result(DiagnosisReason.InsufficientEvidence, $"TaskForge reports {job.Status} and returned an empty attempt history.",
                "Read the attempt history again and check TaskForge and worker logs if it stays empty.", "The recorded status has no attempt evidence to explain it.");
        }

        if (latest is not null && !AgreesWithJob(job, latest))
        {
            return Conflicting("The latest attempt outcome or start time conflicts with the job record.");
        }

        string? underlyingCause = latest?.Outcome switch
        {
            JobAttemptOutcome.TimedOut => "The cause of the timeout is unknown from job and attempt records.",
            JobAttemptOutcome.PermanentlyFailed or JobAttemptOutcome.Failed or JobAttemptOutcome.Abandoned =>
                "The underlying cause is unknown from the recorded attempt outcome.",
            _ => null
        };

        string WithFailureCategory(string summary) => latest?.FailureCategory switch
        {
            AttemptFailureCategory.InvalidPayload => $"{summary} The worker reported an invalid job payload.",
            AttemptFailureCategory.UnsupportedJobType => $"{summary} The worker reported an unsupported job type.",
            AttemptFailureCategory.NonRetryableFailure => $"{summary} The worker classified the failure as non-retryable.",
            _ => summary
        };

        if (job.Status == JobStatus.DeadLettered && latest is { Outcome: JobAttemptOutcome.PermanentlyFailed, WorkerFailure: not null })
        {
            return Result(DiagnosisReason.PermanentFailure, $"The latest attempt was recorded as a permanent failure and the job was dead-lettered. {WorkerFailureEvidence.ReportEntryCountDescription}",
                WorkerFailureEvidence.ReportEntryCountNextStep);
        }

        return job.Status switch
        {
            JobStatus.DeadLettered when latest?.Outcome == JobAttemptOutcome.PermanentlyFailed =>
                Result(DiagnosisReason.PermanentFailure, WithFailureCategory("The latest attempt was recorded as a permanent failure and the job was dead-lettered."),
                    "Inspect the worker logs for the cited attempt and correct the cause before running it again.", underlyingCause),
            JobStatus.DeadLettered when job.RetryCount > job.MaxRetries =>
                Result(DiagnosisReason.RetriesExhausted, WithFailureCategory("The job exhausted its retry budget and was dead-lettered."),
                    latest?.Outcome == JobAttemptOutcome.TimedOut
                        ? "Inspect the worker logs around the cited attempt deadline."
                        : "Inspect the worker logs for the cited attempt before running the job again.", underlyingCause),
            JobStatus.DeadLettered => Conflicting("The latest outcome and retry counters do not explain the dead-letter transition."),
            JobStatus.Completed => Result(DiagnosisReason.Completed, "TaskForge recorded a successful job completion.",
                "Use the job ID to inspect the result in the owning application."),
            JobStatus.Cancelled => Result(DiagnosisReason.Cancelled, "TaskForge recorded the job as cancelled.",
                "Check the cancellation with the operator or owning application before running the job again."),
            _ => Result(DiagnosisReason.Active, WithFailureCategory(wait?.Summary ?? $"The job is {job.Status}."),
                wait?.NextStep ?? "Check the job timing and recheck its status as processing continues.", underlyingCause)
        };
    }

    internal static (string Summary, string NextStep)? DescribeWait(JobEvidence job, DateTimeOffset nowUtc) => job.Status switch
    {
        JobStatus.Queued when job.ScheduledAtUtc is { } scheduled && scheduled > nowUtc =>
            ($"The job is Queued and scheduled to become eligible for assignment at {scheduled.UtcDateTime:O}.", "Check the job again at or after the scheduled time."),
        JobStatus.Queued when job.ScheduledAtUtc is { } scheduled =>
            ($"The scheduled time ({scheduled.UtcDateTime:O}) has been reached. The job is Queued and eligible for assignment.", "Check for an assignment from a compatible worker."),
        JobStatus.Retrying when job.NextRetryAtUtc is { } retry && retry > nowUtc =>
            ($"The job is Retrying and will become eligible for retry at {retry.UtcDateTime:O}.", "Check the job again at or after the next retry time."),
        JobStatus.Retrying when job.NextRetryAtUtc is { } retry =>
            ($"The retry time ({retry.UtcDateTime:O}) has been reached. The job is Retrying and eligible for retry.", "Check for a new assignment from a compatible worker."),
        JobStatus.Retrying => ("The job is Retrying. The job record has no next retry time.", "Refresh the job to check its retry timing."),
        _ => null
    };

    private static bool AgreesWithJob(JobEvidence job, AttemptEvidence attempt)
    {
        if (job.StartedAtUtc is { } startedAt && startedAt != attempt.StartedAtUtc)
        {
            return false;
        }

        bool retryableOutcome = attempt.Outcome is JobAttemptOutcome.Failed or JobAttemptOutcome.TimedOut or JobAttemptOutcome.Abandoned;
        return job.Status switch
        {
            JobStatus.Queued or JobStatus.Retrying => retryableOutcome,
            JobStatus.Processing => attempt.Outcome == JobAttemptOutcome.Running,
            JobStatus.Completed => attempt.Outcome == JobAttemptOutcome.Succeeded,
            JobStatus.DeadLettered => retryableOutcome || attempt.Outcome == JobAttemptOutcome.PermanentlyFailed,
            JobStatus.Cancelled => retryableOutcome || attempt.Outcome == JobAttemptOutcome.Cancelled,
            _ => false
        };
    }
}

internal enum DiagnosisReason
{
    PermanentFailure,
    RetriesExhausted,
    Completed,
    Cancelled,
    Active,
    InsufficientEvidence,
    ConflictingEvidence
}

internal sealed record JobDiagnosis(DiagnosisReason Reason, string Summary, JobEvidence Job, AttemptEvidence? LatestAttempt, string? Uncertainty, string NextStep);
