#Requires -Version 5.1

param([switch]$LoadStarterJobs)

& (Join-Path $PSScriptRoot 'scripts/setup.ps1') @PSBoundParameters
exit $LASTEXITCODE
