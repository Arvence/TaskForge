using System.Text.Json;

using TaskForge.Diagnostics;
using TaskForge.SDK.Jobs;

namespace TaskForge.UnitTests.AI;

public sealed class JobDiagnosticsTests
{
    private static readonly Incident[] Incidents = JsonSerializer.Deserialize<Incident[]>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "AI", "Fixtures", "diagnostic-incidents.json")),
        JobReadResult.JsonOptions)!;

    [Theory]
    [InlineData("permanent-failure")]
    [InlineData("exhausted-retries")]
    [InlineData("timeout-unknown-cause")]
    public void DiagnosesSanitizedIncident(string name)
    {
        Incident incident = LoadIncident(name);

        JobDiagnosis diagnosis = JobDiagnostics.Analyze(incident.Job, incident.Attempts);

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

        JobDiagnosis diagnosis = JobDiagnostics.Analyze(incident.Job, []);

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

        JobDiagnosis diagnosis = JobDiagnostics.Analyze(job, incident.Attempts);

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

        JobDiagnosis diagnosis = JobDiagnostics.Analyze(job, incident.Attempts);

        Assert.Equal(DiagnosisReason.Active, diagnosis.Reason);
        Assert.Equal(JobAttemptOutcome.TimedOut, diagnosis.LatestAttempt?.Outcome);
        Assert.Contains("cause of the timeout is unknown", diagnosis.Uncertainty);
        Assert.Contains("next retry time", diagnosis.NextStep);
    }

    private static Incident LoadIncident(string name) => Assert.Single(Incidents, incident => incident.Name == name);

    private sealed record Incident(string Name, JobEvidence Job, AttemptEvidence[] Attempts, ExpectedDiagnosis Expected);

    private sealed record ExpectedDiagnosis(DiagnosisReason Reason, Guid LatestAttemptId, JobAttemptOutcome LatestOutcome, string UncertaintyText);
}
