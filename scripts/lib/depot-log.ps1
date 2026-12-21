# reads the outcome of a download_depot command from steam's console_log.txt lines. dot-source it.

# @{ Path } when the manifest finished, @{ Error } when steam refused it, $null while it is still running
function Find-DepotResult([string[]]$Lines, [string]$ManifestId) {
    foreach ($line in $Lines) {
        if ($line -match 'Depot download complete\s*:\s*"([^"]+)"\s*\(manifest (\d+)\)' -and $Matches[2] -eq $ManifestId) { return @{ Path = $Matches[1] } }
        if ($line -match '(Depot download failed.*)$') { return @{ Error = $Matches[1].Trim() } }
    }
    return $null
}
