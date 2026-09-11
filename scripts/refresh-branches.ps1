<#
.SYNOPSIS
  Keeps the decompiled reference current for every installed game branch, optionally on a schedule.

.DESCRIPTION
  For each install the server knows (the Steam install, STS2_BRANCH_PATHS, and <root>/game-branches/*) this
  reads release_info.json, compares version and commit to decompiled/<branch>/release_info.json, and runs the
  boilerplate's update-decompiled.ps1 -GamePath <install> when they differ. With -Fetch, every game-branches folder
  that has a branch.json (written by fetch-branch.ps1) is first updated through SteamCMD, so a beta patch is picked
  up without touching the Steam client. The Steam client's own install is never modified; switching it between
  branches stays a manual choice in the Steam UI.

  -Register creates a Windows scheduled task that runs this script (with -Fetch when given) every day at the given
  time and at every logon, as the current user; -Unregister removes it. The task runs hidden and logs to
  <root>/sts2-dev-mcp/.cache/refresh-branches.log.

.PARAMETER Fetch
  Update the game-branches folders through SteamCMD before comparing. Needs the SteamCMD session cached by
  fetch-branch.ps1; an expired session makes steamcmd prompt, which fails under the scheduler, so re-run
  fetch-branch.ps1 by hand when the log shows exit code 5.

.PARAMETER Force
  Decompile every branch even when its tag already exists.

.PARAMETER Register
  Create or replace the scheduled task 'sts2-dev-mcp refresh branches'.

.PARAMETER Unregister
  Delete the scheduled task.

.PARAMETER At
  Daily time for the scheduled task, HH:mm. Default 04:00.

.PARAMETER Root
  Workspace root. Default: this repo's parent.

.EXAMPLE
  powershell -File scripts/refresh-branches.ps1            # refresh what is stale, now
  powershell -File scripts/refresh-branches.ps1 -Fetch -Register -At 05:30
#>
[CmdletBinding()]
param(
    [switch]$Fetch,
    [switch]$Force,
    [switch]$Register,
    [switch]$Unregister,
    [string]$At = '04:00',
    [string]$Root = (Split-Path -Parent (Split-Path -Parent $PSScriptRoot))
)

$ErrorActionPreference = 'Stop'
$taskName = 'sts2-dev-mcp refresh branches'
$boilerplate = Join-Path $Root 'sts2-mod-boilerplate'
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
    schtasks /Delete /TN $taskName /F | Out-Null
    Write-Log "scheduled task '$taskName' removed"
    return
}

if ($Register) {
    $self = [IO.Path]::GetFullPath($PSCommandPath)
    $flags = if ($Fetch) { ' -Fetch' } else { '' }
    $action = "powershell -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$self`"$flags -Root `"$([IO.Path]::GetFullPath($Root))`""
    # two triggers: daily at the chosen time, and at logon so a machine that was off at that time catches up
    schtasks /Create /F /TN $taskName /SC DAILY /ST $At /TR $action /RL LIMITED | Out-Null
    schtasks /Create /F /TN "$taskName (logon)" /SC ONLOGON /TR $action /RL LIMITED | Out-Null
    Write-Log "scheduled task '$taskName' registered: daily at $At and at logon; action: $action"
    return
}

function Read-ReleaseInfo([string]$folder) {
    $file = Join-Path $folder 'release_info.json'
    if (-not (Test-Path $file)) { return $null }
    try { return Get-Content $file -Raw | ConvertFrom-Json } catch { return $null }
}

function Get-BranchFolder($info) {
    if (-not $info.branch -or $info.branch -eq $info.version) { return 'main' }
    return ($info.branch -replace '[^A-Za-z0-9_.-]', '_')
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

if ($Fetch -and (Test-Path $branchesRoot)) {
    foreach ($dir in Get-ChildItem $branchesRoot -Directory) {
        $config = Join-Path $dir.FullName 'branch.json'
        if (-not (Test-Path $config)) { continue }
        $cfg = Get-Content $config -Raw | ConvertFrom-Json
        Write-Log "fetching branch '$($cfg.beta)' into $($dir.FullName)"
        try {
            & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'fetch-branch.ps1') -Beta $cfg.beta -Username $cfg.username -Root $Root -Folder $dir.Name 2>&1 | ForEach-Object { Write-Log "  $_" }
            if ($LASTEXITCODE -ne 0) { Write-Log "  fetch of '$($cfg.beta)' failed (exit $LASTEXITCODE); continuing with what is on disk" }
        } catch { Write-Log "  fetch of '$($cfg.beta)' failed: $_" }
    }
}

$installs = [ordered]@{}
function Add-Install([string]$folder, [string]$source) {
    if (-not $folder) { return }
    $info = Read-ReleaseInfo $folder
    if (-not $info) { return }
    $branch = Get-BranchFolder $info
    if ($installs.Contains($branch)) { return }
    $installs[$branch] = @{ Path = [IO.Path]::GetFullPath($folder); Info = $info; Source = $source }
}
Add-Install (Find-SteamGame) 'steam'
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
