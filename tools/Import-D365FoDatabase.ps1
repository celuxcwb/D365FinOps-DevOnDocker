[CmdletBinding()]
param(
    # Application version (10.0.NN) of the target build. The newest official database at or below it is used.
    [Parameter(Mandatory)][ValidatePattern('^10\.0\.\d+$')][string]$AppVersion,
    # Empty: no demo data (default). Demo: Contoso demo data.
    [ValidateSet('Empty', 'Demo')][string]$Kind = 'Empty',
    [Parameter(Mandatory)][string]$LcsProjectId,
    # Name of the restored template database. Default: D365Exp_Ms<Kind>_<version>. It is never handed to an
    # instance directly: instances get a copy (Copy-D365FoDatabase.ps1).
    [ValidatePattern('^D365Exp_[A-Za-z0-9_]+$')][string]$Database,
    [string]$CacheRoot = (Join-Path $(if ($env:D365FO_ROOT) { $env:D365FO_ROOT } else { 'C:\D365Finops' }) 'Cache\databases'),
    [string]$SqlServer = 'localhost'
)
# Official starting database from the LCS Shared Asset Library ("Finance + Operations (on-premises) ... Empty Data"):
# the .bak is read straight out of the zip (HTTP range requests, CRC checked), cached per asset, and restored once
# as a template database. Returns the template; reuses it when it already exists.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
. (Join-Path $PSScriptRoot 'D365Fo.Common.ps1')

function Invoke-Sql([string]$Query, [string]$Db = 'master') {
    $out = & sqlcmd -S $SqlServer -E -b -h -1 -W -d $Db -Q "SET NOCOUNT ON; $Query" 2>&1
    if ($LASTEXITCODE -ne 0) { throw "SQL failed: $($out -join ' ')" }
    @($out | Where-Object { $_ -and $_ -notmatch '^\s*$' })
}

# ---------- 1. Pick the official asset
$token = Get-D365AzToken 'https://lcsapi.lcs.dynamics.com'
$h = @{ Authorization = "Bearer $token"; Accept = 'application/json' }
try {
    $assets = (Invoke-WebRequest -UseBasicParsing -Uri 'https://lcsapi.lcs.dynamics.com/box/fileasset/GetSharedAssets?fileType=1' -Headers $h).Content | ConvertFrom-Json
    while ($assets.Count -eq 1 -and $assets[0] -is [array]) { $assets = $assets[0] }
    $candidates = @($assets | ForEach-Object { $_ } | Where-Object { $_.Name -match "^Microsoft Dynamics 365 Finance \+ Operations \(on-premises\), Version (10\.0\.\d+) $Kind Data$" } |
        ForEach-Object { [pscustomobject]@{ Asset = $_; Version = [version]([regex]::Match($_.Name, '10\.0\.\d+').Value) } } |
        Where-Object { $_.Version -le [version]$AppVersion } | Sort-Object Version -Descending)
    if (-not $candidates) { throw "LCS has no '$Kind Data' database at or below $AppVersion." }
    $asset = $candidates[0].Asset
    $assetVersion = $candidates[0].Version.ToString()
    if (-not $Database) { $Database = "D365Exp_Ms${Kind}_" + $assetVersion.Replace('.', '_') }

    if (Invoke-Sql "select 1 from sys.databases where name = N'$Database'") {
        $platform = @(Invoke-Sql "if object_id('SchemaVersion') is not null select top 1 BuildVersion from SchemaVersion else select ''" $Database)[0]
        return [pscustomobject]@{ Database = $Database; AppVersion = $assetVersion; Asset = $asset.Name; Platform = $platform; Reused = $true; DownloadedBytes = 0 }
    }

    # ---------- 2. Cached .bak (CRC checked while it is extracted from the remote zip)
    $dir = Join-Path $CacheRoot ($asset.Id)
    $state = Join-Path $dir 'database.json'
    $downloaded = 0L
    if (-not (Test-Path -LiteralPath $state)) {
        $sas = ((Invoke-WebRequest -UseBasicParsing -Uri "https://lcsapi.lcs.dynamics.com/box/fileasset/GetFileAsset/${LcsProjectId}?assetId=$($asset.Id)" -Headers $h).Content | ConvertFrom-Json).FileLocation
        if (-not $sas) { throw "LCS returned no download location for '$($asset.Name)' (project $LcsProjectId)." }
        if (-not ('D365Fo.RemoteZip' -as [type])) {
            Add-Type -Path (Join-Path $PSScriptRoot 'RemoteZip.cs') -ReferencedAssemblies System.Net.Http, System.IO.Compression, System.Linq, System.Core
        }
        $baks = @([D365Fo.RemoteZip]::List($sas) | Where-Object { $_.Name -match '\.bak$' })
        if ($baks.Count -ne 1) { throw "Expected one .bak in '$($asset.Name)', found $($baks.Count)." }
        Write-D365Info ("Downloading {0} from '{1}' ({2:N0} MB)" -f $baks[0].Name, $asset.Name, ($baks[0].CompressedSize / 1MB))
        $partial = "$dir.partial"
        if (Test-Path -LiteralPath $partial) { Remove-Item -LiteralPath $partial -Recurse -Force }
        $r = [D365Fo.RemoteZip]::Extract($sas, [D365Fo.RemoteZipEntry[]]$baks, $partial, '', 1)
        $sas = $null
        $downloaded = $r.DownloadedBytes
        $bakPath = Join-Path $partial $baks[0].Name
        [ordered]@{
            assetId = $asset.Id; assetName = $asset.Name; assetModified = $asset.ModifiedDate; appVersion = $assetVersion
            file = $baks[0].Name; bytes = $baks[0].Size; crc32 = ('{0:X8}' -f $baks[0].Crc32)
            sha256 = (Get-FileHash -LiteralPath $bakPath -Algorithm SHA256).Hash; downloadedUtc = [DateTime]::UtcNow.ToString('o')
        } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $partial 'database.json') -Encoding UTF8
        if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force }
        Rename-Item -LiteralPath $partial -NewName (Split-Path $dir -Leaf)
    }
} finally { $token = $null; $h = $null; $sas = $null }
$meta = Get-Content -LiteralPath $state -Raw | ConvertFrom-Json
$cached = Join-Path $dir $meta.file
if ((Get-FileHash -LiteralPath $cached -Algorithm SHA256).Hash -ne $meta.sha256) { throw "Cached $cached does not match its recorded SHA256; delete $dir and run again." }

