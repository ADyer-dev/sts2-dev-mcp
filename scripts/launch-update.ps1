<#
.SYNOPSIS
  Chooses the build scripts/launch.cmd runs, fetching a newer GitHub release first when one exists.

.DESCRIPTION
  Every release is unpacked into its own folder, dist/<tag>/, so a session that is already running never locks
  the file a new session needs; the shared-dll install this replaces could not be updated until every Claude
  Code session was closed. The chosen dll path is written to dist/current.txt for launch.cmd to read.

  Order of preference:
    1. dist/local (a dotnet publish of this checkout) when STS2_DEV_MCP_LOCAL=1, for working on the server itself
    2. the newest release on GitHub, downloaded through the authenticated gh cli when not yet present
    3. offline or no release yet: the newest release folder already on disk, else dist/local

  Only stderr is used for messages. launch.cmd also redirects stdout, but the server's protocol stream must
  never see stray text, so nothing here writes to the output pipeline on purpose. Exit code 1 means no build
  could be found at all; launch.cmd then refuses to start.

.NOTES
  STS2_DEV_MCP_REPO overrides the owner/repo the releases are fetched from.
#>
[CmdletBinding()]
param()

# native commands (gh) write progress to stderr; under Stop that would become a terminating error in 5.1
$ErrorActionPreference = 'Continue'
$repo = Split-Path -Parent $PSScriptRoot
$dist = Join-Path $repo 'dist'
$current = Join-Path $dist 'current.txt'
$remote = if ($env:STS2_DEV_MCP_REPO) { $env:STS2_DEV_MCP_REPO } else { 'ADyer-dev/sts2-dev-mcp' }
# fetched builds kept on disk; independent of the five releases the workflow keeps on github
$keep = 3
New-Item -ItemType Directory -Force $dist | Out-Null

function Write-Log([string]$message) { [Console]::Error.WriteLine("sts2-dev-mcp: $message") }
function Set-Current([string]$dll) { [IO.File]::WriteAllText($current, $dll); exit 0 }
function Get-LocalReleases {
    Get-ChildItem $dist -Directory -Filter 'build-*' -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending
}

$local = Join-Path $dist 'local\Sts2DevMcp.dll'
if ($env:STS2_DEV_MCP_LOCAL -eq '1') {
    if (Test-Path $local) { Set-Current $local }
    else { Write-Log 'STS2_DEV_MCP_LOCAL=1 but dist/local is missing; run scripts/install.ps1 -Build' }
}

# ask github for the newest release tag; any failure (offline, gh missing, no release yet) falls through
$tag = $null
if (Get-Command gh -ErrorAction SilentlyContinue) {
    $tag = (& gh release view --repo $remote --json tagName -q .tagName 2>$null | Select-Object -First 1)
    if ($LASTEXITCODE -ne 0 -or -not $tag) { $tag = $null }
}

if ($tag) {
    $target = Join-Path $dist $tag
    $dll = Join-Path $target 'Sts2DevMcp.dll'
    if (-not (Test-Path $dll)) {
        # download into a per-process folder, then move it into place; a session that raced us may already have won
        $tmp = Join-Path $dist ".tmp-$PID"
        try {
            Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue
            New-Item -ItemType Directory -Force $tmp | Out-Null
            & gh release download $tag --repo $remote --pattern Sts2DevMcp.zip --dir $tmp 2>$null
            if ($LASTEXITCODE -ne 0) { throw "gh release download exited $LASTEXITCODE" }
            $zip = Join-Path $tmp 'Sts2DevMcp.zip'
            Expand-Archive -Path $zip -DestinationPath $tmp -Force
            Remove-Item $zip
            if (-not (Test-Path $target)) { Move-Item $tmp $target }
            Write-Log "fetched $tag"
        }
        catch { Write-Log "update to $tag failed: $_" }
        finally { Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue }
    }
    if (Test-Path $dll) {
        # older builds still in use by running sessions are locked and simply survive until the next start
        Get-LocalReleases | Select-Object -Skip $keep | ForEach-Object {
            Remove-Item -Recurse -Force $_.FullName -ErrorAction SilentlyContinue
        }
        Set-Current $dll
    }
}

$fallback = Get-LocalReleases | Select-Object -First 1
if ($fallback) { Set-Current (Join-Path $fallback.FullName 'Sts2DevMcp.dll') }
if (Test-Path $local) { Set-Current $local }
Write-Log 'no build found: no GitHub release reachable and no dist/local; run scripts/install.ps1 -Build'
exit 1
