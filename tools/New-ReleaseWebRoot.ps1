[CmdletBinding()]
param(
    # Folder with AOSService/Code extracted from the official package (see RemoteZip.cs).
    [Parameter(Mandatory)][string]$Code,
    # Folder with the inner package zips (dynamicsax-clickonce-*.zip, dynamicsax-productconfiguration.*.zip).
    [Parameter(Mandatory)][string]$InnerPackages,
    # The UDE PackagesLocalDirectory of the same application build (source of AxResource content).
    [Parameter(Mandatory)][string]$PackagesLocalDirectory,
    [Parameter(Mandatory)][string]$Destination,
    # Folder with AOSService/ETWManifest extracted from the official package (-> WebRoot\bin\Monitoring).
    [string]$EtwManifest,
    # Files the installer copies from PackagesLocalDirectory\bin into WebRoot (derived from an installed release).
    [string]$PldBinMap = (Join-Path $PSScriptRoot 'webroot-pldbin-map.json'),
    # Resource types the installer publishes into WebRoot\Resources.
    [string[]]$ResourceTypes = @('Images', 'Html', 'Scripts', 'Styles'),
    # When two modules ship the same resource file name: First or Last (alphabetical module order) wins.
    [ValidateSet('First', 'Last')][string]$CollisionPolicy = 'Last'
)
# Rebuilds the release WebRoot the way the official installer lays it out, from official sources only:
#   AOSService/Code                                   -> WebRoot
#   dynamicsax-clickonce-<name>.zip                   -> WebRoot\apps\<Name>
#   dynamicsax-productconfiguration.zip               -> WebRoot\ProductConfiguration
#   <Module>\<Model>\AxResource\ResourceContent\<T>\* -> WebRoot\Resources\<T>\*
#   AOSService/ETWManifest/*                          -> WebRoot\bin\Monitoring
#   PackagesLocalDirectory\bin\<file> (map)           -> WebRoot\bin[\Monitoring]
# Not yet reproduced: Retail/ApplicationRuntime connector DLLs and monaco-editor resources.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
if (Test-Path -LiteralPath $Destination) { throw "Destination exists: $Destination" }
$sw = [Diagnostics.Stopwatch]::StartNew()

& robocopy.exe $Code $Destination /E /COPY:DAT /DCOPY:DAT /MT:16 /R:1 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -gt 7) { throw "robocopy failed: $LASTEXITCODE" }
$global:LASTEXITCODE = 0   # robocopy 1-7 means success
$codeFiles = (Get-ChildItem -LiteralPath $Destination -Recurse -File).Count

$appNames = @{ projectclientaddin = 'ProjectClientAddIn'; retaildesignerhost = 'RetailDesignerHost'; workflow = 'Workflow' }
$inner = 0
foreach ($zip in Get-ChildItem -LiteralPath $InnerPackages -Filter *.zip) {
    if ($zip.Name -match '^dynamicsax-clickonce-([a-z]+)\.') {
        $name = if ($appNames[$Matches[1]]) { $appNames[$Matches[1]] } else { $Matches[1] }
        $target = Join-Path $Destination "apps\$name"
    } elseif ($zip.Name -match '^dynamicsax-productconfiguration\.') {
        $target = Join-Path $Destination 'ProductConfiguration'
    } else { continue }
    [IO.Compression.ZipFile]::ExtractToDirectory($zip.FullName, $target)
    $inner += (Get-ChildItem -LiteralPath $target -Recurse -File).Count
}

$resources = 0
$typeNames = @{ styles = 'styles' }
foreach ($content in Get-ChildItem -LiteralPath $PackagesLocalDirectory -Directory -Attributes !ReparsePoint |
         ForEach-Object { Get-ChildItem -LiteralPath $_.FullName -Directory -Attributes !ReparsePoint } |
         ForEach-Object { Join-Path $_.FullName 'AxResource\ResourceContent' } |
         Where-Object { Test-Path -LiteralPath $_ }) {
    foreach ($type in Get-ChildItem -LiteralPath $content -Directory | Where-Object { $ResourceTypes -contains $_.Name }) {
        $t = if ($typeNames[$type.Name.ToLower()]) { $typeNames[$type.Name.ToLower()] } else { $type.Name }
        $target = Join-Path $Destination "Resources\$t"
        New-Item -ItemType Directory -Force -Path $target | Out-Null
        foreach ($f in Get-ChildItem -LiteralPath $type.FullName -File) {
            $dst = Join-Path $target $f.Name
            $exists = Test-Path -LiteralPath $dst
            if (-not $exists -or $CollisionPolicy -eq 'Last') { Copy-Item -LiteralPath $f.FullName -Destination $dst -Force; if (-not $exists) { $resources++ } }
        }
    }
}

$pldBin = 0
if ($PldBinMap -and (Test-Path -LiteralPath $PldBinMap)) {
    foreach ($m in (Get-Content -LiteralPath $PldBinMap -Raw | ConvertFrom-Json)) {
        $src = Join-Path $PackagesLocalDirectory "bin\$($m.Source)"
        $dst = Join-Path $Destination $m.Target
        if ((Test-Path -LiteralPath $src) -and -not (Test-Path -LiteralPath $dst)) {
            New-Item -ItemType Directory -Force -Path (Split-Path $dst) | Out-Null
            Copy-Item -LiteralPath $src -Destination $dst; $pldBin++
        }
    }
}
$etw = 0
if ($EtwManifest) {
    $monitoring = Join-Path $Destination 'bin\Monitoring'
    New-Item -ItemType Directory -Force -Path $monitoring | Out-Null
    foreach ($f in Get-ChildItem -LiteralPath $EtwManifest -File -Recurse) {
        $dst = Join-Path $monitoring $f.Name
        if (-not (Test-Path -LiteralPath $dst)) { Copy-Item -LiteralPath $f.FullName -Destination $dst; $etw++ }
    }
}

[pscustomobject]@{
    Destination = $Destination
    PldBinFiles = $pldBin
    EtwManifestFiles = $etw
    CodeFiles = $codeFiles
    InnerPackageFiles = $inner
    ResourceFiles = $resources
    TotalFiles = (Get-ChildItem -LiteralPath $Destination -Recurse -File).Count
    Platform = (Get-Item (Join-Path $Destination 'bin\AOSKernel.dll')).VersionInfo.FileVersion
    Seconds = [math]::Round($sw.Elapsed.TotalSeconds, 1)
}
