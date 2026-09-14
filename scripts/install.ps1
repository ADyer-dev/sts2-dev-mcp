<#
.SYNOPSIS
  Registers the sts2-dev-mcp launcher with Claude Code at user scope and fetches the newest build.

.DESCRIPTION
  Runs once per machine. Claude Code is pointed at scripts/launch.cmd, which fetches the newest GitHub release
  of the server into dist/<tag>/ every time a session starts, so a merge to main reaches the next session with
  no further install. The workspace root (the folder holding sts2-mod-boilerplate and decompiled) is pinned
  through the STS2MODS_ROOT environment variable so the server never guesses.

  The releases are built by .github/workflows/release.yml. Fetching them needs the gh cli signed in to an
  account that can read this repository; without that, or before the first release exists, the launcher runs
  the local publish in dist/local instead, which this script produces when nothing else is available or when
  -Build is given.

.PARAMETER Scope
  Claude Code MCP scope: user (default), project or local.

.PARAMETER Build
  Also publish this checkout into dist/local. Set STS2_DEV_MCP_LOCAL=1 in the environment to make the
  launcher prefer it over releases while working on the server.

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File scripts/install.ps1
#>
[CmdletBinding()]
param(
    [ValidateSet('user', 'project', 'local')] [string]$Scope = 'user',
    [switch]$Build
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$root = Split-Path -Parent $repo
$dist = Join-Path $repo 'dist'
$launcher = Join-Path $PSScriptRoot 'launch.cmd'
$update = Join-Path $PSScriptRoot 'launch-update.ps1'
$current = Join-Path $dist 'current.txt'

foreach ($required in @('sts2-mod-boilerplate', 'decompiled')) {
    if (-not (Test-Path (Join-Path $root $required))) { throw "Expected $required next to this repo at $root; the server needs both." }
}
# resolve claude to its .cmd/.exe entry point, never the npm claude.ps1 shim: invoking a .ps1 lets the
# powershell parameter binder swallow the bare `--` token, so `cmd /c launcher` is consumed by the variadic
# --env option and `claude mcp add` fails with "missing required argument 'commandOrUrl'"
$claude = (Get-Command claude -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source
if (-not $claude) { throw 'claude CLI (.cmd or .exe) not found on PATH.' }

# windows powershell 5.1 turns a native command's stderr into a terminating error under Stop
$ErrorActionPreference = 'Continue'
$ghReady = $false
if (Get-Command gh -ErrorAction SilentlyContinue) {
    & gh auth status 2>&1 | Out-Null
    $ghReady = ($LASTEXITCODE -eq 0)
}
if (-not $ghReady) { Write-Warning 'gh cli missing or not signed in: the launcher cannot fetch releases and will use dist/local only.' }

# let the launcher's own update step try first, so the install ends in the same state a session start would
Remove-Item $current -ErrorAction SilentlyContinue
& powershell -NoProfile -ExecutionPolicy Bypass -File $update
$fetched = Test-Path $current

if ($Build -or -not $fetched) {
    $local = Join-Path $dist 'local'
    Write-Host "Publishing this checkout to $local"
    dotnet publish (Join-Path $repo 'Sts2DevMcp.csproj') -c Release -o $local --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit $LASTEXITCODE)" }
    if (-not $fetched) { & powershell -NoProfile -ExecutionPolicy Bypass -File $update }
}
if (-not (Test-Path $current)) { throw 'No build available after fetch and publish; see the messages above.' }

# replace any previous registration so the command and env stay current. `remove` complains when nothing is
# registered yet, which is fine
& $claude mcp remove sts2-dev-mcp --scope $Scope 2>&1 | Out-Null
& $claude mcp add sts2-dev-mcp --scope $Scope --env "STS2MODS_ROOT=$root" -- cmd /c $launcher
if ($LASTEXITCODE -ne 0) { throw "claude mcp add failed (exit $LASTEXITCODE)" }

# the shared dll from the previous install layout is no longer read; drop it when nothing has it open
foreach ($stale in (Get-ChildItem $dist -File -ErrorAction SilentlyContinue | Where-Object Name -ne 'current.txt')) {
    Remove-Item $stale.FullName -ErrorAction SilentlyContinue
}

Write-Host "Registered sts2-dev-mcp ($Scope scope) -> cmd /c $launcher" -ForegroundColor Green
Write-Host "Current build: $(Get-Content $current)"
Write-Host 'Verify with: claude mcp list   (then call env_detect_paths from any session)'
