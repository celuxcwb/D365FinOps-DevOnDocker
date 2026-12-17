[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$WebRoot,
    [string[]]$PrivatePatterns = @('*.config')
)
# Safety gate before a read-write mount: every file the container rewrites must be a private
# copy (link count 1). Otherwise a write inside the container would change the shared cache.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'D365Fo.FileLinks.ps1')
$shared = foreach ($pattern in $PrivatePatterns) {
    Get-ChildItem -LiteralPath $WebRoot -Filter $pattern -Recurse -File | Where-Object {
        [D365Fo.FileLinks]::Count($_.FullName) -gt 1
    } | ForEach-Object FullName
}
if ($shared) {
    throw "Instance WebRoot has shared (hard-linked) files that the container rewrites. Run New-InstanceWebRoot.ps1 -ResetConfigs. Files: $($shared -join ', ')"
}
