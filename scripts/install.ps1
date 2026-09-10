<#
.SYNOPSIS
  Builds the sts2-dev-mcp server and registers it with Claude Code at user scope.

.DESCRIPTION
  Publishes the server into dist/ and runs `claude mcp add` so every Claude Code session on this machine can call
  the env_*, ref_* and knowledge_* tools. Idempotent: an existing registration is replaced. The workspace root
  (the folder holding sts2-mod-boilerplate and decompiled) is pinned through the STS2MODS_ROOT environment
  variable so the server never guesses.

.PARAMETER Scope
  Claude Code MCP scope: user (default), project or local.

.PARAMETER SkipBuild
  Register the existing dist/ build without publishing again.

.EXAMPLE
  pwsh scripts/install.ps1
#>
[CmdletBinding()]
param(
    [ValidateSet('user', 'project', 'local')] [string]$Scope = 'user',
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$root = Split-Path -Parent $repo
$dist = Join-Path $repo 'dist'
$dll = Join-Path $dist 'Sts2DevMcp.dll'

foreach ($required in @('sts2-mod-boilerplate', 'decompiled')) {
    if (-not (Test-Path (Join-Path $root $required))) { throw "Expected $required next to this repo at $root; the server needs both." }
}
if (-not (Get-Command claude -ErrorAction SilentlyContinue)) { throw 'claude CLI not found on PATH.' }

if (-not $SkipBuild) {
    Write-Host "Publishing server to $dist"
    dotnet publish (Join-Path $repo 'Sts2DevMcp.csproj') -c Release -o $dist --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit $LASTEXITCODE)" }
}
if (-not (Test-Path $dll)) { throw "Build output missing: $dll" }

# replace any previous registration so the path and env stay current. windows powershell 5.1 turns a native
# command's stderr into a terminating error under Stop, and `remove` complains when nothing is registered yet
$previous = $ErrorActionPreference
$ErrorActionPreference = 'Continue'
& claude mcp remove sts2-dev-mcp --scope $Scope 2>&1 | Out-Null
$ErrorActionPreference = $previous
& claude mcp add sts2-dev-mcp --scope $Scope --env "STS2MODS_ROOT=$root" -- dotnet $dll
if ($LASTEXITCODE -ne 0) { throw "claude mcp add failed (exit $LASTEXITCODE)" }

Write-Host "Registered sts2-dev-mcp ($Scope scope) -> dotnet $dll" -ForegroundColor Green
Write-Host 'Verify with: claude mcp list   (then call env_detect_paths from any session)'
