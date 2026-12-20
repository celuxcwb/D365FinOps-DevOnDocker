# Resume checkpoints of New-D365FoInstance (<instance>\instance\checkpoint.json).
# Each finished step records what it produced and the inputs it depends on. A new run of the same command reuses a
# step only when its recorded inputs still match and its output is still there; anything else runs again.
# The file holds names, versions, paths and hashes only: no passwords, tokens or tenant secrets.

function Read-D365Checkpoint([Parameter(Mandatory)][string]$Path) {
    $cp = [ordered]@{ schema = 1; steps = [ordered]@{} }
    if (Test-Path -LiteralPath $Path) {
        try {
            $json = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json
            if ($json.schema -eq 1 -and $json.steps) {
                foreach ($p in $json.steps.PSObject.Properties) { $cp.steps[$p.Name] = $p.Value }
            }
        } catch { Write-Warning "Ignoring an unreadable checkpoint ($Path): $($_.Exception.Message)" }
    }
    $cp
}

function Save-D365Checkpoint {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][Collections.IDictionary]$Checkpoint,
          [Parameter(Mandatory)][string]$Step, [Collections.IDictionary]$Data)
    if ($Data) {
        $entry = [ordered]@{}
        foreach ($k in $Data.Keys) { $entry[$k] = $Data[$k] }
        $entry.updatedUtc = [DateTime]::UtcNow.ToString('o')
        $Checkpoint.steps[$Step] = [pscustomobject]$entry
    } else { $Checkpoint.steps.Remove($Step) }
    $Checkpoint.updatedUtc = [DateTime]::UtcNow.ToString('o')
    # Written to a temporary file and moved, so an interruption never leaves half a file behind.
    $tmp = "$Path.$PID.tmp"
    New-Item -ItemType Directory -Force -Path (Split-Path $Path) | Out-Null
    [IO.File]::WriteAllText($tmp, ($Checkpoint | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
    Move-Item -LiteralPath $tmp -Destination $Path -Force
}

function Get-D365Fingerprint([Parameter(Mandatory)][Collections.IDictionary]$Inputs) {
    $text = ($Inputs.Keys | Sort-Object | ForEach-Object { "$_=$(@($Inputs[$_]) -join ',')" }) -join "`n"
    $sha = [Security.Cryptography.SHA256]::Create()
    try { -join ($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($text)) | ForEach-Object { $_.ToString('x2') }) } finally { $sha.Dispose() }
}

# Readable list of the inputs that differ between a recorded step and this run ("httpsPort 23449 -> 23450").
function Compare-D365Inputs([object]$Recorded, [Parameter(Mandatory)][Collections.IDictionary]$Current) {
    $old = @{}
    if ($Recorded) { foreach ($p in $Recorded.PSObject.Properties) { $old[$p.Name] = @($p.Value) -join ',' } }
    foreach ($k in ($Current.Keys | Sort-Object)) {
        $now = @($Current[$k]) -join ','
        if (-not $old.ContainsKey($k)) { "$k (not recorded) -> $now" }
        elseif ($old[$k] -ne $now) { "$k $($old[$k]) -> $now" }
    }
}

# Hash of a folder's file list (relative path, size, last write time): cheap, and changes with any edit, added or
# removed file. Used to tell whether custom model source changed since it was compiled.
function Get-D365FolderHash([Parameter(Mandatory)][string]$Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Container)) { return '' }
    $full = (Resolve-Path -LiteralPath $Path).Path.TrimEnd('\')
    $lines = Get-ChildItem -LiteralPath $full -Recurse -File -Force -ErrorAction Stop |
        ForEach-Object { '{0}|{1}|{2}' -f $_.FullName.Substring($full.Length + 1).ToLowerInvariant(), $_.Length, $_.LastWriteTimeUtc.Ticks } |
        Sort-Object
    Get-D365Fingerprint ([ordered]@{ files = ($lines -join "`n") })
}
