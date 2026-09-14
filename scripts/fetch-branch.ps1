<#
.SYNOPSIS
  Downloads one Steam branch of Slay the Spire 2 into <root>/game-branches/<branch>/ with SteamCMD, without
  switching the Steam client's own install.

.DESCRIPTION
  Steam keeps one branch of an app installed, so a second branch needs its own folder. SteamCMD can download any
  branch the account owns into any folder: this script runs
    steamcmd +force_install_dir <folder> +login <user> +app_update 2868840 -beta <name> [-betapassword <pw>] validate +quit
  and afterwards writes <folder>/branch.json ({ beta, username }) so scripts/refresh-branches.ps1 can repeat the
  download unattended. The folder's release_info.json names the branch, which is how the server discovers it:
  env_game_version lists it, and ref_refresh_decompiled branch=<name> decompiles it.

  First run: SteamCMD asks for the password and the Steam Guard code in this console; answer them here. SteamCMD
  caches the session, so later runs (and the scheduled refresh) log in without prompts until Steam invalidates it.
  Nothing here touches the Steam client's install, the Workshop folder or the reference repo.

.PARAMETER Beta
  Steam branch name as shown under Properties -> Betas (for example 'beta'). Required.

.PARAMETER Username
  Steam account that owns the game. Required on the first run; later runs read it from branch.json.

.PARAMETER BetaPassword
  Access code for a password-protected branch; omitted for open branches.

.PARAMETER SteamCmd
  Path to steamcmd.exe. Default: the one on PATH, then C:\steamcmd\steamcmd.exe.

.PARAMETER Root
  Workspace root (the folder holding sts2-dev-mcp, decompiled, sts2-mod-boilerplate). Default: this repo's parent.

.PARAMETER Folder
  Branch folder name under game-branches. Default: the beta name sanitized to [A-Za-z0-9_.-].

.EXAMPLE
  powershell -File scripts/fetch-branch.ps1 -Beta beta -Username myaccount
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Beta,
    [string]$Username,
    [string]$BetaPassword,
    [string]$SteamCmd,
    [string]$Root = (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)),
    [string]$Folder
)

$ErrorActionPreference = 'Stop'
$appId = 2868840

if (-not $SteamCmd) {
    $cmd = Get-Command steamcmd -ErrorAction SilentlyContinue
    $SteamCmd = if ($cmd) { $cmd.Source } elseif (Test-Path 'C:\steamcmd\steamcmd.exe') { 'C:\steamcmd\steamcmd.exe' } else { $null }
}
if (-not $SteamCmd -or -not (Test-Path $SteamCmd)) {
    throw 'steamcmd.exe not found. Download it from https://developer.valvesoftware.com/wiki/SteamCMD, unzip to C:\steamcmd, or pass -SteamCmd.'
}

if (-not $Folder) { $Folder = $Beta -replace '[^A-Za-z0-9_.-]', '_' }
$target = Join-Path (Join-Path $Root 'game-branches') $Folder
$config = Join-Path $target 'branch.json'
if (-not $Username -and (Test-Path $config)) { $Username = (Get-Content $config -Raw | ConvertFrom-Json).username }
if (-not $Username) { throw 'Pass -Username on the first fetch of a branch; later runs read it from branch.json.' }

New-Item -ItemType Directory -Force $target | Out-Null
# the folder holds a second copy of the game; make sure no git repository above it can ever pick it up
$ignore = Join-Path (Split-Path $target -Parent) '.gitignore'
if (-not (Test-Path $ignore)) { [IO.File]::WriteAllText($ignore, "# game copies fetched by sts2-dev-mcp/scripts/fetch-branch.ps1; never commit`n*`n") }

# steamcmd resolves force_install_dir relative to its own folder unless the path is absolute
$target = [IO.Path]::GetFullPath($target)
$args = @('+force_install_dir', $target, '+login', $Username, '+app_update', "$appId", '-beta', $Beta)
if ($BetaPassword) { $args += @('-betapassword', $BetaPassword) }
$args += @('validate', '+quit')

Write-Host "Fetching branch '$Beta' of app $appId into $target as $Username (answer any password or Steam Guard prompt below)"
# interactive on purpose: the first login needs the console. exit code 0 is success; 5 is a failed login, 8 a
# failed app_update (wrong branch name or password, or the account does not own the game)
& $SteamCmd @args
$code = $LASTEXITCODE
if ($code -ne 0) { throw "steamcmd exited $code. 5 = login failed (password, Steam Guard), 8 = app_update failed (branch name, beta password, ownership)." }

$info = Join-Path $target 'release_info.json'
if (-not (Test-Path $info)) { throw "steamcmd finished but $info is missing; the download is incomplete." }
$release = Get-Content $info -Raw | ConvertFrom-Json
[ordered]@{ beta = $Beta; username = $Username; appId = $appId } | ConvertTo-Json | Set-Content $config -Encoding ASCII
Write-Host "Branch '$($release.branch)' version $($release.version) ($($release.commit)) is at $target" -ForegroundColor Green
Write-Host 'Next: ref_refresh_decompiled branch=<name> from a session, or scripts/refresh-branches.ps1 to decompile every stale branch.'
