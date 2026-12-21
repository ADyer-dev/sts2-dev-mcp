<#
.SYNOPSIS
  Downloads one Steam branch of Slay the Spire 2 into <root>/game-branches/<branch>/ through the running Steam client.

.DESCRIPTION
  Steam keeps one branch of a game installed, so a second branch needs its own folder. This hands the signed-in Steam
  client a `download_depot` console command, waits for it to finish, and moves the files out of Steam's staging folder
  (steamapps\content). It needs no SteamCMD, password or Steam Guard code, and it never changes the installed game.

  The newest manifest id of the branch comes from api.steamcmd.net, a public mirror of Steam's app info; only the game's
  app id is sent. <folder>/branch.json records the branch and manifest, so a run with nothing new exits at once.

.PARAMETER Beta
  Steam branch name: 'public' (live, the default) or 'public-beta'.

.PARAMETER Root
  Workspace root (the folder holding sts2-dev-mcp and sts2-mod-boilerplate). Default: this repo's parent.

.PARAMETER Force
  Download again even when the folder already holds the newest manifest.

.PARAMETER TimeoutSeconds
  How long to wait for Steam to finish the download.

.EXAMPLE
  powershell -File scripts/fetch-branch.ps1
#>
[CmdletBinding()]
param(
    [ValidatePattern('^[A-Za-z0-9_.-]+$')][string]$Beta = 'public',
    [string]$Root,
    [switch]$Force,
    [int]$TimeoutSeconds = 1800
)

$ErrorActionPreference = 'Stop'
$appId = 2868840
$depotId = 2868841  # windows x64
. (Join-Path $PSScriptRoot 'lib\depot-log.ps1')
if (-not $Root) { $Root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot) }
$branchesRoot = Join-Path ([IO.Path]::GetFullPath($Root)) 'game-branches'
$target = Join-Path $branchesRoot $Beta
$record = Join-Path $target 'branch.json'

$response = Invoke-RestMethod "https://api.steamcmd.net/v1/info/$appId" -TimeoutSec 60
$manifest = [string]$response.data."$appId".depots."$depotId".manifests.$Beta.gid
# the id goes into a steam command line, so anything but digits is refused
if ($manifest -notmatch '^\d+$') { throw "No manifest id for branch '$Beta' of app $appId; check the branch name under Properties -> Betas in Steam." }

if (-not $Force -and (Test-Path $record) -and (Get-Content $record -Raw | ConvertFrom-Json).manifest -eq $manifest) {
    Write-Host "Branch '$Beta' is current (manifest $manifest) at $target"
    exit 0
}

$steamKey = Get-ItemProperty 'HKCU:\Software\Valve\Steam' -ErrorAction Stop
if (-not (Get-Process steam -ErrorAction SilentlyContinue)) { throw 'Steam is not running; start it and sign in, then run this again.' }
$log = Join-Path $steamKey.SteamPath 'logs\console_log.txt'

# lines steam appended after $offset; steam keeps the file open, so it is read with write sharing
function Read-NewLines([long]$offset) {
    $stream = [IO.File]::Open($log, 'Open', 'Read', 'ReadWrite, Delete')
    try {
        # a shorter file means steam rotated the log
        if ($stream.Length -ge $offset) { [void]$stream.Seek($offset, 'Begin') }
        return @((New-Object IO.StreamReader $stream).ReadToEnd() -split "`r?`n")
    } finally { $stream.Dispose() }
}

$offset = if (Test-Path $log) { (Get-Item $log).Length } else { 0 }
Write-Host "Downloading branch '$Beta' (manifest $manifest) through the Steam client"
Start-Process $steamKey.SteamExe -ArgumentList '+download_depot', $appId, $depotId, $manifest

$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
$result = $null
while (-not $result) {
    if ((Get-Date) -gt $deadline) { throw "Steam did not finish within $TimeoutSeconds s; see $log" }
    Start-Sleep -Seconds 2
    if (Test-Path $log) { $result = Find-DepotResult (Read-NewLines $offset) $manifest }
}
if ($result.Error) { throw "Steam: $($result.Error)" }

$infoFile = Join-Path $result.Path 'release_info.json'
if (-not (Test-Path $infoFile) -or -not (Test-Path (Join-Path $result.Path 'data_sts2_windows_x86_64\sts2.dll'))) {
    throw "The download at $($result.Path) is incomplete."
}
$release = Get-Content $infoFile -Raw | ConvertFrom-Json

New-Item -ItemType Directory -Force $branchesRoot | Out-Null
# a copy of the game must never be picked up by a git repository above it
$ignore = Join-Path $branchesRoot '.gitignore'
if (-not (Test-Path $ignore)) { [IO.File]::WriteAllText($ignore, "# game copies fetched by sts2-dev-mcp/scripts/fetch-branch.ps1; never commit`n*`n") }
# only a folder this script wrote is replaced
if (Test-Path $target) {
    if (-not (Test-Path $record)) { throw "$target has no branch.json, so it was not made by this script; move it away first." }
    Remove-Item -Recurse -Force $target
}
Move-Item $result.Path $target
[ordered]@{ beta = $Beta; manifest = $manifest; version = $release.version } | ConvertTo-Json | Set-Content $record -Encoding ASCII
Write-Host "Branch '$Beta' $($release.version) ($($release.commit)) is at $target" -ForegroundColor Green
