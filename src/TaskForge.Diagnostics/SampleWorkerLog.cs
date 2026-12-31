using System.Globalization;
using System.Text.Json;

using TaskForge.SDK.Jobs;

namespace TaskForge.Diagnostics;

internal sealed class SampleWorkerLog(string applicationId, string path)
{
    private const int MaxReadBytes = 64 * 1024;
    private const int MaxLineBytes = 2048;
    private const int MaxEvents = 8;
    private const string ReportCategory = "TaskForge.SampleClient.Handlers.GenerateReportJobHandler";
    private const int InvalidReportEntryCountEventId = 1101;
    private const string InvalidReportEntryCount = nameof(WorkerFailureReason.InvalidReportEntryCount);
    private static readonly JsonDocumentOptions LogJson = new() { MaxDepth = 8, AllowDuplicateProperties = false };

    internal static SampleWorkerLog? FromSettings(Func<string, string?> getSetting)
    {
        string? application = getSetting("WorkerLogs__SampleApplicationId")?.Trim();
        string? file = getSetting("WorkerLogs__SamplePath");
        return !string.IsNullOrEmpty(application) && !string.IsNullOrEmpty(file)
            && Path.IsPathFullyQualified(file) && !file.StartsWith(@"\\", StringComparison.Ordinal) && !file.StartsWith("//", StringComparison.Ordinal)
            ? new SampleWorkerLog(application, file)
            : null;
    }

    internal async Task AddEvidenceAsync(string verifiedApplication, Guid verifiedJobId, List<AttemptEvidence> attempts, CancellationToken cancellationToken)
    {
        if (!string.Equals(applicationId, verifiedApplication, StringComparison.Ordinal))
        {
            return;
        }

        Dictionary<Guid, int> eligible = new();
        for (int index = 0; index < attempts.Count; index++)
        {
            if (attempts[index] is { Outcome: JobAttemptOutcome.PermanentlyFailed, FailureCategory: AttemptFailureCategory.NonRetryableFailure, FinishedAtUtc: not null } attempt)
            {
                eligible.TryAdd(attempt.AttemptId, index);
            }
        }
        if (eligible.Count == 0)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096, FileOptions.Asynchronous);
            long length = stream.Length;
            int size = (int)Math.Min(length, MaxReadBytes);
            long offset = length - size;
            stream.Position = offset;
            byte[] bytes = new byte[size];
            await stream.ReadExactlyAsync(bytes, cancellationToken);
            AddMatchingEvents(bytes, offset != 0, verifiedJobId, eligible, attempts, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // An unavailable log source leaves the recorded attempt evidence usable.
        }
    }

    private void AddMatchingEvents(ReadOnlyMemory<byte> bytes, bool skipFirstLine, Guid jobId, Dictionary<Guid, int> eligible, List<AttemptEvidence> attempts, CancellationToken cancellationToken)
    {
        int matched = 0;
        while (matched < MaxEvents && eligible.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int end = bytes.Span.IndexOf((byte)'\n');
            if (end < 0)
            {
                break;
            }

            ReadOnlyMemory<byte> line = bytes[..end];
            bytes = bytes[(end + 1)..];
            if (skipFirstLine)
            {
                skipFirstLine = false;
                continue;
            }
            if (line.Length is 0 or > MaxLineBytes || ReadEvent(line, jobId) is not { } entry
                || !eligible.TryGetValue(entry.AttemptId, out int index))
            {
                continue;
            }

            AttemptEvidence attempt = attempts[index];
            if (entry.RecordedAtUtc < attempt.StartedAtUtc || entry.RecordedAtUtc > attempt.FinishedAtUtc)
            {
                continue;
            }

            attempts[index] = attempt with { WorkerFailure = new(entry.RecordedAtUtc, WorkerFailureReason.InvalidReportEntryCount) };
            eligible.Remove(entry.AttemptId);
            matched++;
        }
    }

    private (Guid AttemptId, DateTimeOffset RecordedAtUtc)? ReadEvent(ReadOnlyMemory<byte> line, Guid jobId)
    {
        try
        {
            using JsonDocument record = JsonDocument.Parse(line, LogJson);
            JsonElement root = record.RootElement;
            if (ReadString(root, "Category") != ReportCategory || !root.TryGetProperty("EventId", out JsonElement id)
                || id.ValueKind != JsonValueKind.Number || !id.TryGetInt32(out int eventId) || eventId != InvalidReportEntryCountEventId
                || !root.TryGetProperty("State", out JsonElement state) || ReadString(state, "Reason") != InvalidReportEntryCount
                || ReadString(state, "ApplicationId") != applicationId || !Guid.TryParseExact(ReadString(state, "JobId"), "D", out Guid eventJobId) || eventJobId != jobId
                || !Guid.TryParseExact(ReadString(state, "AttemptId"), "D", out Guid attemptId)
                || !DateTimeOffset.TryParseExact(ReadString(state, "RecordedAtUtc"), "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset recordedAt))
            {
                return null;
            }

            return (attemptId, recordedAt.ToUniversalTime());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

internal enum WorkerFailureReason
{
    InvalidReportEntryCount
}

internal sealed record WorkerFailureEvidence(DateTimeOffset RecordedAtUtc, WorkerFailureReason Reason)
{
    internal const string ReportEntryCountDescription = "The worker log records that the report entry count was outside the allowed range of 1 to 1000.";
    internal const string ReportEntryCountNextStep = "Supply between 1 and 1000 entries before submitting the report again.";
}
