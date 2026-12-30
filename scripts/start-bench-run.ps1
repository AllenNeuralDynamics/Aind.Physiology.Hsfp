param(
    [Parameter(Mandatory=$true)]
    [ValidateSet("single", "seven", "overlong")]
    [string]$Case
)

$ErrorActionPreference = "Stop"
Push-Location (Split-Path $PSScriptRoot -Parent)
try {
    & .\.venv\Scripts\python.exe .\scripts\start_bench_run.py $Case
    if ($LASTEXITCODE -ne 0) { throw "Bench launch exited with code $LASTEXITCODE." }
}
finally {
    Pop-Location
}
