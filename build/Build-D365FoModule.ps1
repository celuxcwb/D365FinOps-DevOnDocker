[CmdletBinding()]
param(
    # Output folder. Default: <root>\module-build\<version> (outside the repository: build outputs are never committed).
    [string]$OutputDirectory
)
# Builds the D365FinOps.DevOnDocker module from this repository:
#   <out>\D365FinOps.DevOnDocker\              the module folder (what Install-Module puts on a machine)
#   <out>\D365FinOps.DevOnDocker.<ver>.nupkg   the package as the PowerShell Gallery stores it, for a local feed test
# Only the files the commands need go in: scripts, tools, runtime, base image recipe, banner, sample model, license and
# README. Not docs, tests, the Visual Studio extension source or build scripts. Publishing is a separate, manual step.
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
. (Join-Path $repo 'tools\D365Fo.Common.ps1')
$name = 'D365FinOps.DevOnDocker'
$manifest = Test-ModuleManifest (Join-Path $repo "$name.psd1")
$version = $manifest.Version.ToString()
if (-not $OutputDirectory) { $OutputDirectory = Join-Path (Get-D365Root) "module-build\$version" }
$moduleDir = Join-Path $OutputDirectory $name
if (Test-Path -LiteralPath $moduleDir) { Remove-Item -LiteralPath $moduleDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $moduleDir | Out-Null

$files = @("$name.psd1", "$name.psm1", 'LICENSE', 'README.md', 'New-D365FoInstance.ps1', 'Test-D365FoPrerequisites.ps1',
    'Install-D365FoPrerequisites.ps1', 'Install-D365FoVsExtension.ps1')
$folders = @('tools', 'runtime', 'images\base', 'assets', 'samples')
foreach ($f in $files) { Copy-Item -LiteralPath (Join-Path $repo $f) -Destination $moduleDir }
foreach ($d in $folders) {
    $dest = Join-Path $moduleDir $d
    New-Item -ItemType Directory -Force -Path (Split-Path $dest) | Out-Null
    Copy-Item -LiteralPath (Join-Path $repo $d) -Destination $dest -Recurse
}
# Never ship local-only files that may sit in a working copy.
Get-ChildItem -LiteralPath $moduleDir -Recurse -File -Force |
    Where-Object { $_.Name -in 'config.json', 'private-denylist.txt' -or $_.Extension -in '.pfx', '.cer', '.key', '.log', '.zip', '.nupkg', '.bak' } |
    Remove-Item -Force

# Every exported function must exist once the module loads from the built folder.
$check = powershell.exe -NoProfile -Command "Import-Module '$moduleDir\$name.psd1' -ErrorAction Stop; (Get-Command -Module $name).Name -join ','"
if ($LASTEXITCODE -ne 0) { throw "The built module does not load: $check" }
$missing = @($manifest.ExportedFunctions.Keys | Where-Object { ($check -split ',') -notcontains $_ })
if ($missing) { throw "Functions in the manifest but not in the module: $($missing -join ', ')" }

# .nupkg: an OPC package with the .nuspec, the files and the manifest relationship, as nuget.exe pack writes it.
Add-Type -AssemblyName WindowsBase
$nupkg = Join-Path $OutputDirectory "$name.$version.nupkg"
if (Test-Path -LiteralPath $nupkg) { Remove-Item -LiteralPath $nupkg -Force }
$psData = $manifest.PrivateData.PSData
$esc = { param($s) [Security.SecurityElement]::Escape([string]$s) }
$tags = (@($psData.Tags) + 'PSModule' + ($manifest.ExportedFunctions.Keys | ForEach-Object { "PSFunction_$_"; "PSCommand_$_" })) -join ' '
$nuspec = @"
<?xml version="1.0" encoding="utf-8"?>
<package xmlns="http://schemas.microsoft.com/packaging/2011/08/nuspec.xsd">
  <metadata>
    <id>$name</id>
    <version>$version</version>
    <authors>$(& $esc $manifest.Author)</authors>
    <owners>$(& $esc $manifest.Author)</owners>
    <description>$(& $esc $manifest.Description)</description>
    <releaseNotes>$(& $esc $psData.ReleaseNotes)</releaseNotes>
    <requireLicenseAcceptance>false</requireLicenseAcceptance>
    <copyright>$(& $esc $manifest.Copyright)</copyright>
    <tags>$(& $esc $tags)</tags>
    <licenseUrl>$(& $esc $psData.LicenseUri)</licenseUrl>
    <projectUrl>$(& $esc $psData.ProjectUri)</projectUrl>
  </metadata>
</package>
"@
$pkg = [IO.Packaging.Package]::Open($nupkg, [IO.FileMode]::Create)
try {
    function Add-Part([string]$RelativePath, [byte[]]$Bytes) {
        $uri = [IO.Packaging.PackUriHelper]::CreatePartUri([Uri]::new(($RelativePath -replace '\\', '/'), [UriKind]::Relative))
        $part = $pkg.CreatePart($uri, 'application/octet', [IO.Packaging.CompressionOption]::Normal)
        $s = $part.GetStream(); try { $s.Write($Bytes, 0, $Bytes.Length) } finally { $s.Dispose() }
        $part
    }
    $spec = Add-Part "$name.nuspec" ([Text.UTF8Encoding]::new($false).GetBytes($nuspec))
    [void]$pkg.CreateRelationship($spec.Uri, [IO.Packaging.TargetMode]::Internal, 'http://schemas.microsoft.com/packaging/2010/07/manifest')
    foreach ($f in Get-ChildItem -LiteralPath $moduleDir -Recurse -File) {
        [void](Add-Part $f.FullName.Substring($moduleDir.Length + 1) ([IO.File]::ReadAllBytes($f.FullName)))
    }
} finally { $pkg.Close() }

[pscustomobject]@{
    Name = $name; Version = $version; Module = $moduleDir; Package = $nupkg
    Files = @(Get-ChildItem -LiteralPath $moduleDir -Recurse -File).Count; PackageKB = [math]::Round((Get-Item $nupkg).Length / 1KB)
}
