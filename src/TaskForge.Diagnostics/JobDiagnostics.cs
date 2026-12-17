using TaskForge.SDK.Jobs;

namespace TaskForge.Diagnostics;

internal static class JobDiagnostics
{
    public const string Command = "diagnose";

    public static async Task<JobDiagnosis> DiagnoseAsync(JobReadTools tools, CancellationToken cancellationToken)
    {
        (JobEvidence job, IReadOnlyList<AttemptEvidence>? attempts) = await tools.ReadInvestigationAsync(cancellationToken);
        return Analyze(job, attempts);
    }

    internal static JobDiagnosis Analyze(JobEvidence job, IReadOnlyList<AttemptEvidence>? attempts)
    {
        AttemptEvidence? latest = attempts?.MaxBy(attempt => attempt.AttemptNumber);

        JobDiagnosis Result(DiagnosisReason reason, string summary, string nextStep, string? uncertainty = null) =>
            new(reason, summary, job, latest, uncertainty, nextStep);

        JobDiagnosis Conflicting(string uncertainty) => Result(DiagnosisReason.ConflictingEvidence,
            "The job and attempt records disagree.", "Read the job and its attempts again to confirm the latest state.", uncertainty);

        if (attempts is null)
        {
            return Result(DiagnosisReason.InsufficientEvidence, $"TaskForge reports {job.Status}.",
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

        return job.Status switch
        {
            JobStatus.DeadLettered when latest?.Outcome == JobAttemptOutcome.PermanentlyFailed =>
                Result(DiagnosisReason.PermanentFailure, "The latest attempt was recorded as a permanent failure and the job was dead-lettered.",
                    "Inspect the worker logs for the cited attempt and correct the cause before running it again.", underlyingCause),
            JobStatus.DeadLettered when job.RetryCount > job.MaxRetries =>
                Result(DiagnosisReason.RetriesExhausted, "The job exhausted its retry budget and was dead-lettered.",
                    latest?.Outcome == JobAttemptOutcome.TimedOut
                        ? "Inspect the worker logs around the cited attempt deadline."
                        : "Inspect the worker logs for the cited attempt before running the job again.", underlyingCause),
            JobStatus.DeadLettered => Conflicting("The latest outcome and retry counters do not explain the dead-letter transition."),
            JobStatus.Completed => Result(DiagnosisReason.Completed, "TaskForge recorded a successful job completion.",
                "Use the job ID to inspect the result in the owning application."),
            JobStatus.Cancelled => Result(DiagnosisReason.Cancelled, "TaskForge recorded the job as cancelled.",
                "Check the cancellation with the operator or owning application before running the job again."),
            _ => Result(DiagnosisReason.Active, $"The job is {job.Status}.",
                job.Status == JobStatus.Retrying
                    ? "Check the next retry time and recheck the job after it."
                    : "Check the job timing and recheck its status as processing continues.", underlyingCause)
        };
    }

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
