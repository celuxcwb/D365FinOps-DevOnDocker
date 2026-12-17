[CmdletBinding()]
param(
    [ValidateSet('fullall', 'partiallist')][string]$SyncMode = 'fullall',
    [string]$LogDirectory = 'C:\D365Logs\DbSync'
)
# Full database synchronization with the SyncEngine.exe of the mounted PackagesLocalDirectory, the
# same engine the Visual Studio tools use. Restricted to an isolated D365Exp_* database.
# Site, pool and Batch are stopped during the sync and always started again afterwards.
$ErrorActionPreference = 'Stop'
$secret = Get-Content -LiteralPath 'C:\D365Secrets\sql.json' -Raw | ConvertFrom-Json
if ($secret.IsolatedForExperiment -ne $true -or $secret.Database -notmatch '^D365Exp_') {
    throw 'DB Sync is restricted to an isolated D365Exp_* database.'
}
$packages = 'C:\AOSService\PackagesLocalDirectory'
$engine = Join-Path $packages 'bin\SyncEngine.exe'
if (-not (Test-Path -LiteralPath $engine)) { throw "SyncEngine.exe not found at $engine" }

# Same SQL endpoint the initializer resolved for the AOS.
[xml]$webConfig = Get-Content -LiteralPath 'C:\AOSService\WebRoot\web.config'
$dbServer = [string](@($webConfig.configuration.appSettings.add) | Where-Object key -eq 'DataAccess.DbServer' | Select-Object -First 1).value
if (-not $dbServer) { $dbServer = [string]$secret.Server }

New-Item -ItemType Directory -Path $LogDirectory -Force | Out-Null
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$stdout = Join-Path $LogDirectory "syncengine-$stamp.stdout.log"
$stderr = Join-Path $LogDirectory "syncengine-$stamp.stderr.log"

Import-Module WebAdministration
$sw = [Diagnostics.Stopwatch]::StartNew()
try {
    if ((Get-WebSiteState -Name 'AOSService').Value -ne 'Stopped') { Stop-WebSite -Name 'AOSService' }
    if ((Get-WebAppPoolState -Name 'AOSService').Value -ne 'Stopped') { Stop-WebAppPool -Name 'AOSService' }
    $batch = Get-Service -Name 'DynamicsAxBatch' -ErrorAction SilentlyContinue
    if ($batch -and $batch.Status -ne 'Stopped') { Stop-Service -Name 'DynamicsAxBatch' -Force; $batch.WaitForStatus('Stopped', [TimeSpan]::FromMinutes(5)) }

    $connect = "Data Source=$dbServer;Initial Catalog=$($secret.Database);Integrated Security=False;User Id=$($secret.Login);Password=$($secret.Password);TrustServerCertificate=True;Encrypt=True"
    if ($connect -match '"') { throw 'SQL connection values contain unsupported characters.' }
    $arguments = @(
        "-syncmode=$SyncMode",
        "-metadatabinaries=`"$packages`"",
        "-connect=`"$connect`"",
        '-fallbacktonative=False',
        '-verbosity=Diagnostic'
    )
    $process = Start-Process -FilePath $engine -ArgumentList $arguments -WorkingDirectory (Split-Path $engine) -PassThru -Wait -NoNewWindow -RedirectStandardOutput $stdout -RedirectStandardError $stderr
    $connect = $null; $arguments = $null
    if ($process.ExitCode -ne 0) { throw "SyncEngine failed with exit code $($process.ExitCode). Inspect $stdout and $stderr." }
} finally {
    Start-WebAppPool -Name 'AOSService' -ErrorAction SilentlyContinue
    Start-WebSite -Name 'AOSService' -ErrorAction SilentlyContinue
    Start-Service -Name 'DynamicsAxBatch' -ErrorAction SilentlyContinue
}
[pscustomobject]@{
    Database = $secret.Database
    Engine = $engine
    EngineVersion = (Get-Item $engine).VersionInfo.FileVersion
    Minutes = [math]::Round($sw.Elapsed.TotalMinutes, 1)
    StdOut = $stdout
}
