# Taskforge AI Agent local setup

Build the terminal project from the repository root with the .NET 10 SDK. Help works offline.

```powershell
dotnet build TaskForge.sln --configuration Release
dotnet run --project src/TaskForge.AI.Agent --configuration Release --no-build -- --help
```

## Verify TaskForge

Start the server and register an application using the [local server setup](../README.md#start-the-server).
Set the application ID and its matching API key in the current shell. Keep the key in your local secret configuration.

```powershell
$env:TaskForge__BaseUrl = 'http://127.0.0.1:8275'
$env:TaskForge__ApplicationId = '<REGISTERED_APPLICATION_ID>'
$env:TaskForge__ApiKey = '<APPLICATION_API_KEY>'
dotnet run --project src/TaskForge.AI.Agent --configuration Release --no-build -- check-taskforge
```

The command checks database readiness with `GET /api/ready` and verifies the configured
application and credential with a scoped, read-only `GET /api/jobs` request. It reports the two
outcomes separately.

Use the same application configuration to inspect an existing job. Replace `<JOB_ID>` with the
job's GUID. The commands print job or attempt evidence as JSON.

```powershell
dotnet run --project src/TaskForge.AI.Agent --configuration Release --no-build -- get_job '<JOB_ID>'
dotnet run --project src/TaskForge.AI.Agent --configuration Release --no-build -- get_attempts '<JOB_ID>'
```

Use `diagnose` to explain a job from its status, retry counters, and latest attempt. It works with
Ollama offline and prints a JSON diagnosis with the evidence, uncertainty, and next step.

```powershell
dotnet run --project src/TaskForge.AI.Agent --configuration Release --no-build -- diagnose '<JOB_ID>'
```

Job status and attempts are read separately. If the records disagree or attempt evidence is incomplete,
the diagnosis explains the gap. TaskForge access denials remain errors.

## Verify Ollama

Run Ollama locally with cloud features disabled. This Docker example binds the API to loopback.
The first model pull downloads about 2.5 GB. Subsequent inference uses the downloaded weights.

```powershell
docker run --detach --name taskforge-ai-ollama --publish 127.0.0.1:11434:11434 --env OLLAMA_NO_CLOUD=1 ollama/ollama:0.40.14
docker exec taskforge-ai-ollama ollama pull qwen3:4b-instruct

$env:Ollama__BaseUrl = 'http://127.0.0.1:11434'
$env:Ollama__Model = 'qwen3:4b-instruct'
dotnet run --project src/TaskForge.AI.Agent --configuration Release --no-build -- check-ollama
```

If you already run Ollama locally, use its loopback address after enabling local-only mode.
The smoke check uses a fixed synthetic prompt and reports whether the selected model returned
a complete text response. See the [Ollama local FAQ](https://docs.ollama.com/faq#how-do-i-disable-ollamas-cloud-features).

## Ask questions about a job

With TaskForge and local Ollama running, invoke the agent for a job in the configured application.

```powershell
dotnet run --project src/TaskForge.AI.Agent --configuration Release --no-build -- investigate '<JOB_ID>'
```

Start with “Why did this job stop?” and follow up with “What caused the latest timeout?”
The trace shows which read tools the model chose and which job or attempt records support the answer.
Each question allows up to six tool proposals and has a 120-second deadline. Use Ctrl+C to cancel.
The investigation reuses successful reads within the session. Start a new session for fresh evidence
or to select a different job or application. A blank line ends the session.

The checks accept loopback service URLs and run independently. Exit code `0` indicates success,
`1` indicates a service check failure, `2` indicates invalid arguments or configuration, and
`130` indicates cancellation with Ctrl+C.
