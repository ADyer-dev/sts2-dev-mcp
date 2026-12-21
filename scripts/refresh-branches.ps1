<#
.SYNOPSIS
  Keeps the decompiled reference current for the live and the beta branch, optionally on a schedule.

.DESCRIPTION
  For each install the server knows (the Steam install, STS2_BRANCH_PATHS, and <root>/game-branches/*) this
  reads release_info.json, compares version and commit to decompiled/<branch>/release_info.json, and runs the
  boilerplate's update-decompiled.ps1 -GamePath <install> when they differ. With -Fetch, whichever of 'public' and
  'public-beta' Steam does not have installed is first downloaded by fetch-branch.ps1, so both branches stay current.
  The Steam client's own install is never modified.

  -Register creates a scheduled task that runs this script (with -Fetch when given) every four hours as the current
  user, without a window; a run missed while the machine was off starts when it is back. Steam must be running and
  signed in for a download; otherwise the run logs that and the next one tries again. -Unregister removes the task.
  The log is <root>/sts2-dev-mcp/.cache/refresh-branches.log.

.PARAMETER Fetch
  Download the branch Steam does not have installed before comparing.

.PARAMETER Force
  Decompile every branch even when its tag already exists.

.PARAMETER Register
  Create or replace the scheduled task 'sts2-dev-mcp refresh branches'.

.PARAMETER Unregister
  Delete the scheduled task.

.PARAMETER Root
  Workspace root. Default: this repo's parent.

.EXAMPLE
  powershell -File scripts/refresh-branches.ps1 -Fetch             # refresh what is stale, now
  powershell -File scripts/refresh-branches.ps1 -Fetch -Register   # and keep doing it
#>
[CmdletBinding()]
param(
    [switch]$Fetch,
    [switch]$Force,
    [switch]$Register,
    [switch]$Unregister,
    [string]$Root
)

$ErrorActionPreference = 'Stop'
if (-not $Root) { $Root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot) }
$taskName = 'sts2-dev-mcp refresh branches'
$boilerplate = Join-Path $Root 'sts2-mod-boilerplate'
# branch naming is shared with update-decompiled.ps1, which writes the folders compared below
. (Join-Path $boilerplate 'scripts\lib\steam-branch.ps1')
$decompiled = Join-Path $Root 'decompiled'
$branchesRoot = Join-Path $Root 'game-branches'
$logDir = Join-Path $Root 'sts2-dev-mcp\.cache'
$log = Join-Path $logDir 'refresh-branches.log'
New-Item -ItemType Directory -Force $logDir | Out-Null

function Write-Log([string]$message) {
    $line = "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') $message"
    Write-Host $line
    Add-Content $log $line
}

if ($Unregister) {
    Unregister-ScheduledTask -TaskName $taskName -Confirm:$false
    Write-Log "scheduled task '$taskName' removed"
    return
}

if ($Register) {
    $flags = if ($Fetch) { ' -Fetch' } else { '' }
    # conhost --headless keeps a console window from flashing up on every run
    $action = New-ScheduledTaskAction -Execute 'conhost.exe' -Argument "--headless powershell -NoProfile -ExecutionPolicy Bypass -File `"$([IO.Path]::GetFullPath($PSCommandPath))`"$flags -Root `"$([IO.Path]::GetFullPath($Root))`""
    $trigger = New-ScheduledTaskTrigger -Once -At (Get-Date).Date -RepetitionInterval (New-TimeSpan -Hours 4)
    $settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Hours 1)
    Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Settings $settings -Force | Out-Null
    Write-Log "scheduled task '$taskName' registered: every 4 hours"
    return
}

function Read-ReleaseInfo([string]$folder) {
    $file = Join-Path $folder 'release_info.json'
    if (-not (Test-Path $file)) { return $null }
    try { return Get-Content $file -Raw | ConvertFrom-Json } catch { return $null }
}

# same discovery order as GamePaths.DetectBranches: steam install, STS2_BRANCH_PATHS, game-branches/*
function Find-SteamGame {
    $candidates = @()
    try { $candidates += (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App 2868840' -ErrorAction Stop).InstallLocation } catch {}
    try {
        $steam = (Get-ItemProperty 'HKCU:\Software\Valve\Steam' -ErrorAction Stop).SteamPath
        $candidates += Join-Path $steam 'steamapps\common\Slay the Spire 2'
        $vdf = Join-Path $steam 'steamapps\libraryfolders.vdf'
        if (Test-Path $vdf) {
            foreach ($m in [regex]::Matches((Get-Content $vdf -Raw), '"path"\s+"([^"]+)"')) {
                $candidates += Join-Path ($m.Groups[1].Value -replace '\\\\', '\') 'steamapps\common\Slay the Spire 2'
            }
        }
    } catch {}
    $candidates += 'C:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2'
    return $candidates | Where-Object { $_ -and (Test-Path (Join-Path $_ 'release_info.json')) } | Select-Object -First 1
}

$steamGame = Find-SteamGame
if ($Fetch) {
    $installed = if ($steamGame) { Get-SteamBranch $steamGame }
    foreach ($beta in @('public', 'public-beta') | Where-Object { $_ -ne $installed }) {
        try {
            & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'fetch-branch.ps1') -Beta $beta -Root $Root 2>&1 | ForEach-Object { Write-Log "  $_" }
            if ($LASTEXITCODE -ne 0) { Write-Log "  fetch of '$beta' failed (exit $LASTEXITCODE); continuing with what is on disk" }
        } catch { Write-Log "  fetch of '$beta' failed: $_" }
    }
}

$installs = [ordered]@{}
function Add-Install([string]$folder, [string]$source) {
    if (-not $folder) { return }
    $info = Read-ReleaseInfo $folder
    if (-not $info) { return }
    $branch = Get-ReferenceBranch $folder $info
    if ($installs.Contains($branch)) { return }
    $installs[$branch] = @{ Path = [IO.Path]::GetFullPath($folder); Info = $info; Source = $source }
}
Add-Install $steamGame 'steam'
foreach ($p in ($env:STS2_BRANCH_PATHS -split ';' | Where-Object { $_ })) { Add-Install $p.Trim().Trim('"') 'STS2_BRANCH_PATHS' }
if (Test-Path $branchesRoot) { foreach ($dir in Get-ChildItem $branchesRoot -Directory) { Add-Install $dir.FullName 'game-branches' } }

if ($installs.Count -eq 0) { Write-Log 'no game install found; nothing to refresh'; return }

$script = Join-Path $boilerplate 'scripts\update-decompiled.ps1'
if (-not (Test-Path $script)) { throw "update-decompiled.ps1 not found at $script" }
$failed = 0
foreach ($branch in $installs.Keys) {
    $install = $installs[$branch]
    $reference = Read-ReleaseInfo (Join-Path $decompiled $branch)
    $current = $reference -and $reference.version -eq $install.Info.version -and $reference.commit -eq $install.Info.commit
    if ($current -and -not $Force) {
        Write-Log "$branch $($install.Info.version) ($($install.Source)): reference current"
        continue
    }
    Write-Log "$branch $($install.Info.version) ($($install.Source)): reference $(if ($reference) { $reference.version } else { 'missing' }), decompiling"
    $args = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $script, '-OutputRoot', $decompiled, '-GamePath', $install.Path)
    if ($Force) { $args += '-Force' }
    & powershell @args 2>&1 | ForEach-Object { Write-Log "  $_" }
    if ($LASTEXITCODE -ne 0) { $failed++; Write-Log "  decompile of $branch failed (exit $LASTEXITCODE)" }
}
if ($failed -gt 0) { throw "$failed branch(es) failed to refresh; see $log" }
Write-Log 'done'
