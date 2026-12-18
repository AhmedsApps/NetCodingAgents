# Adds (or with -Remove, removes) a shortcut in your Windows Startup folder that runs
# start-worker.ps1 in a minimized window at login.
param([switch]$Remove)
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$lnk = Join-Path ([Environment]::GetFolderPath("Startup")) "CodingAgents Worker.lnk"

if ($Remove) { Remove-Item $lnk -ErrorAction SilentlyContinue; Write-Host "Removed $lnk"; return }

$shell = New-Object -ComObject WScript.Shell
$s = $shell.CreateShortcut($lnk)
$s.TargetPath = "powershell.exe"
$s.Arguments = "-NoProfile -ExecutionPolicy Bypass -File `"$(Join-Path $root 'start-worker.ps1')`""
$s.WorkingDirectory = $root
$s.WindowStyle = 7   # minimized
$s.Save()
Write-Host "Added $lnk"
