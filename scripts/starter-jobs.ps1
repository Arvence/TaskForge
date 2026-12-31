function Initialize-StarterApplication([string]$Path, $ConfiguredKey) {
    $setting = 'JobAccess__Applications__taskforge-starter__ApiKey'
    if (Test-Path -LiteralPath $Path -PathType Leaf) {
        $content = [IO.File]::ReadAllText($Path).TrimEnd("`r", "`n")
        if ($content -cnotmatch "^$setting=([0-9a-f]{64})$" -or $Matches[1] -cne $ConfiguredKey) {
            throw 'The starter application key is invalid or overridden. Check .taskforge-apps.env.starter and .taskforge-apps.env before loading starter jobs.'
        }
        return $Matches[1]
    }

    if ($null -ne $ConfiguredKey) {
        throw 'The taskforge-starter application is already configured outside .taskforge-apps.env.starter. Use a different application ID for your own jobs before loading starter jobs.'
    }

    $bytes = [byte[]]::new(32)
    $random = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $random.GetBytes($bytes) } finally { $random.Dispose() }
    $key = [BitConverter]::ToString($bytes).Replace('-', '').ToLowerInvariant()
    $file = [IO.File]::Open($Path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
    try {
        $assignment = [Text.Encoding]::UTF8.GetBytes("$setting=$key`n")
        $file.Write($assignment, 0, $assignment.Length)
    }
    finally { $file.Dispose() }
    return $key
}

function Add-StarterJobs([string]$BaseUrl, [string]$ApiKey) {
    $applicationId = 'taskforge-starter'

    function Submit-StarterJob([string]$Name, [string]$Key, $Payload, [string]$ScheduledAtUtc) {
        $body = [ordered]@{ applicationId = $applicationId; payload = $Payload; maxRetries = 0 }
        if ($ScheduledAtUtc) { $body.scheduledAtUtc = $ScheduledAtUtc }
        $headers = @{ Authorization = "Bearer $ApiKey"; 'Idempotency-Key' = "taskforge-starter:$Key" }
        $job = Invoke-RestMethod "$BaseUrl/api/jobs" -Method Post -Headers $headers -ContentType 'application/json' `
            -Body (ConvertTo-Json -InputObject $body -Depth 8 -Compress) -MaximumRedirection 0 -TimeoutSec 15

        $id = [guid]::Empty
        if ($job.applicationId -cne $applicationId -or -not [guid]::TryParse($job.id, [ref]$id) -or $id -eq [guid]::Empty) {
            throw "TaskForge returned an invalid response for starter job '$Name'."
        }
        Write-Host ("{0} | {1} | {2}" -f $Name, $job.id, $job.status)
        return $job
    }

    Write-Host ''
    Write-Host "Starter application: $applicationId"
    Write-Host 'Job | Job ID | Status'
    $reportPath = Join-Path (Split-Path -Parent $PSScriptRoot) 'samples/TaskForge.SampleClient/payloads/report.json'
    $payload = Get-Content -Raw -LiteralPath $reportPath | ConvertFrom-Json
    $report = Submit-StarterJob 'Expense report' 'report' $payload
    $scheduledAt = ([DateTimeOffset]$report.createdAtUtc).ToUniversalTime().AddMinutes(1).ToString('o')
    $scheduledPayload = [ordered]@{ operation = $payload.operation; title = 'Scheduled expense report'; entries = $payload.entries }
    $null = Submit-StarterJob 'Scheduled expense report' 'scheduled-report' $scheduledPayload $scheduledAt
    $failurePayload = [ordered]@{ operation = $payload.operation; title = 'Incomplete expense report'; entries = @() }
    $null = Submit-StarterJob 'Incomplete expense report' 'incomplete-report' $failurePayload
    Write-Host "Scheduled report eligibility (UTC): $scheduledAt"
    Write-Host 'See README.md under Load and run the shared starter jobs to start the sample worker.'
}
