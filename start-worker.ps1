# Starts the local CodingAgents worker (model discovery + agents) and connects it to the
# live server, and restarts the worker if it exits. It waits for nothing else: a tool or
# model provider (Ollama, Claude Code, ...) is only checked when a task is about to use it.
#
# Run manually:  .\start-worker.ps1
# Startup:       a shortcut in shell:startup runs this file at login (see install-worker-startup.ps1).
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$workerDir = Join-Path $root "src\CodingAgents.Worker"

# Overrides "ServerUrl" from appsettings*.json for this process only.
$env:ServerUrl = "https://chat.orient-solutions.com/"

Set-Location $workerDir

# Only one copy of this script may run. Two copies started seconds apart both survived the
# "stop the older worker" step below (the first had not built its exe yet), giving two
# workers that took the same tasks.
$createdNew = $false
$script:singleInstance = New-Object System.Threading.Mutex($true, "Global\CodingAgentsStartWorker", [ref]$createdNew)
if (-not $createdNew) {
    Write-Host "start-worker.ps1 is already running in another window. Close that window first if you want to restart the worker." -ForegroundColor Red
    exit 1
}

# Only one worker may run: an older one keeps serving with old code and locks bin\Release,
# so the new build fails ("file is locked by CodingAgents.Worker").
$old = Get-Process -Name "CodingAgents.Worker" -ErrorAction SilentlyContinue
if ($old) {
    Write-Host "Stopping the older worker (PID $($old.Id -join ', ')) so the new version can start..." -ForegroundColor Yellow
    $old | Stop-Process -Force
    Start-Sleep -Seconds 2
}

while ($true) {
    Write-Host "Starting worker -> $env:ServerUrl" -ForegroundColor Cyan
    dotnet run -c Release
    if ($LASTEXITCODE -eq 3) {
        Write-Host "Another worker is already running on this machine (started from another window). Not restarting." -ForegroundColor Red
        break
    }
    Write-Host "Worker exited (code $LASTEXITCODE). Restarting in 10 seconds... (close this window to stop)" -ForegroundColor Yellow
    Start-Sleep -Seconds 10
}
