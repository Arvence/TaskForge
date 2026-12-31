using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using TaskForge.Diagnostics;
using TaskForge.MCP;
using TaskForge.SDK;

string baseUrl = Environment.GetEnvironmentVariable("TaskForge__BaseUrl") ?? LocalConnection.DefaultTaskForgeUrl;
if (!LocalConnection.TryParseLoopbackUrl(baseUrl, out Uri? url))
{
    Console.Error.WriteLine("TaskForge__BaseUrl must be a loopback HTTP or HTTPS service URL.");
    return 2;
}

TaskForgeClientOptions? options = LocalConnection.ReadTaskForgeOptions(Environment.GetEnvironmentVariable, url);
if (options is null)
{
    Console.Error.WriteLine("Set TaskForge__ApplicationId and a valid TaskForge__ApiKey before starting TaskForge MCP.");
    return 2;
}

using HttpClient http = LocalConnection.CreateClient(url, Timeout.InfiniteTimeSpan);
TaskForgeClient client = new(http, options);
SampleWorkerLog? workerLog = SampleWorkerLog.FromSettings(Environment.GetEnvironmentVariable);
McpServerOptions serverOptions = new()
{
    ServerInfo = new Implementation
    {
        Name = "TaskForge MCP",
        Version = typeof(DiagnoseJobTool).Assembly.GetName().Version!.ToString(3)
    },
    Handlers = new McpServerHandlers
    {
        ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = [DiagnoseJobTool.Descriptor] }),
        CallToolHandler = (request, token) => DiagnoseJobTool.CallAsync(client, request.Params, token, workerLog)
    }
};

using CancellationTokenSource shutdown = new();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    shutdown.Cancel();
};

await using McpServer server = McpServer.Create(new StdioServerTransport(serverOptions), serverOptions);
try
{
    await server.RunAsync(shutdown.Token);
}
catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
{
    return 130;
}

return 0;
