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
                          --help             Show help.
                          check-taskforge    Check TaskForge readiness and application access.
                          check-ollama       Run a synthetic inference with the local model.

                        Environment
                          TaskForge__BaseUrl         Default http://127.0.0.1:8275
                          TaskForge__ApplicationId   Application for the authenticated check
                          TaskForge__ApiKey          Local credential for that application
                          Ollama__BaseUrl            Default http://127.0.0.1:11434
                          Ollama__Model              Default qwen3:4b
                        """);
                    return 0;
                case ["check-taskforge"]:
                    return await LocalServiceChecks.CheckTaskForgeAsync(getSetting, output, error, cancellationToken);
                case ["check-ollama"]:
                    return await LocalServiceChecks.CheckOllamaAsync(getSetting, output, error, cancellationToken);
                default:
                    error.WriteLine("Unknown command or arguments. Use --help.");
                    return 2;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            error.WriteLine("Check cancelled.");
            return 130;
        }
    }
}
