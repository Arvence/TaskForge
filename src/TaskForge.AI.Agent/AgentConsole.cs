using System.Text.Json;

using OllamaSharp;

using TaskForge.Diagnostics;
using TaskForge.SDK;

namespace TaskForge.AI.Agent;

internal static class AgentConsole
{
    internal const string DefaultModel = "qwen3:4b-instruct";

    public static async Task<int> RunAsync(string[] args, Func<string, string?> getSetting, TextWriter output, TextWriter error, CancellationToken cancellationToken, TextReader? input = null)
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
                          investigate <jobId>   Ask the local model questions about the selected job.
                          replay <jobId>        Request one replay with terminal approval.

                        Environment
                          TaskForge__BaseUrl         Default http://127.0.0.1:8275
                          TaskForge__ApplicationId   Application scope for job commands
                          TaskForge__ApiKey          Local credential for that application
                          WorkerLogs__SampleApplicationId  Optional application for sample worker log evidence
                          WorkerLogs__SamplePath    Optional absolute path to the sample worker JSON log
                          Ollama__BaseUrl            Default http://127.0.0.1:11434
                          Ollama__Model              Default qwen3:4b-instruct
                        """);
                    return 0;
                case ["check-taskforge"]:
                    return await LocalServiceChecks.CheckTaskForgeAsync(getSetting, output, error, cancellationToken);
                case ["check-ollama"]:
                    return await LocalServiceChecks.CheckOllamaAsync(getSetting, output, error, cancellationToken);
                case [JobReplay.Command, _] when input is null && Console.IsInputRedirected:
                    error.WriteLine("Replay requires an interactive terminal for approval.");
                    return 2;
                case [JobReadTools.GetJob or JobReadTools.GetAttempts or JobDiagnostics.Command or AgentInvestigation.Command or JobReplay.Command, string jobId]:
                    return await RunJobCommandAsync(args[0], jobId, getSetting, output, error, cancellationToken, input ?? Console.In);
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

    private static async Task<int> RunJobCommandAsync(string tool, string jobIdText, Func<string, string?> getSetting, TextWriter output, TextWriter error, CancellationToken cancellationToken, TextReader input)
    {
        if (!Guid.TryParseExact(jobIdText, "D", out Guid jobId) || jobId == Guid.Empty)
        {
            error.WriteLine("Provide the job ID as a nonempty GUID.");
            return 2;
        }

        if (!LocalConnection.TryParseLoopbackUrl(getSetting("TaskForge__BaseUrl") ?? LocalConnection.DefaultTaskForgeUrl, out Uri? url))
        {
            error.WriteLine("TaskForge__BaseUrl must be a loopback HTTP or HTTPS service URL.");
            return 2;
        }

        TaskForgeClientOptions? options = LocalConnection.ReadTaskForgeOptions(getSetting, url);
        if (options is null)
        {
            error.WriteLine("Set TaskForge__ApplicationId and a valid TaskForge__ApiKey before using job commands.");
            return 2;
        }

        using HttpClient http = LocalConnection.CreateClient(url, Timeout.InfiniteTimeSpan);
        if (tool == JobReplay.Command)
        {
            return await JobReplay.RunAsync(http, options, jobId, input, output, error, cancellationToken);
        }

        JobReadTools tools = new(new TaskForgeClient(http, options), jobId, SampleWorkerLog.FromSettings(getSetting));

        if (tool == AgentInvestigation.Command)
        {
            return await InvestigateAsync(tools, options.ApplicationId, getSetting, input, output, error, cancellationToken);
        }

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

    private static async Task<int> InvestigateAsync(JobReadTools tools, string application, Func<string, string?> getSetting, TextReader input, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        if (!LocalServiceChecks.TryReadOllamaOptions(getSetting, error, out Uri? url, out string? model))
        {
            return 2;
        }

        using HttpClient http = LocalConnection.CreateClient(url, Timeout.InfiniteTimeSpan);
        using OllamaApiClient client = new(http, model);
        client.IncomingJsonSerializerOptions.AllowDuplicateProperties = false;
        AgentInvestigation investigation = new(tools, async (request, token) =>
        {
            await foreach (var response in client.ChatAsync(request, token))
            {
                if (response?.Done == true)
                {
                    return response.Message;
                }
            }

            return null;
        });

        output.WriteLine($"Investigating job {tools.JobId:D} in application {application}. Enter a question or a blank line to exit.");
        int exitCode = 0;
        while (await input.ReadLineAsync(cancellationToken) is { } question && !string.IsNullOrWhiteSpace(question))
        {
            if (question.Length > AgentInvestigation.QuestionLengthLimit)
            {
                error.WriteLine($"Questions must fit within {AgentInvestigation.QuestionLengthLimit} characters.");
                exitCode = 2;
                continue;
            }

            if (!await investigation.AskAsync(question, output, cancellationToken))
            {
                exitCode = Math.Max(exitCode, 1);
            }
            output.WriteLine("Enter a follow-up question or a blank line to exit.");
        }

        return exitCode;
    }
}
