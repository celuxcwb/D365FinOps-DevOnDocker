[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Application,
    [Parameter(Mandatory)][string]$Platform,
    # UDE PackagesLocalDirectory of the same application build.
    [Parameter(Mandatory)][string]$UdePackages,
    [Parameter(Mandatory)][string]$LcsProjectId,
    [string]$CacheRoot = (Join-Path $(if ($env:D365FO_ROOT) { $env:D365FO_ROOT } else { 'C:\D365Finops' }) 'Cache'),
    [string]$ModuleExclusion = '^ATL|Tests?$|^DemoData|FormAdaptor$|^FleetManagement|^CommunityDrivenEngineering',
    [int]$Parallelism = 8
)
# Builds (or completes) the per-version cache, idempotently:
#   <cache>\<app>\lcs\{Code,ETWManifest,inner}   entries of the official LCS application package, read by HTTP Range
#   <cache>\<app>\WebRoot                        release WebRoot (tools\New-ReleaseWebRoot.ps1)
#   <cache>\<app>\PackagesLocalDirectory         hard-link snapshot of the UDE packages (shared read-only by instances)
#   <cache>\<app>\cache.json                     what was done, from where, and how much was reused
# Minor updates: an entry whose name, size and CRC32 match one already cached for another build is hard-linked
# from there instead of downloaded, so a new build of the same train only downloads what changed.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'D365Fo.Common.ps1')

$root = Join-Path $CacheRoot $Application
$cacheFile = Join-Path $root 'cache.json'
New-Item -ItemType Directory -Force -Path $root | Out-Null
$state = if (Test-Path -LiteralPath $cacheFile) { Get-Content -LiteralPath $cacheFile -Raw | ConvertFrom-Json } else {
    [pscustomobject]@{ schema = 1; application = $Application; platform = $Platform; createdUtc = [DateTime]::UtcNow.ToString('o'); stages = [pscustomobject]@{} }
}
if ($state.platform -ne $Platform) { throw "Cache $root was built for platform $($state.platform), not $Platform." }
function Save-State {
    # Write to a temp file, then swap it in. A scanner or indexer can hold cache.json open for a moment,
    # so retry the swap instead of failing a run that has already done the slow work.
    $tmp = "$cacheFile.tmp"
    $state | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $tmp -Encoding UTF8
    for ($i = 1; ; $i++) {
        try { Move-Item -LiteralPath $tmp -Destination $cacheFile -Force -ErrorAction Stop; return }
        catch { if ($i -ge 30) { throw "Could not update $cacheFile after $i attempts: $($_.Exception.Message)" }; Start-Sleep -Seconds 2 }
    }
}
function Set-Stage([string]$Name, $Value) { $state.stages | Add-Member -NotePropertyName $Name -NotePropertyValue $Value -Force; Save-State }

