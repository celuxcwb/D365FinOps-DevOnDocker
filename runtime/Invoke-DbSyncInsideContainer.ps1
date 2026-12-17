[CmdletBinding()]
param(
    # SHA-256 of WebRoot\bin\Microsoft.Dynamics.AX.Deployment.Setup.exe, computed on the host from the release cache.
    [Parameter(Mandatory)][ValidatePattern('^[0-9A-Fa-f]{64}$')][string]$ExpectedSetupSha256,
    [string]$LogDirectory='C:\D365Logs\DbSync'
)
$ErrorActionPreference='Stop'
$secret=Get-Content -LiteralPath 'C:\D365Secrets\sql.json' -Raw|ConvertFrom-Json
if($secret.IsolatedForExperiment -ne $true -or $secret.Database -notmatch '^D365Exp_'){
    throw 'DB Sync is restricted to an isolated D365Exp_* database.'
}
$setup='C:\AOSService\WebRoot\bin\Microsoft.Dynamics.AX.Deployment.Setup.exe'
if(-not(Test-Path -LiteralPath $setup)){throw 'Deployment Setup not found in WebRoot.'}
if((Get-FileHash -LiteralPath $setup -Algorithm SHA256).Hash -ne $ExpectedSetupSha256.ToUpperInvariant()){throw 'Deployment Setup hash differs from the release cache.'}
$runtimePlatform=[Diagnostics.FileVersionInfo]::GetVersionInfo('C:\AOSService\WebRoot\bin\AOSKernel.dll').FileVersion

Import-Module WebAdministration
if((Get-WebSiteState -Name 'AOSService').Value -ne 'Stopped'){Stop-WebSite -Name 'AOSService'}
if((Get-WebAppPoolState -Name 'AOSService').Value -ne 'Stopped'){Stop-WebAppPool -Name 'AOSService'}
$batch=Get-Service -Name 'DynamicsAxBatch' -ErrorAction SilentlyContinue
if($batch -and $batch.Status -ne 'Stopped'){Stop-Service -Name 'DynamicsAxBatch' -Force; $batch.WaitForStatus('Stopped',[TimeSpan]::FromMinutes(5))}

New-Item -ItemType Directory -Path $LogDirectory -Force|Out-Null
$stamp=Get-Date -Format 'yyyyMMdd-HHmmss'
$log=Join-Path $LogDirectory "dbsync-$stamp.log"
$stdout="$log.stdout.log"
$stderr="$log.stderr.log"
$values=@($secret.Server,$secret.Database,$secret.Login,$secret.Password)
if(@($values|Where-Object{$_ -match '["\r\n]'}).Count){throw 'SQL connection values contain unsupported command-line characters.'}
# Use the endpoint the initializer resolved for the AOS (it probes every host.docker.internal
# address and keeps the reachable one), so a host network change cannot point the sync elsewhere.
[xml]$webConfig=Get-Content -LiteralPath 'C:\AOSService\WebRoot\web.config'
$dbServer=[string](@($webConfig.configuration.appSettings.add)|Where-Object key -eq 'DataAccess.DbServer'|Select-Object -First 1).value
if(-not $dbServer){$dbServer=[string]$secret.Server}
$serverParts=$dbServer -split ',',2
$targetAddress=$serverParts[0]
$targetPort=if($serverParts.Count -eq 2){[int]$serverParts[1]}else{1433}
# Connect straight to the resolved SQL endpoint, the same way the AOS does. The previous
# 127.0.0.1 portproxy hop timed out in the pre-login handshake under process isolation.
if(-not(Test-NetConnection $targetAddress -Port $targetPort -InformationLevel Quiet -WarningAction SilentlyContinue)){throw "SQL endpoint $targetAddress,$targetPort is not reachable."}
# Deployment Setup encrypts and validates the SQL certificate unless the server is 'localhost'.
# A client alias maps 'localhost' straight to the resolved endpoint (no portproxy hop).
$aliasKey='HKLM:\SOFTWARE\Microsoft\MSSQLServer\Client\ConnectTo'
New-Item -Path $aliasKey -Force | Out-Null
New-ItemProperty -Path $aliasKey -Name 'localhost' -PropertyType String -Value "DBMSSOCN,$targetAddress,$targetPort" -Force | Out-Null
$setupSqlServer='localhost'
$packages='C:\AOSService\PackagesLocalDirectory'
$arguments=@(
    '-bindir',"`"$packages`"",
    '-metadatadir',"`"$packages`"",
    '-sqluser',"`"$($secret.Login)`"",
    '-sqlserver',"`"$setupSqlServer`"",
    '-sqldatabase',"`"$($secret.Database)`"",
    '-setupmode','servicesync',
    '-syncmode','fullall',
    '-isazuresql','false',
    '-logfilename',"`"$log`"",
    '-sqlpwd',"`"$($secret.Password)`""
)
$process=Start-Process -FilePath $setup -ArgumentList $arguments -PassThru -Wait -RedirectStandardOutput $stdout -RedirectStandardError $stderr -WindowStyle Hidden
if($process.ExitCode -ne 0){throw "DB Sync failed with exit code $($process.ExitCode). Inspect $stderr and $log."}
[pscustomobject]@{Database=$secret.Database;ExitCode=$process.ExitCode;Log=$log;StdOut=$stdout;StdErr=$stderr;RuntimePlatform=$runtimePlatform}
