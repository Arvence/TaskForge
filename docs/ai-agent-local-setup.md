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

For a scheduled queue entry or a job waiting to retry, diagnosis shows the recorded UTC eligibility
time and whether it has been reached. For a failed attempt, it reports a recognized worker failure
category when available. The model receives the category while the raw worker message and error
code stay out of the diagnostic evidence.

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

See the [local agent evaluation](ai-agent-evaluation.md) for a measured comparison with the fixed diagnosis.

## Inspect a sample worker failure

Use a registered application with the TaskForge environment variables set above. Start the sample
worker with the JSON console formatter and capture its output in a private local log file.

```powershell
$logDirectory = Join-Path (Get-Location).Path 'artifacts/worker-logs'
New-Item -ItemType Directory -Force -Path $logDirectory | Out-Null
$logPath = Join-Path $logDirectory 'sample-worker.jsonl'
$env:Logging__Console__FormatterName = 'json'
$env:Logging__LogLevel__Default = 'None'
${env:Logging__LogLevel__TaskForge.SampleClient.Handlers.GenerateReportJobHandler} = 'Warning'
$workerDll = 'samples/TaskForge.SampleClient/bin/Release/net10.0/TaskForge.SampleClient.dll'
$worker = Start-Process dotnet -ArgumentList @($workerDll, 'run', '--general') -NoNewWindow -RedirectStandardOutput $logPath -PassThru

$headers = @{ Authorization = "Bearer $env:TaskForge__ApiKey" }
$body = @{
    applicationId = $env:TaskForge__ApplicationId
    payload = @{ operation = 'generate-report'; title = 'Report entry validation'; entries = @() }
} | ConvertTo-Json -Depth 4
$jobsUrl = "$($env:TaskForge__BaseUrl.TrimEnd('/'))/api/jobs"
$job = Invoke-RestMethod -Method Post -Uri $jobsUrl -Headers $headers -ContentType 'application/json' -Body $body
Invoke-RestMethod -Uri "$jobsUrl/$($job.id)/attempts" -Headers $headers
```

Wait for the attempt history to show `PermanentlyFailed`. The empty `entries` array triggers the
sample report worker's entry-count check. Then enable worker log evidence for that application.

```powershell
$env:WorkerLogs__SampleApplicationId = $env:TaskForge__ApplicationId
$env:WorkerLogs__SamplePath = $logPath
dotnet run --project src/TaskForge.AI.Agent --configuration Release --no-build -- diagnose $job.id
dotnet run --project src/TaskForge.AI.Agent --configuration Release --no-build -- investigate $job.id
```

Ask `What made attempt 1 fail?` The agent cites the attempt and the timestamp of the worker event.
Stop the sample worker with `Stop-Process -Id $worker.Id` when finished.

Use a file written by the worker you control. The diagnostic process reads at most the last 64 KiB,
skips records over 2 KiB and limits each read to eight events. It matches the configured application,
job ID, attempt ID, and the time window of a verified permanent failure. Only the recognized reason
and event timestamp are projected into the evidence. Missing, unreadable, and unrelated log records
leave the underlying cause unknown. The same optional settings apply to the MCP diagnosis.

## Use TaskForge MCP

Build the solution in Release mode and set the same TaskForge environment variables used for
`diagnose`. Launch `TaskForge.MCP.dll` with `dotnet` as a local stdio subprocess. The server
inherits the application and its credential from the launch environment. Use a separate process
to select a different application.

The server exposes `diagnose_job` with a required `jobId` UUID. It returns the same sanitized
diagnosis as the terminal command in structured content and a JSON text block. The independent
probe below uses Node.js and standard MCP messages to discover the schema and invoke the tool.

```powershell
$server = 'src/TaskForge.MCP/bin/Release/net10.0/TaskForge.MCP.dll'
$jobId = '<JOB_ID>'
node scripts/mcp-stdio.mjs $server
node scripts/mcp-stdio.mjs $server diagnose_job "jobId=$jobId"
dotnet run --project src/TaskForge.AI.Agent --configuration Release --no-build -- diagnose $jobId
```

Use a job with a stable state to compare the MCP `structuredContent` with the direct C# result.
The trace reports elapsed time separately for initialization, tool discovery, and the diagnosis
call. Discovery lets an MCP client learn the tool name, required argument, and read-only hint
from the server. [MCP stdio transport](https://modelcontextprotocol.io/specification/2025-11-25/basic/transports#stdio)

The isolated SQL Server smoke test produced this trace with identifiers omitted.

```text
initialize   2025-11-25
tools/list   diagnose_job with required jobId (UUID)
tools/call   PermanentFailure, latest attempt PermanentlyFailed
```

The structured diagnosis and text result matched the direct C# diagnosis. In that run, the
direct process took 272 ms and the MCP probe took 434 ms, including process startup on both
paths. The MCP trace measured 190 ms for initialization, 24 ms for discovery, and 121 ms for
the tool call.

Invalid arguments and failed TaskForge reads produce a tool error. A job outside the configured
application yields the same HTTP 404 error as a missing job. Startup configuration errors go to
stderr, and the server exits when its client closes stdin.

The checks accept loopback service URLs and run independently. Exit code `0` indicates success,
`1` indicates a service check failure, `2` indicates invalid arguments or configuration, and
`130` indicates cancellation with Ctrl+C.

## Replay a job from the terminal

Set the application and its matching API key as above. Run the replay command in an interactive
terminal with the source job ID. It accepts jobs in `DeadLettered` or `Cancelled` status.

```powershell
dotnet run --project src/TaskForge.AI.Agent --configuration Release --no-build -- replay '<SOURCE_JOB_ID>'
```

Review the application, job ID, and status shown in the prompt. To approve a single replay, type
the displayed `REPLAY <APPLICATION_ID> <SOURCE_JOB_ID>` confirmation exactly. Press Enter on a
blank line to decline. The new job uses the original payload and has no schedule, so a worker may
pick it up immediately and repeat a business effect. The original job and attempts are preserved.

An accepted replay prints the application, source job ID, and new job ID. Use `get_job` and
`get_attempts` with the new ID to check execution. The endpoint creates a new job per successful
request. If the replay outcome is unknown, inspect recent jobs in the application before approving
another replay. The agent sends one request per approval. Investigation and MCP remain read-only.

## Verification with existing application data

An isolated copy of the WoWiki TaskForge database supplied two persisted jobs for a local
Ollama check. The agent correctly reported that the cancelled job had no attempts and cited
the single `Succeeded` attempt for the completed job. Both fixed terminal diagnoses matched
the corresponding MCP results and the HTTP job and attempt records. The empty history also
exercised a fix that omits the attempt number from the model's answer schema when no attempt exists.

Release verification submitted the payload of a previously cancelled `publish-news` job to an
isolated TaskForge instance. The real WoWiki worker used a copy of the application's SQLite
database and found that the referenced article was absent. TaskForge dead-lettered the job after
one `PermanentlyFailed` attempt with zero retries. The terminal agent and MCP cited that attempt
and reported that the available diagnostic evidence could not establish the underlying cause.

Replay was verified separately with a disposable SQL Server job. After terminal approval, the
sample worker completed the new job and the source job and its attempt history were preserved.
When a test proxy dropped the response after creation, TaskForge stored one new job and the
terminal reported the outcome as unknown. The [agent evaluation](ai-agent-evaluation.md) covers
the additional failure and timeout cases using fixed inputs.
