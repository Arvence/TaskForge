using System.Text.Json;

using ModelContextProtocol;
using ModelContextProtocol.Protocol;

using TaskForge.Diagnostics;
using TaskForge.SDK;

namespace TaskForge.MCP;

internal static class DiagnoseJobTool
{
    private const string Name = "diagnose_job";

    internal static Tool Descriptor { get; } = new()
    {
        Name = Name,
        Description = "Explain a TaskForge job from its recorded status and attempt evidence in the configured application.",
        InputSchema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { jobId = new { type = "string", format = "uuid" } },
            required = new[] { "jobId" },
            additionalProperties = false
        }),
        Annotations = new ToolAnnotations { ReadOnlyHint = true, OpenWorldHint = false }
    };

    internal static async ValueTask<CallToolResult> CallAsync(TaskForgeClient client, CallToolRequestParams request, CancellationToken cancellationToken, SampleWorkerLog? workerLog = null)
    {
        if (request.Name != Name)
        {
            throw new McpProtocolException("Unknown tool.", McpErrorCode.InvalidParams);
        }

        if (request.Arguments is not { Count: 1 } arguments
            || !arguments.TryGetValue("jobId", out JsonElement value)
            || value.ValueKind != JsonValueKind.String
            || !value.TryGetGuid(out Guid jobId)
            || jobId == Guid.Empty)
        {
            return Error("Provide only jobId as a nonempty GUID.");
        }

        try
        {
            JobDiagnosis diagnosis = await JobDiagnostics.DiagnoseAsync(new JobReadTools(client, jobId, workerLog), cancellationToken);
            JsonElement result = JsonSerializer.SerializeToElement(diagnosis, JobReadResult.JsonOptions);
            return new CallToolResult
            {
                StructuredContent = result,
                Content = [new TextContentBlock { Text = result.GetRawText() }]
            };
        }
        catch (JobReadException exception)
        {
            return Error(exception.Message);
        }
    }

    private static CallToolResult Error(string message) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = message }]
    };
}
