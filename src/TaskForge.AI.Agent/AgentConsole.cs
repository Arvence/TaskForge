using System.Text.Json;

using TaskForge.SDK;

namespace TaskForge.AI.Agent;

internal static class AgentConsole
{
    internal const string DefaultModel = "qwen3:4b";

    public static async Task<int> RunAsync(string[] args, Func<string, string?> getSetting, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        try
        {
            switch (args)
            {
                case [] or ["--help"] or ["-h"]:
                    output.WriteLine("""
                        Taskforge AI Agent

                        Commands
                          --help                Show help.
                          check-taskforge       Check TaskForge readiness and application access.
                          check-ollama          Run a synthetic inference with the local model.
                          get_job <jobId>       Read job status and timing evidence.
                          get_attempts <jobId>  Read attempt evidence for the job.
                          diagnose <jobId>      Explain the job from recorded evidence.

                        Environment
                          TaskForge__BaseUrl         Default http://127.0.0.1:8275
                          TaskForge__ApplicationId   Application for authenticated reads
                          TaskForge__ApiKey          Local credential for that application
                          Ollama__BaseUrl            Default http://127.0.0.1:11434
                          Ollama__Model              Default qwen3:4b
                        """);
                    return 0;
                case ["check-taskforge"]:
                    return await LocalServiceChecks.CheckTaskForgeAsync(getSetting, output, error, cancellationToken);
                case ["check-ollama"]:
                    return await LocalServiceChecks.CheckOllamaAsync(getSetting, output, error, cancellationToken);
                case [JobReadTools.GetJob or JobReadTools.GetAttempts or JobDiagnostics.Command, string jobId]:
                    return await ReadEvidenceAsync(args[0], jobId, getSetting, output, error, cancellationToken);
                default:
                    error.WriteLine("Unknown command or arguments. Use --help.");
                    return 2;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            error.WriteLine("Operation cancelled.");
            return 130;
        }
    }

    private static async Task<int> ReadEvidenceAsync(string tool, string jobIdText, Func<string, string?> getSetting, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(jobIdText, "D", out Guid jobId) || jobId == Guid.Empty)
        {
            error.WriteLine("Provide the job ID as a nonempty GUID.");
            return 2;
        }

        if (!LocalServiceChecks.TryParseLoopbackUrl(getSetting("TaskForge__BaseUrl") ?? LocalServiceChecks.DefaultTaskForgeUrl, out Uri? url))
        {
            error.WriteLine("TaskForge__BaseUrl must be a loopback HTTP or HTTPS service URL.");
            return 2;
        }

        TaskForgeClientOptions? options = LocalServiceChecks.ReadTaskForgeOptions(getSetting, url);
        if (options is null)
        {
            error.WriteLine("Set TaskForge__ApplicationId and a valid TaskForge__ApiKey before reading job evidence.");
            return 2;
        }

        using HttpClient http = LocalServiceChecks.CreateClient(url, Timeout.InfiniteTimeSpan);
        JobReadTools tools = new(new TaskForgeClient(http, options), jobId);

        try
        {
            if (tool == JobDiagnostics.Command)
            {
                JobDiagnosis diagnosis = await JobDiagnostics.DiagnoseAsync(tools, cancellationToken);
                output.WriteLine(JsonSerializer.Serialize(diagnosis, JobReadResult.JsonOptions));
            }
            else
            {
                JobReadResult result = await tools.InvokeAsync(tool, JsonSerializer.SerializeToElement(new { jobId }), cancellationToken);
                output.WriteLine(JsonSerializer.Serialize(result, JobReadResult.JsonOptions));
            }
            return 0;
        }
        catch (JobReadException exception)
        {
            error.WriteLine(exception.Message);
            return 1;
        }
    }
}
