# Deploys Server and/or WebClient safely:
#   1. builds a Release publish folder,
#   2. PREVIEWS the deploy (msdeploy -whatif) and shows what would change,
#   3. asks before writing anything.
# It never deletes files on the server (DoNotDeleteRule) and never overwrites
# appsettings.Production.json or web.config, which hold the production settings.
# Credentials are read from the host's .publishSettings files in Downloads.
#
# Usage:  .\deploy.ps1                 # server, then web client
#         .\deploy.ps1 -Only Server
#         .\deploy.ps1 -Only WebClient
#         .\deploy.ps1 -Only Server -SetConnection   # also writes the server's DB connection
#
# -SetConnection reads the connection string from Downloads\DatabaseConnection.txt and uploads
# ONLY appsettings.Production.json to the server (site76132), after its own preview and question.
param(
    [ValidateSet("All", "Server", "WebClient")] [string]$Only = "All",
    [string]$SettingsDir = "$env:USERPROFILE\Downloads",
    [switch]$SetConnection,
    [string]$ConnectionFile = "$env:USERPROFILE\Downloads\DatabaseConnection.txt"
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$msdeploy = "C:\Program Files\IIS\Microsoft Web Deploy V3\msdeploy.exe"

# Work in TEMP: PowerShell 5.1 mangles quoted msdeploy arguments, so paths must have no spaces.
$work = Join-Path $env:TEMP "codingagents-deploy"
if ($work -match " ") { throw "TEMP path contains spaces; cannot pass it to msdeploy safely" }
Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory $work | Out-Null

function Get-PublishSettings([string]$pattern, [string]$name) {
    $file = Get-ChildItem $SettingsDir -Filter $pattern | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $file) { throw "No $pattern found in $SettingsDir" }
    $copy = Join-Path $work "$name.publishSettings"
    Copy-Item -LiteralPath $file.FullName $copy
    return @{ Path = $copy; Name = $file.Name }
}

# Preview, ask, then write. Returns $true if written.
function Invoke-SafeSync([string]$label, [string[]]$syncArgs) {
    Write-Host "== Preview: $label (nothing is written yet)" -ForegroundColor Cyan
    & $msdeploy @syncArgs -whatif
    if ($LASTEXITCODE -ne 0) { throw "Preview failed for $label" }
    $answer = Read-Host "Apply exactly these changes to $label? (y/n)"
    if ($answer -ne "y") { Write-Host "Skipped $label. Nothing was changed." -ForegroundColor Yellow; return $false }
    & $msdeploy @syncArgs -enableRule:AppOffline
    if ($LASTEXITCODE -ne 0) { throw "Deploy failed for $label" }
    return $true
}

$targets = @(
    @{ Name = "Server";    Project = "src\CodingAgents.Server\CodingAgents.Server.csproj";       Site = "site76132"; Settings = "chat.orient-solutions.com-WebDeploy*.publishSettings" },
    @{ Name = "WebClient"; Project = "src\CodingAgents.WebClient\CodingAgents.WebClient.csproj"; Site = "site76261"; Settings = "webchat.orient-solutions.com-WebDeploy*.publishSettings" }
) | Where-Object { $Only -eq "All" -or $_.Name -eq $Only }

try {
    # Nothing is deployed unless every regression test passes.
    Write-Host "== Running tests" -ForegroundColor Cyan
    dotnet test (Join-Path $root "tests\CodingAgents.Worker.Tests\CodingAgents.Worker.Tests.csproj") -v:q
    if ($LASTEXITCODE -ne 0) { throw "Tests failed. Nothing was deployed." }

    foreach ($t in $targets) {
        $out = Join-Path $work $t.Name
        Write-Host "== Building $($t.Name)" -ForegroundColor Cyan
        dotnet publish (Join-Path $root $t.Project) -c Release -o $out -v:m
        if ($LASTEXITCODE -ne 0) { throw "$($t.Name) build failed" }

        $ps = Get-PublishSettings $t.Settings $t.Name
        Write-Host "   using $($ps.Name)"
        $syncArgs = @(
            "-verb:sync",
            "-source:contentPath=$out",
            "-dest:contentPath=$($t.Site),publishSettings=$($ps.Path)",
            "-enableRule:DoNotDeleteRule",
            "-skip:objectName=filePath,absolutePath=appsettings\.Production\.json$",
            "-skip:objectName=filePath,absolutePath=web\.config$"
        )
        [void](Invoke-SafeSync "$($t.Name) ($($t.Site))" $syncArgs)
    }

    if ($SetConnection) {
        $conn = (Get-Content -LiteralPath $ConnectionFile -Raw).Trim()
        if (-not $conn) { throw "$ConnectionFile is empty" }
        $stage = Join-Path $work "serverconfig"
        New-Item -ItemType Directory $stage | Out-Null
        @{ ConnectionStrings = @{ DefaultConnection = $conn } } | ConvertTo-Json -Depth 3 |
            Set-Content -LiteralPath (Join-Path $stage "appsettings.Production.json") -Encoding UTF8
        $ps = Get-PublishSettings "chat.orient-solutions.com-WebDeploy*.publishSettings" "ServerConfig"
        [void](Invoke-SafeSync "DB connection on site76132" @(
            "-verb:sync",
            "-source:contentPath=$stage",
            "-dest:contentPath=site76132,publishSettings=$($ps.Path)",
            "-enableRule:DoNotDeleteRule"
        ))
    }
}
finally {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue   # don't leave secrets in TEMP
}
Write-Host "Done." -ForegroundColor Green
