using System.Text.Json;

using TaskForge.Diagnostics;
using TaskForge.SDK.Jobs;

namespace TaskForge.UnitTests.AI;

public sealed class JobDiagnosticsTests
{
    private static readonly Incident[] Incidents = JsonSerializer.Deserialize<Incident[]>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "AI", "Fixtures", "diagnostic-incidents.json")),
        JobReadResult.JsonOptions)!;
    private static readonly DateTimeOffset NowUtc = new(2026, 1, 15, 12, 0, 30, TimeSpan.Zero);

    [Theory]
    [InlineData("permanent-failure")]
    [InlineData("exhausted-retries")]
    [InlineData("timeout-unknown-cause")]
    public void DiagnosesSanitizedIncident(string name)
    {
        Incident incident = LoadIncident(name);

        JobDiagnosis diagnosis = JobDiagnostics.Analyze(incident.Job, incident.Attempts, NowUtc);

        Assert.Equal(incident.Expected.Reason, diagnosis.Reason);
        Assert.Equal(incident.Job, diagnosis.Job);
        Assert.Equal(incident.Expected.LatestAttemptId, diagnosis.LatestAttempt?.AttemptId);
        Assert.Equal(incident.Expected.LatestOutcome, diagnosis.LatestAttempt?.Outcome);
        Assert.Contains(incident.Expected.UncertaintyText, diagnosis.Uncertainty);
        Assert.False(string.IsNullOrWhiteSpace(diagnosis.NextStep));
    }

    [Fact]
    public void EmptyHistoryDoesNotExplainADeadLetteredJob()
    {
        Incident incident = LoadIncident("exhausted-retries");

        JobDiagnosis diagnosis = JobDiagnostics.Analyze(incident.Job, [], NowUtc);

        Assert.Equal(DiagnosisReason.InsufficientEvidence, diagnosis.Reason);
        Assert.Equal(JobStatus.DeadLettered, diagnosis.Job.Status);
        Assert.Null(diagnosis.LatestAttempt);
        Assert.Contains("no attempt evidence", diagnosis.Uncertainty);
    }

    [Fact]
    public void ANewAttemptBetweenReadsIsReportedAsConflictingEvidence()
    {
        Incident incident = LoadIncident("exhausted-retries");
        JobEvidence job = incident.Job with { Status = JobStatus.Processing, RetryCount = 1, StartedAtUtc = incident.Attempts[0].StartedAtUtc };

        JobDiagnosis diagnosis = JobDiagnostics.Analyze(job, incident.Attempts, NowUtc);

        Assert.Equal(DiagnosisReason.ConflictingEvidence, diagnosis.Reason);
        Assert.Equal(incident.Attempts[1].AttemptId, diagnosis.LatestAttempt?.AttemptId);
        Assert.Contains("conflicts with the job record", diagnosis.Uncertainty);
    }

    [Fact]
    public void ATimeoutAtTheRetryLimitCanStillBeWaitingForRetry()
    {
        Incident incident = LoadIncident("timeout-unknown-cause");
        JobEvidence job = incident.Job with
        {
            Status = JobStatus.Retrying,
            MaxRetries = 1,
            NextRetryAtUtc = incident.Attempts[0].FinishedAtUtc?.AddSeconds(5)
        };

        JobDiagnosis diagnosis = JobDiagnostics.Analyze(job, incident.Attempts, NowUtc);

        Assert.Equal(DiagnosisReason.Active, diagnosis.Reason);
        Assert.Equal(JobAttemptOutcome.TimedOut, diagnosis.LatestAttempt?.Outcome);
        Assert.Contains("cause of the timeout is unknown", diagnosis.Uncertainty);
        Assert.Contains("next retry time", diagnosis.NextStep);
    }

    [Theory]
    [InlineData(JobStatus.Queued, 1, "scheduled to become eligible for assignment")]
    [InlineData(JobStatus.Queued, 0, "is Queued and eligible for assignment")]
    [InlineData(JobStatus.Queued, -1, "is Queued and eligible for assignment")]
    [InlineData(JobStatus.Retrying, 1, "will become eligible for retry")]
    [InlineData(JobStatus.Retrying, 0, "is Retrying and eligible for retry")]
    [InlineData(JobStatus.Retrying, -1, "is Retrying and eligible for retry")]
    public void ExplainsWaitBeforeAtAndAfterEligibility(JobStatus status, int secondsUntilEligible, string expected)
    {
        Incident incident = LoadIncident("timeout-unknown-cause");
        DateTimeOffset eligibility = NowUtc.AddSeconds(secondsUntilEligible).ToOffset(TimeSpan.FromHours(3));
        bool retrying = status == JobStatus.Retrying;
        JobEvidence job = incident.Job with
        {
            Status = status,
            MaxRetries = 1,
            RetryCount = retrying ? 1 : 0,
            ScheduledAtUtc = retrying ? null : eligibility,
            NextRetryAtUtc = retrying ? eligibility : null,
            StartedAtUtc = retrying ? incident.Job.StartedAtUtc : null
        };

        JobDiagnosis diagnosis = JobDiagnostics.Analyze(job, retrying ? incident.Attempts : [], NowUtc);

        Assert.Equal(DiagnosisReason.Active, diagnosis.Reason);
        Assert.Equal(status, diagnosis.Job.Status);
        Assert.Contains(expected, diagnosis.Summary);
        Assert.Contains(eligibility.UtcDateTime.ToString("O"), diagnosis.Summary);
    }

    private static Incident LoadIncident(string name) => Assert.Single(Incidents, incident => incident.Name == name);

    private sealed record Incident(string Name, JobEvidence Job, AttemptEvidence[] Attempts, ExpectedDiagnosis Expected);

    private sealed record ExpectedDiagnosis(DiagnosisReason Reason, Guid LatestAttemptId, JobAttemptOutcome LatestOutcome, string UncertaintyText);
}