# ---------- 3. Restore as the template database
# The SQL service reads the cached .bak in place: its account gets read access to this cache folder only.
$dataDir = @(Invoke-Sql "select cast(serverproperty('InstanceDefaultDataPath') as nvarchar(400))")[0].TrimEnd('\')
$logDir = @(Invoke-Sql "select cast(serverproperty('InstanceDefaultLogPath') as nvarchar(400))")[0].TrimEnd('\')
$svc = @(Invoke-Sql "select top 1 service_account from sys.dm_server_services where servicename like N'SQL Server (%'")[0]
& icacls.exe $dir /grant "${svc}:(OI)(CI)RX" /Q | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Could not grant $svc read access to $dir." }
$bak = $cached
$sw = [Diagnostics.Stopwatch]::StartNew()
try {
    # FILELISTONLY columns: LogicalName, PhysicalName, Type (D/L), ...; -s with a rare separator keeps it parseable.
    $list = & sqlcmd -S $SqlServer -E -b -h -1 -W -s '|' -Q "SET NOCOUNT ON; RESTORE FILELISTONLY FROM DISK=N'$bak'" 2>&1
    if ($LASTEXITCODE -ne 0) { throw "RESTORE FILELISTONLY failed: $($list -join ' ')" }
    $moves = foreach ($line in @($list | Where-Object { $_ -match '\|' })) {
        $c = $line -split '\|'
        if ($c[2] -eq 'L') { "MOVE N'$($c[0])' TO N'$logDir\${Database}_$($c[0]).ldf'" } else { "MOVE N'$($c[0])' TO N'$dataDir\${Database}_$($c[0]).mdf'" }
    }
    if (@($moves).Count -lt 2) { throw "Unexpected file list in $($meta.file)." }
    Invoke-Sql "RESTORE DATABASE [$Database] FROM DISK=N'$bak' WITH $($moves -join ', '), RECOVERY" | Out-Null
    Invoke-Sql "ALTER DATABASE [$Database] SET AUTO_CLOSE OFF WITH NO_WAIT" | Out-Null
} catch {
    throw
}
$platform = @(Invoke-Sql "if object_id('SchemaVersion') is not null select top 1 BuildVersion from SchemaVersion else select ''" $Database)[0]
[pscustomobject]@{
    Database = $Database; AppVersion = $assetVersion; Asset = $meta.assetName; Platform = $platform; Reused = $false
    DownloadedBytes = $downloaded; Seconds = [int]$sw.Elapsed.TotalSeconds; Sha256 = $meta.sha256
}
