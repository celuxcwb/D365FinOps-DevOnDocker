[CmdletBinding(SupportsShouldProcess)]
param(
    # Local .vsix to install. Default: the extension of a GitHub release of this project, checked against its SHA256SUMS.txt.
    [string]$Path,
    # Release tag (e.g. v0.3.0-alpha). Default: the newest release with the extension, pre-releases included.
    [string]$Release,
    [ValidatePattern('^[A-Za-z0-9-]+/[A-Za-z0-9._-]+$')][string]$Repository = 'celuxcwb/D365FinOps-DevOnDocker'
)
# Installs the D365 FinOps on Docker Tools extension into every Visual Studio 2022 and 2026 on this machine (for the
# current user, with each installation's own VSIXInstaller). Visual Studio must be closed. Nothing else is changed.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path -LiteralPath $vswhere)) { throw 'Visual Studio 2022 or 2026 was not found (no vswhere.exe).' }
# Installations with the editor (the extension's prerequisite): Community, Professional, Enterprise, not Build Tools.
# Windows PowerShell's ConvertFrom-Json returns a JSON array as one object: unrolled with ForEach-Object.
$instances = @(& $vswhere -all -prerelease -products * -version '[17.0,19.0)' -requires Microsoft.VisualStudio.Component.CoreEditor -format json |
    Out-String | ConvertFrom-Json | ForEach-Object { $_ })
if (-not $instances) { throw 'Visual Studio 2022 or 2026 was not found.' }
foreach ($i in $instances) { Write-Host "Found $($i.displayName) $($i.catalog.productDisplayVersion) ($($i.installationPath))" }

if ($Path) {
    $vsix = (Resolve-Path -LiteralPath $Path).Path
    if ([IO.Path]::GetExtension($vsix) -ne '.vsix') { throw "Not a .vsix file: $vsix" }
} else {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    $headers = @{ 'User-Agent' = 'D365FinOps-DevOnDocker'; Accept = 'application/vnd.github+json' }
    try {
        # Windows PowerShell returns a JSON array as one object: unrolled with ForEach-Object.
        $releases = @(Invoke-RestMethod "https://api.github.com/repos/$Repository/releases?per_page=30" -Headers $headers -UseBasicParsing |
            ForEach-Object { $_ })
    } catch {
        throw "The releases of $Repository could not be read ($($_.Exception.Message)). Download the .vsix from the release page and pass -Path."
    }
    $vsixPattern = '^D365FinOpsOnDockerTools-[0-9.]+\.vsix$'
    # Without -Release: the newest release that carries the extension (helper-only releases have no .vsix).
    $rel = $releases | Where-Object { -not $_.draft -and $(if ($Release) { $_.tag_name -eq $Release } else { @($_.assets | Where-Object name -match $vsixPattern).Count -gt 0 }) } |
        Select-Object -First 1
    if (-not $rel) { throw $(if ($Release) { "Release $Release not found in $Repository." } else { "No release of $Repository has a D365FinOpsOnDockerTools-*.vsix." }) }
    $asset = $rel.assets | Where-Object { $_.name -match $vsixPattern } | Select-Object -First 1
    $sums = $rel.assets | Where-Object { $_.name -eq 'SHA256SUMS.txt' } | Select-Object -First 1
    if (-not $asset) { throw "Release $($rel.tag_name) has no D365FinOpsOnDockerTools-*.vsix." }
    if (-not $sums) { throw "Release $($rel.tag_name) has no SHA256SUMS.txt to check the .vsix against." }
    $dir = Join-Path $env:TEMP "D365FinOps-DevOnDocker\$($rel.tag_name)"
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    $vsix = Join-Path $dir $asset.name
    Write-Host "Downloading $($asset.name) from release $($rel.tag_name)"
    Invoke-WebRequest $asset.browser_download_url -OutFile $vsix -UseBasicParsing -Headers @{ 'User-Agent' = 'D365FinOps-DevOnDocker' }
    $sumText = (Invoke-WebRequest $sums.browser_download_url -UseBasicParsing -Headers @{ 'User-Agent' = 'D365FinOps-DevOnDocker' }).Content
    if ($sumText -is [byte[]]) { $sumText = [Text.Encoding]::UTF8.GetString($sumText) }
    $expected = ($sumText -split "`n" | Where-Object { $_ -match "^([0-9a-fA-F]{64})\s+\*?$([regex]::Escape($asset.name))\s*$" } | ForEach-Object { $Matches[1] } | Select-Object -First 1)
    $actual = (Get-FileHash -LiteralPath $vsix -Algorithm SHA256).Hash
    if (-not $expected -or $actual -ne $expected.ToUpperInvariant()) {
        Remove-Item -LiteralPath $vsix -Force
        throw "SHA-256 of $($asset.name) does not match the release's SHA256SUMS.txt; nothing was installed."
    }
    Write-Host "SHA-256 checked: $($actual.Substring(0, 16))..."
}

if (-not $WhatIfPreference -and (Get-Process devenv -ErrorAction SilentlyContinue)) { throw 'Close Visual Studio first: the extension is installed while it is not running.' }

foreach ($i in $instances) {
    $installer = Join-Path $i.installationPath 'Common7\IDE\VSIXInstaller.exe'
    if (-not (Test-Path -LiteralPath $installer)) { Write-Warning "No VSIXInstaller in $($i.installationPath); skipped."; continue }
    $target = "$($i.displayName) $($i.catalog.productDisplayVersion)"
    if (-not $PSCmdlet.ShouldProcess($target, "Install $([IO.Path]::GetFileName($vsix))")) { continue }
    $p = Start-Process -FilePath $installer -ArgumentList @('/quiet', "/instanceIds:$($i.instanceId)", "`"$vsix`"") -Wait -PassThru
    # 0: installed; 1001: this version is already installed.
    $status = switch ($p.ExitCode) { 0 { 'installed' } 1001 { 'already installed' } default { "failed (VSIXInstaller exit $($p.ExitCode); log in %TEMP%\dd_VSIXInstaller_*.log)" } }
    Write-Host "$target`: $status"
    [pscustomobject]@{ VisualStudio = $target; InstanceId = $i.instanceId; Vsix = $vsix; Status = $status }
}