# ---------- 1. Official package entries (delta against other cached builds) ----------
$groups = @(
    @{ g = 'Code'; prefix = 'AOSService/Code/'; match = { param($n) $n.StartsWith('AOSService/Code/') } }
    @{ g = 'ETWManifest'; prefix = 'AOSService/ETWManifest/'; match = { param($n) $n.StartsWith('AOSService/ETWManifest/') } }
    @{ g = 'inner'; prefix = 'AOSService/Packages/files/'; match = { param($n) $n -match '^AOSService/Packages/files/dynamicsax-(clickonce-[a-z]+|productconfiguration)\.[0-9.]+\.zip$' } }
)
function Get-RelativePath($entryName, $prefix) { [Uri]::UnescapeDataString($entryName.Substring($prefix.Length)).Replace('/', '\') }

# Whether this run finds the cache already complete: the stage figures then describe the run that built it.
$alreadyCached = [bool]($state.stages.lcs -and $state.stages.webroot -and $state.stages.packages)

if (-not $state.stages.lcs) {
    Write-D365Info "Resolving the official package of $Application in the LCS Shared Asset Library"
    $token = Get-D365AzToken 'https://lcsapi.lcs.dynamics.com'
    $h = @{ Authorization = "Bearer $token"; Accept = 'application/json' }
    $assets = (Invoke-WebRequest -UseBasicParsing -Uri 'https://lcsapi.lcs.dynamics.com/box/fileasset/GetSharedAssets?fileType=10' -Headers $h).Content | ConvertFrom-Json
    while ($assets.Count -eq 1 -and $assets[0] -is [array]) { $assets = $assets[0] }
    $fileName = "FinanceAndOperations_${Application}_Application.zip"
    $asset = $assets | Where-Object FileName -eq $fileName | Select-Object -First 1
    if (-not $asset) {
        $train = ($Application -split '\.')[0..2] -join '.'
        $available = ($assets | Where-Object FileName -like "FinanceAndOperations_$train.*_Application.zip" | ForEach-Object { $_.FileName -replace '^FinanceAndOperations_|_Application\.zip$' }) -join ', '
        throw "LCS has no application package for $Application. Available in ${train}: $available"
    }
    $sas = ((Invoke-WebRequest -UseBasicParsing -Uri "https://lcsapi.lcs.dynamics.com/box/fileasset/GetFileAsset/${LcsProjectId}?assetId=$($asset.Id)" -Headers $h).Content | ConvertFrom-Json).FileLocation
    $token = $null; $h = $null
    if (-not $sas) { throw "LCS returned no download location for $fileName (project $LcsProjectId)." }

    if (-not ('D365Fo.RemoteZip' -as [type])) {
        Add-Type -Path (Join-Path $PSScriptRoot 'RemoteZip.cs') -ReferencedAssemblies System.Net.Http, System.IO.Compression, System.Linq, System.Core
    }
    $index = [D365Fo.RemoteZip]::List($sas)
    Write-D365Info ("Package {0}: {1:N2} GB, {2:N0} entries in the central directory" -f $fileName, ($asset.SizeByte / 1GB), $index.Count)

    # Known entries of other cached builds: name|size|crc -> file on disk
    $known = @{}
    foreach ($other in Get-ChildItem -LiteralPath $CacheRoot -Directory | Where-Object { $_.Name -ne $Application } | Sort-Object LastWriteTime -Descending) {
        $ej = Join-Path $other.FullName 'lcs\entries.json'
        if (-not (Test-Path -LiteralPath $ej)) { continue }
        foreach ($e in (Get-Content -LiteralPath $ej -Raw | ConvertFrom-Json)) {
            $k = "$($e.n)|$($e.s)|$($e.c)"
            if (-not $known.ContainsKey($k)) {
                $grp = $groups | Where-Object g -eq $e.g
                $known[$k] = Join-Path $other.FullName ("lcs\$($e.g)\" + (Get-RelativePath $e.n $grp.prefix))
            }
        }
    }

    $lcsRoot = Join-Path $root 'lcs'
    if (Test-Path -LiteralPath $lcsRoot) { cmd /c rmdir /s /q "$lcsRoot" }
    $manifest = [Collections.Generic.List[object]]::new()
    $reused = 0; $reusedBytes = 0L; $downloaded = 0L; $downloadedFiles = 0; $requests = 0
    foreach ($grp in $groups) {
        $entries = @($index | Where-Object { -not $_.Name.EndsWith('/') -and $_.Size -gt 0 -and (& $grp.match $_.Name) })
        $toDownload = [Collections.Generic.List[D365Fo.RemoteZipEntry]]::new()
        foreach ($e in $entries) {
            $manifest.Add([ordered]@{ g = $grp.g; n = $e.Name; s = $e.Size; c = $e.Crc32 })
            $k = "$($e.Name)|$($e.Size)|$($e.Crc32)"
            $target = Join-Path $lcsRoot ("$($grp.g)\" + (Get-RelativePath $e.Name $grp.prefix))
            if ($known.ContainsKey($k) -and (Test-Path -LiteralPath $known[$k])) {
                New-D365HardLink -Link $target -Existing $known[$k]
                $reused++; $reusedBytes += $e.Size
            } else { $toDownload.Add($e) }
        }
        if ($toDownload.Count -gt 0) {
            Write-D365Info ("{0}: {1} of {2} entries to download ({3:N1} MB compressed)" -f $grp.g, $toDownload.Count, $entries.Count, (($toDownload | Measure-Object CompressedSize -Sum).Sum / 1MB))
            $r = [D365Fo.RemoteZip]::Extract($sas, $toDownload.ToArray(), (Join-Path $lcsRoot $grp.g), $grp.prefix, $Parallelism)
            $downloaded += $r.DownloadedBytes; $downloadedFiles += $r.Files; $requests += $r.Requests
        } else {
            Write-D365Info "$($grp.g): all $($entries.Count) entries reused from the cache"
        }
    }
    $sas = $null
    $manifest | ConvertTo-Json -Compress | Set-Content -LiteralPath (Join-Path $lcsRoot 'entries.json') -Encoding UTF8
    $codePlatform = (Get-Item -LiteralPath (Join-Path $lcsRoot 'Code\bin\AOSKernel.dll')).VersionInfo.FileVersion.Trim()
    if ($codePlatform -ne $Platform) { throw "The LCS package platform ($codePlatform) differs from the UDE platform ($Platform)." }
    Set-Stage 'lcs' ([ordered]@{
        asset = $asset.Id; file = $fileName; packageBytes = [long]$asset.SizeByte; entries = $manifest.Count
        reusedEntries = $reused; reusedBytes = $reusedBytes; downloadedFiles = $downloadedFiles; downloadedBytes = $downloaded
        requests = $requests; completedUtc = [DateTime]::UtcNow.ToString('o')
    })
}
$lcs = $state.stages.lcs

# ---------- 2. Release WebRoot ----------
$finalWebRoot = Join-Path $root 'WebRoot'
if (-not $state.stages.webroot -and (Test-Path -LiteralPath (Join-Path $finalWebRoot 'bin'))) {
    # WebRoot.partial is only renamed after a complete build and platform check, so a WebRoot without
    # its stage record means the previous run stopped while saving state. Record it instead of rebuilding.
    Write-D365Info 'Release WebRoot already complete (state was not saved last time); recording it'
    Set-Stage 'webroot' ([ordered]@{ files = $null; seconds = $null; recovered = $true; completedUtc = [DateTime]::UtcNow.ToString('o') })
}
if (-not $state.stages.webroot) {
    if (Test-Path -LiteralPath $finalWebRoot) { cmd /c rmdir /s /q "$finalWebRoot" }
    Write-D365Info 'Building the release WebRoot (official Code + UDE resources)'
    $partial = Join-Path $root 'WebRoot.partial'
    if (Test-Path -LiteralPath $partial) { cmd /c rmdir /s /q "$partial" }
    $w = & (Join-Path $PSScriptRoot 'New-ReleaseWebRoot.ps1') -Code (Join-Path $root 'lcs\Code') -InnerPackages (Join-Path $root 'lcs\inner') `
        -EtwManifest (Join-Path $root 'lcs\ETWManifest') -PackagesLocalDirectory $UdePackages -Destination $partial
    if ($w.Platform -ne $Platform) { throw "WebRoot platform $($w.Platform) differs from $Platform." }
    Rename-Item -LiteralPath $partial -NewName 'WebRoot'
    Set-Stage 'webroot' ([ordered]@{ files = $w.TotalFiles; seconds = $w.Seconds; completedUtc = [DateTime]::UtcNow.ToString('o') })
}

# ---------- 3. PackagesLocalDirectory snapshot ----------
if (-not $state.stages.packages) {
    $modules = @(Get-ChildItem -LiteralPath $UdePackages -Directory -Attributes !ReparsePoint |
        Where-Object { $_.Name -ne 'bin' -and $_.Name -notmatch $ModuleExclusion } | ForEach-Object Name)
    Write-D365Info "Hard-linking $($modules.Count) UDE modules into the cache (no data copied)"
    $partial = Join-Path $root 'PackagesLocalDirectory.partial'
    if (Test-Path -LiteralPath $partial) { cmd /c rmdir /s /q "$partial" }
    $s = & (Join-Path $PSScriptRoot 'New-PackageSnapshot.ps1') -Source $UdePackages -Destination $partial -AllowModules $modules
    $pkgPlatform = (Get-Item -LiteralPath (Join-Path $partial 'bin\AOSKernel.dll')).VersionInfo.FileVersion.Trim()
    if ($pkgPlatform -ne $Platform) { throw "Package platform $pkgPlatform differs from $Platform." }
    Rename-Item -LiteralPath $partial -NewName 'PackagesLocalDirectory'
    Set-Stage 'packages' ([ordered]@{ modules = $modules.Count; hardLinks = $s.HardLinks; seconds = $s.Seconds; source = $UdePackages; completedUtc = [DateTime]::UtcNow.ToString('o') })
}

[pscustomobject][ordered]@{
    Root = $root
    WebRoot = Join-Path $root 'WebRoot'
    Packages = Join-Path $root 'PackagesLocalDirectory'
    Application = $Application
    Platform = $Platform
    LcsAsset = $lcs.asset
    PackageBytes = $lcs.packageBytes
    DownloadedBytes = $lcs.downloadedBytes
    ReusedEntries = $lcs.reusedEntries
    Entries = $lcs.entries
    Modules = $state.stages.packages.modules
    AlreadyCached = $alreadyCached
    BuiltUtc = $lcs.completedUtc
}
