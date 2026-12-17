[CmdletBinding()]
param(
    # Official WebRoot from the local cache (never modified).
    [Parameter(Mandatory)][string]$Source,
    # Per-instance WebRoot. Created if missing; if present, only its config files are reset.
    [Parameter(Mandatory)][string]$Destination,
    # Files the container rewrites at start. They become private copies; everything else is a hard link.
    [string[]]$PrivatePatterns = @('*.config'),
    [switch]$ResetConfigs
)
# Builds a per-instance WebRoot that the container mounts read-write at C:\AOSService\WebRoot,
# so no copy into the container writable layer is needed. Hard links make it almost free in time and
# disk. The only files the initializer rewrites (*.config) are real copies, so a write inside the
# container never reaches the shared cache. Test-InstanceWebRoot.ps1 verifies this before mounting.
$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'D365Fo.FileLinks.ps1')

$Source = (Resolve-Path -LiteralPath $Source).ProviderPath.TrimEnd('\')
if (-not (Test-Path -LiteralPath (Join-Path $Source 'bin\AOSKernel.dll'))) { throw "Not a D365FO WebRoot: $Source" }
$sw = [Diagnostics.Stopwatch]::StartNew()
$created = $false
if (-not (Test-Path -LiteralPath $Destination)) {
    New-Item -ItemType Directory -Path $Destination | Out-Null
    $Destination = (Resolve-Path -LiteralPath $Destination).ProviderPath.TrimEnd('\')
    $files = [IO.Directory]::EnumerateFiles($Source, '*', [IO.SearchOption]::AllDirectories)
    $count = 0
    foreach ($file in $files) {
        $relative = $file.Substring($Source.Length + 1)
        $target = Join-Path $Destination $relative
        $dir = [IO.Path]::GetDirectoryName($target)
        if (-not [IO.Directory]::Exists($dir)) { [IO.Directory]::CreateDirectory($dir) | Out-Null }
        [D365Fo.FileLinks]::Create($target, $file)
        $count++
    }
    $created = $true
} else {
    $Destination = (Resolve-Path -LiteralPath $Destination).ProviderPath.TrimEnd('\')
    $count = 0
}

# Materialize private copies: remove the link and write a fresh copy from the source.
$private = 0
foreach ($pattern in $PrivatePatterns) {
    foreach ($file in Get-ChildItem -LiteralPath $Source -Filter $pattern -Recurse -File) {
        $relative = $file.FullName.Substring($Source.Length + 1)
        $target = Join-Path $Destination $relative
        $isLinked = (Test-Path -LiteralPath $target) -and ([D365Fo.FileLinks]::Count($target) -gt 1)
        if ($created -or $ResetConfigs -or $isLinked -or -not (Test-Path -LiteralPath $target)) {
            if (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Force }
            Copy-Item -LiteralPath $file.FullName -Destination $target
            $private++
        }
    }
}

[pscustomobject]@{
    Source         = $Source
    Destination    = $Destination
    HardLinks      = $count
    PrivateCopies  = $private
    Seconds        = [math]::Round($sw.Elapsed.TotalSeconds, 1)
}
