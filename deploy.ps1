# Deploy the built bridge DLL: stop the game if it is running, back the old
# DLL up, copy the new one in, and start the game again. This is the only
# script in the repository that starts or stops the game; nothing else should.
#
#   pwsh -File deploy.ps1 -GamePath 'D:\Games\Cities Skylines II'
#   pwsh -File deploy.ps1 -GamePath '...' -Build          # build first
#   pwsh -File deploy.ps1 -GamePath '...' -NoLaunch       # stop + copy, no start
#
# Works on Windows PowerShell 5.1 and PowerShell 7.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$GamePath,
    [string]$Destination = (Join-Path $env:USERPROFILE 'AppData\LocalLow\Colossal Order\Cities Skylines II\Mods\CitiesIIAgentBridge'),
    [switch]$Build,
    [switch]$NoLaunch,
    [switch]$Launch,
    [switch]$ForceKill,
    [int]$StopTimeoutSeconds = 90,
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'

$exe = Join-Path $GamePath 'Cities2.exe'
if (!(Test-Path -LiteralPath $exe)) { throw "Cities2.exe not found under $GamePath" }

if ($Build) {
    & (Join-Path $PSScriptRoot 'build.ps1') -GamePath $GamePath
    if ($LASTEXITCODE -ne 0) { throw 'build.ps1 failed' }
}

$dll = Join-Path $PSScriptRoot 'artifacts/CitiesIIAgentBridge.dll'
$manifestPath = Join-Path $PSScriptRoot 'artifacts/build-manifest.json'
if (!(Test-Path -LiteralPath $dll)) { throw "Built DLL missing: $dll (run build.ps1 first)" }
if (!(Test-Path -LiteralPath $manifestPath)) { throw "Build manifest missing: $manifestPath" }
$manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
$builtHash = (Get-FileHash -LiteralPath $dll).Hash
if ($builtHash -ne $manifest.dllSha256) { throw 'artifacts DLL does not match its build manifest; rebuild before deploying' }
$gameHash = (Get-FileHash -LiteralPath (Join-Path $GamePath 'Cities2_Data/Managed/Game.dll')).Hash
if ($gameHash -ne $manifest.gameAssemblySha256) { throw 'Game.dll changed since this build; rebuild against the installed game' }

if ($DryRun) {
    Write-Output ('Dry run: would ' + $(if (Get-Process -Name Cities2 -ErrorAction SilentlyContinue) { 'stop the game, ' } else { '' }) + "copy $builtHash to $Destination" + $(if ((Get-Process -Name Cities2 -ErrorAction SilentlyContinue) -or $Launch) { ', and start it.' } else { '.' }))
    return
}

# 1. Stop the game, but only the process this script decided to stop.
$wasRunning = $false
$process = Get-Process -Name Cities2 -ErrorAction SilentlyContinue
if ($process) {
    $wasRunning = $true
    Write-Output "Stopping Cities2 (PID $($process.Id))..."
    foreach ($p in @($process)) { $p.CloseMainWindow() | Out-Null }
    $deadline = (Get-Date).AddSeconds($StopTimeoutSeconds)
    while ((Get-Date) -lt $deadline -and (Get-Process -Name Cities2 -ErrorAction SilentlyContinue)) {
        Start-Sleep -Milliseconds 500
    }
    $still = Get-Process -Name Cities2 -ErrorAction SilentlyContinue
    if ($still) {
        if (!$ForceKill) { throw 'Cities2 did not exit and dropped to the menu; save or close it, or rerun with -ForceKill' }
        Write-Output 'Forcing Cities2 to exit (-ForceKill)...'
        $still | Stop-Process -Force
        Start-Sleep -Seconds 3
    }
    if (Get-Process -Name Cities2 -ErrorAction SilentlyContinue) { throw 'Cities2 is still running; nothing was copied' }
}

# 2. Back up and copy.
New-Item -ItemType Directory -Force -Path $Destination | Out-Null
$names = @('CitiesIIAgentBridge.dll', 'CitiesIIAgentBridge.pdb')
$existing = $names | Where-Object { Test-Path -LiteralPath (Join-Path $Destination $_) }
if ($existing) {
    $backup = Join-Path $Destination ('backups/' + [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    New-Item -ItemType Directory -Force -Path $backup | Out-Null
    foreach ($name in $existing) { Copy-Item -LiteralPath (Join-Path $Destination $name) -Destination $backup }
    Write-Output "Previous files backed up: $backup"
}
Copy-Item -LiteralPath $dll -Destination (Join-Path $Destination 'CitiesIIAgentBridge.dll') -Force
$installed = Join-Path $Destination 'CitiesIIAgentBridge.dll'
if ((Get-FileHash -LiteralPath $installed).Hash -ne $builtHash) { throw 'installed DLL hash mismatch; a backup of the old one is kept' }
Write-Output "Installed $installed ($($builtHash.Substring(0, 12))...)"

# 3. Start it again only if this script stopped it, unless told otherwise.
if ($NoLaunch) { Write-Output 'Not launching (-NoLaunch).'; return }
if ($wasRunning -or $Launch) {
    Write-Output 'Starting Cities2...'
    Start-Process -FilePath $exe -WorkingDirectory $GamePath
}
