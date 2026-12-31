using TaskForge.AI.Agent;

using CancellationTokenSource shutdown = new();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    shutdown.Cancel();
};

return await AgentConsole.RunAsync(args, Environment.GetEnvironmentVariable, Console.Out, Console.Error, shutdown.Token);
