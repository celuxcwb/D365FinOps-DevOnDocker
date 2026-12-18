[CmdletBinding()]
param(
    # Application build (10.0.NNNN.NN). Default: the active UDE (most recent X++ configuration).
    [string]$Version,
    # Dataverse environment of the UDE, for the official version catalog (optional).
    [string]$DataverseUrl,
    [string]$UdeRoot = "$env:LOCALAPPDATA\Microsoft\Dynamics365"
)
# Resolves application build, platform build, service update and PU without hard-coded versions.
# Sources: the UDE X++ configuration and binaries (authoritative), then the Developer Tools API catalog.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'D365Fo.Common.ps1')

$xppConfig = $null
if (-not $Version) {
    # The configuration Visual Studio uses (Configure Metadata > current), set by the D365 tools; else the newest file.
    $current = (Get-ItemProperty 'HKCU:\Software\Microsoft\Dynamics\AX7\Development\Configurations' -ErrorAction SilentlyContinue).CurrentMetadataConfig
    if ($current -and -not [IO.Path]::IsPathRooted($current)) { $current = Join-Path (Join-Path $UdeRoot 'XPPConfig') $current }
    $xppConfig = if ($current -and (Test-Path -LiteralPath $current)) { Get-Item -LiteralPath $current } else {
        Get-ChildItem -LiteralPath (Join-Path $UdeRoot 'XPPConfig') -Filter '*.json' -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTime -Descending | Select-Object -First 1
    }
    if (-not $xppConfig) { throw "No UDE X++ configuration found in $UdeRoot\XPPConfig. Pass -Version." }
    $cfg = Get-Content -LiteralPath $xppConfig.FullName -Raw | ConvertFrom-Json
    if ($cfg.FrameworkDirectory -notmatch '\\(10\.0\.\d+\.\d+)\\PackagesLocalDirectory\\?$') {
        throw "Unexpected FrameworkDirectory in $($xppConfig.Name)"
    }
    $Version = $Matches[1]
}
if ($Version -notmatch '^10\.0\.(\d+)\.(\d+)$') { throw "Invalid application build: $Version" }
$train = "10.0.$($Matches[1])"

$pld = Join-Path $UdeRoot "$Version\PackagesLocalDirectory"
foreach ($f in 'bin\AOSKernel.dll', 'bin\xppc.exe', 'bin\SyncEngine.exe') {
    if (-not (Test-Path -LiteralPath (Join-Path $pld $f))) {
        throw "UDE packages for $Version are not installed (missing $f). Open the environment once in Visual Studio to download them."
    }
}
$platform = (Get-Item -LiteralPath (Join-Path $pld 'bin\AOSKernel.dll')).VersionInfo.FileVersion.Trim()
$xppc = (Get-Item -LiteralPath (Join-Path $pld 'bin\xppc.exe')).VersionInfo.FileVersion.Trim()
if ($platform -notmatch '^7\.0\.\d+\.\d+$') { throw "Unexpected platform build: $platform" }

$catalog = $null
if ($DataverseUrl) {
    try {
        $org = $DataverseUrl.TrimEnd('/')
        $token = Get-D365AzToken $org
        $h = @{ Authorization = "Bearer $token"; dataverseEnvironmentUri = "$org/"; CorrelationId = [guid]::NewGuid().ToString() }
        $versions = Invoke-RestMethod -Uri 'https://developertools.powerplatform.microsoft.com/api/clientmetadata/finopsversions' -Headers $h
        $officialPlatform = Invoke-RestMethod -Uri "https://developertools.powerplatform.microsoft.com/api/clientmetadata/finopsplatbuild?version=$($Version.Replace('.','-'))" -Headers $h
        $token = $null
        $row = $versions | Where-Object appBuild -eq $train | Select-Object -First 1
        $catalog = [ordered]@{
            appVersion = $row.appVersion; platformUpdate = $row.platVersion
            officialPlatform = ([string]$officialPlatform).Trim('"', ' ')
        }
        if ($catalog.officialPlatform -and $catalog.officialPlatform -ne $platform) {
            throw "UDE binaries ($platform) differ from the official platform of $Version ($($catalog.officialPlatform))."
        }
    } catch {
        if ($_.Exception.Message -like 'UDE binaries*') { throw }
        Write-Warning "Version catalog unavailable ($($_.Exception.Message)); using the UDE binaries only."
    }
}

[pscustomobject][ordered]@{
    Application = $Version
    Train = $train
    Platform = $platform
    Xppc = $xppc
    AppVersion = $catalog.appVersion
    PlatformUpdate = $catalog.platformUpdate
    UdePackages = $pld
    XppConfig = if ($xppConfig) { $xppConfig.BaseName } else { $null }
}
