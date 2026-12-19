[CmdletBinding()]
param(
    # Instance name (letters, digits, '-'). Default: derived from the application build.
    [ValidatePattern('^[a-z0-9][a-z0-9-]{1,40}$')][string]$Name,
    # Application build 10.0.NNNN.NN. Default: the active UDE.
    [string]$Version,
    # Database to copy for this instance (only read). Ignored when -Database already exists. Default: Microsoft's
    # official empty database from LCS (tools\Import-D365FoDatabase.ps1).
    [string]$SourceDatabase,
    # Isolated database of the instance. Default: D365Exp_<name>.
    [string]$Database,
    [string]$Hostname,
    [int]$HttpsPort,
    # Custom modules to compile with the build's compiler and mount (in dependency order).
    [string[]]$CustomModels = @(),
    # Folder that holds the custom modules' source. Default: the UDE model store folder of this build.
    [string]$ModelSourceRoot,
    [ValidateSet('Auto', 'Always', 'Never')][string]$Sync = 'Auto',
    [string]$Image,
    # Existing secrets folder to adopt host-level secrets from (one-time migration).
    [string]$SeedSecretsFrom,
    # Host-level secrets folder. Default: <root>\Secrets. Another folder gives separate certificates and SQL login.
    [string]$SecretsRoot,
    # SQL login used by the container. Default: sqlLogin in config.json. Created on first use.
    [ValidatePattern('^[A-Za-z0-9_-]+$')][string]$SqlLogin,
    # Remove an existing container of this instance first (e.g. to change hostname or port). The container
    # holds no data: database, WebRoot, models and logs live outside it.
    [switch]$ReplaceContainer,
    # Dashboard banner (PNG/JPEG) set on new databases. Default: banner in config.json, else <root>\branding\banner.png,
    # else assets\banner.png of this repository. -NoBanner keeps the standard Microsoft banner.
    [string]$Banner,
    [switch]$NoBanner,
    # Batch service. Disabled: about 1.5 GB less memory and faster AOS restarts; batch jobs do not run.
    # Can be changed later without recreating: tools\Set-D365FoBatch.ps1. Default: batch in config.json, else Enabled.
    [ValidateSet('Enabled', 'Disabled')][string]$Batch
)
# One command from nothing to a running D365FO container for any application build:
#   resolve versions -> per-version cache (partial official download, delta between builds) -> database copy
#   -> secrets -> custom models -> instance -> container -> database sync -> health.
# Every step is printed with its number and duration, written to <instance>\instance\status.json and
# appended to the action history (<root>\history.jsonl and <instance>\instance\history.jsonl).
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$tools = Join-Path $PSScriptRoot 'tools'
$runtime = Join-Path $PSScriptRoot 'runtime'
. (Join-Path $tools 'D365Fo.Common.ps1')
$root = Get-D365Root
$config = Get-D365Config
if (-not $Hostname) { $Hostname = $config.hostname }
if (-not $HttpsPort) { $HttpsPort = [int]$config.httpsPort }
if (-not $Batch) { $Batch = if ($config.batch -in 'Enabled', 'Disabled') { $config.batch } else { 'Enabled' } }
if (-not $Image) { $Image = $config.image }
if (-not $SecretsRoot) { $SecretsRoot = Join-Path $root 'Secrets' }
if (-not $SqlLogin) { $SqlLogin = $config.sqlLogin }

Start-D365Run -Operation 'New-D365FoInstance' -Total 10 -HistoryPath (Join-Path $root 'history.jsonl') -Context @{
    name = $Name; version = $Version; sourceDatabase = $SourceDatabase; database = $Database
    hostname = $Hostname; httpsPort = $HttpsPort; customModels = $CustomModels; sync = $Sync; image = $Image
}
try {
    # ---------------------------------------------------------------- 1
    Write-D365Step 'Preflight: Docker, Azure CLI, SQL Server, base image'
    # Same checks as Test-D365FoPrerequisites.ps1 (the port is checked after step 2, where -ReplaceContainer is known).
    $pre = & (Join-Path $PSScriptRoot 'Test-D365FoPrerequisites.ps1') -Hostname $Hostname -HttpsPort $HttpsPort -SourceDatabase $SourceDatabase -PassThru |
        Where-Object { $_.Area -ne 'Network' }
    $failed = @($pre | Where-Object Status -eq 'Fail')
    if ($failed) { throw ('Prerequisites missing: ' + (($failed | ForEach-Object { "$($_.Item) ($($_.Detail)): $($_.Fix)" }) -join ' | ') + ' Run .\Test-D365FoPrerequisites.ps1 for the full report.') }
    $pre | Where-Object Status -eq 'Warn' | ForEach-Object { Write-D365Info "warning: $($_.Item): $($_.Detail)" }
    # Every docker call of this run (and its background jobs) goes to the Windows-containers engine.
    $previousDockerHost = $env:DOCKER_HOST
    $env:DOCKER_HOST = Get-D365DockerHost
    $engine = (Invoke-D365Native docker @('version', '--format', '{{.Server.Os}} {{.Server.Version}}')).Output -join ''
    $imageId = (& docker image inspect $Image --format '{{.Id}}' 2>$null)
    if ($LASTEXITCODE -ne 0 -or -not $imageId) {
        Write-D365Info "Base image $Image not found: building it from the recipe"
        & (Join-Path $PSScriptRoot 'images\base\Build-BaseImage.ps1') -Tag $Image | ForEach-Object { Write-D365Info $_ }
        $imageId = (& docker image inspect $Image --format '{{.Id}}')
    }
    Complete-D365Step "$engine; image $Image ($($imageId.Substring(7, 12)))"

    # ---------------------------------------------------------------- 2
    Write-D365Step 'Resolve versions'
    $v = & (Join-Path $tools 'Resolve-D365FoVersion.ps1') -Version $Version -DataverseUrl $config.dataverseUrl
    if (-not $Name) { $Name = 'v' + $v.Application.Replace('.', '-') }
    if (-not $Database) { $Database = 'D365Exp_' + $Name.Replace('-', '_') }
    $inst = Join-Path $root "Instances\$Name"
    $container = "d365fo-$Name"
    New-Item -ItemType Directory -Force -Path (Join-Path $inst 'instance') | Out-Null
    Add-D365HistoryPath (Join-Path $inst 'instance\history.jsonl')
    $global:D365Run.status = Join-Path $inst 'instance\status.json'
    Complete-D365Step ("application {0} ({1}, {2}), platform {3}{4}" -f $v.Application, $v.AppVersion, $v.PlatformUpdate, $v.Platform,
        $(if ($v.XppConfig) { "; active UDE $($v.XppConfig)" })) $v

    $existing = (& docker ps -a --filter "name=^/$container$" --format '{{.ID}}')
    # Fail fast, before the long steps; step 8 does the actual replacement.
    if ($existing -and -not $ReplaceContainer) { throw "Container $container already exists. Pass -ReplaceContainer to recreate it (no data is lost), or choose another -Name." }
    # The container being replaced already publishes this port: Docker's NAT then holds a one-port exclusion
    # (start = end = port) and a listener on it. Both are ours and go away when step 8 removes the container.
    $ownPort = $existing -and $ReplaceContainer -and ((& docker port $container 2>$null) -match ":$HttpsPort$")
    foreach ($line in (& netsh.exe int ipv4 show excludedportrange protocol=tcp)) {
        if ($line -match '^\s*(\d+)\s+(\d+)' -and $HttpsPort -ge [int]$Matches[1] -and $HttpsPort -le [int]$Matches[2]) {
            if ($ownPort -and [int]$Matches[1] -eq $HttpsPort -and [int]$Matches[2] -eq $HttpsPort) { continue }
            throw "Port $HttpsPort is reserved by Windows ($($Matches[1])-$($Matches[2])). Choose another -HttpsPort."
        }
    }
    $listener = Get-NetTCPConnection -LocalPort $HttpsPort -State Listen -ErrorAction SilentlyContinue
    if ($listener -and -not $ownPort) { throw "Port $HttpsPort is already in use on this machine. Choose another -HttpsPort." }

    # ---------------------------------------------------------------- 3
    Write-D365Step "Version cache $($v.Application)"
    $cache = & (Join-Path $tools 'Update-D365FoCache.ps1') -Application $v.Application -Platform $v.Platform -UdePackages $v.UdePackages `
        -LcsProjectId $config.lcsProjectId -ModuleExclusion $config.moduleExclusion
    Complete-D365Step ("downloaded {0:N0} MB of a {1:N2} GB package; {2} of {3} entries reused; {4} modules" -f ($cache.DownloadedBytes / 1MB),
        ($cache.PackageBytes / 1GB), $cache.ReusedEntries, $cache.Entries, $cache.Modules) $cache

    # ---------------------------------------------------------------- 4
    Write-D365Step "Database $Database"
    $exists = & sqlcmd -S localhost -E -b -h -1 -W -Q "SET NOCOUNT ON; select count(*) from sys.databases where name = N'$Database'"
    if ([int]($exists | Select-Object -First 1) -eq 0) {
        $origin = ''
        if (-not $SourceDatabase) {
            # Default: Microsoft's official empty database from the LCS Shared Asset Library (newest at or below this
            # application version), restored once as a template; the instance gets a copy of it.
            $ms = & (Join-Path $tools 'Import-D365FoDatabase.ps1') -AppVersion $v.AppVersion -LcsProjectId $config.lcsProjectId
            $SourceDatabase = $ms.Database
            $origin = $(if ($ms.Reused) { " (official $($ms.AppVersion) Empty Data, cached)" } else { " (official $($ms.AppVersion) Empty Data, downloaded {0:N0} MB)" -f ($ms.DownloadedBytes / 1MB) })
        }
        # The SQL login is mapped in step 5, once the secrets exist (with fresh secrets it does not exist yet).
        $db = & (Join-Path $tools 'Copy-D365FoDatabase.ps1') -Source $SourceDatabase -Target $Database
        $dbResult = "copied from $SourceDatabase$origin in $($db.Seconds)s"
        # Only databases created by this run get the banner (an existing database keeps whatever it has).
        if (-not $NoBanner) {
            $bannerPath = @($Banner, $config.banner, (Join-Path $root 'branding\banner.png'), (Join-Path $PSScriptRoot 'assets\banner.png')) |
                Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
            if ($Banner -and $bannerPath -ne $Banner) { throw "Banner image not found: $Banner" }
            if ($bannerPath) {
                $b = & (Join-Path $tools 'Set-D365FoBanner.ps1') -Database $Database -ImagePath $bannerPath
                $dbResult += "; dashboard banner set ($([math]::Round($b.Bytes / 1KB)) KB $($b.Format))"
            }
        }
    } else { $dbResult = 'already exists (reused)' }
    $dbPlatform = (& sqlcmd -S localhost -E -b -h -1 -W -d $Database -Q "SET NOCOUNT ON; if object_id('SchemaVersion') is not null select top 1 BuildVersion from SchemaVersion" | Select-Object -First 1)
    Complete-D365Step "$dbResult; database platform $dbPlatform" @{ database = $Database; platform = $dbPlatform }

    # ---------------------------------------------------------------- 5
    Write-D365Step 'Secrets (SQL login, certificates, TLS)'
    $sec = & (Join-Path $tools 'New-D365FoSecrets.ps1') -Destination (Join-Path $inst 'secrets') -Database $Database -Hostname $Hostname `
        -SqlLogin $SqlLogin -SecretsRoot $SecretsRoot -SeedFrom $SeedSecretsFrom
    & sqlcmd -S localhost -E -b -d $Database -Q "IF USER_ID(N'$($sec.SqlLogin)') IS NULL CREATE USER [$($sec.SqlLogin)] FOR LOGIN [$($sec.SqlLogin)]; IF IS_ROLEMEMBER(N'db_owner', N'$($sec.SqlLogin)') <> 1 ALTER ROLE [db_owner] ADD MEMBER [$($sec.SqlLogin)];" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Could not map $($sec.SqlLogin) in $Database." }
    Complete-D365Step ("login $($sec.SqlLogin), TLS $Hostname ($($sec.TlsThumbprint.Substring(0, 8)), " + $(if ($sec.TlsTrusted) { 'trusted' } else { 'not trusted yet' }) + ')')

    # ---------------------------------------------------------------- 6
    Write-D365Step 'Custom models'
    $models = Join-Path $inst 'models\active'
    if (Test-Path -LiteralPath $models) { cmd /c rmdir /s /q "$models" }
    New-Item -ItemType Directory -Force -Path $models | Out-Null
    $built = @()
    if ($CustomModels.Count -gt 0) {
        $sourceRoot = if ($ModelSourceRoot) { (Resolve-Path -LiteralPath $ModelSourceRoot).Path } else {
            (Get-Content (Get-ChildItem "$env:LOCALAPPDATA\Microsoft\Dynamics365\XPPConfig" -Filter "*___$($v.Application).json" | Sort-Object LastWriteTime -Descending | Select-Object -First 1).FullName -Raw | ConvertFrom-Json).ModelStoreFolder
        }
        if (-not $sourceRoot) { throw "No UDE ModelStoreFolder for $($v.Application); pass -ModelSourceRoot." }
        foreach ($m in $CustomModels) {
            Write-D365Info "Compiling $m from $sourceRoot"
            $b = & (Join-Path $tools 'Invoke-D365FoModelBuild.ps1') -Module $m -SourceRoot $sourceRoot -UdePackages $v.UdePackages -Platform $v.Platform -BuildRoot (Join-Path $root "Build\$($v.Application)")
            robocopy $b.Package (Join-Path $models $m) /E /MT:16 /NFL /NDL /NJH /NJS /NP /R:1 /W:1 | Out-Null
            if ($LASTEXITCODE -ge 8) { throw "Copy of $m failed." }
            $global:LASTEXITCODE = 0
            $built += [ordered]@{ module = $m; compileSeconds = $b.compileSeconds; errors = $b.errors; dllSha256 = $b.dllSha256 }
        }
        Complete-D365Step (($built | ForEach-Object { "$($_.module) ($($_.compileSeconds)s, $($_.errors) errors)" }) -join ', ') $built
    } else { Complete-D365Step 'none requested' -Skipped }

    # ---------------------------------------------------------------- 7
    Write-D365Step 'Instance WebRoot and manifest'
    $webRoot = Join-Path $inst 'WebRoot'
    if (Test-Path -LiteralPath $webRoot) { cmd /c rmdir /s /q "$webRoot" }
    $w = & (Join-Path $runtime 'New-InstanceWebRoot.ps1') -Source $cache.WebRoot -Destination $webRoot
    [ordered]@{
        schema = 1; application = $v.Application; platform = $v.Platform; appVersion = $v.AppVersion; platformUpdate = $v.PlatformUpdate
        cache = $cache.Root; lcsAsset = $cache.LcsAsset; packages = $cache.Packages; customModels = $built
        deploymentSetupSha256 = (Get-FileHash (Join-Path $webRoot 'bin\Microsoft.Dynamics.AX.Deployment.Setup.exe')).Hash
        createdUtc = [DateTime]::UtcNow.ToString('o')
    } | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $inst 'bootstrap-manifest.json') -Encoding UTF8
    Complete-D365Step "$($w.HardLinks) hard links + $($w.PrivateCopies) private config copies"

    # ---------------------------------------------------------------- 8
    Write-D365Step "Container $container"
    $existing = (& docker ps -a --filter "name=^/$container$" --format '{{.ID}}') -join ''
    if ($existing) {
        if (-not $ReplaceContainer) { throw "Container $container already exists. Pass -ReplaceContainer to recreate it (no data is lost), or start it with 'docker start $container'." }
        Write-D365Info "Removing the existing container $container (-ReplaceContainer)"
        & docker rm -f $container | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Could not remove $container." }
    }
    $start = & (Join-Path $runtime 'Start-DeployablePackageAos.ps1') -BootstrapDirectory $inst -SecretsDirectory (Join-Path $inst 'secrets') `
        -Image $Image -Name $container -Hostname $Hostname -HttpsPort $HttpsPort -InstanceDirectory (Join-Path $inst 'instance') `
        -AadTenantId $config.aadTenantId -AadTenantGuid $config.aadTenantGuid -AadApplicationId $config.aadApplicationId `
        -AdminPrincipal $config.adminPrincipal -PackagesDirectory $cache.Packages -LinkFarm -ModelsDirectory $models -HealthTimeoutSeconds 1800 -DockerHost $env:DOCKER_HOST -Batch $Batch 6>&1 |
        ForEach-Object { if ($_ -is [Management.Automation.InformationRecord]) { Write-D365Info ($_.ToString() -replace '^\S+\s+', '') } else { $_ } }
    Complete-D365Step "healthy at $($start.Url)"

    # ---------------------------------------------------------------- 9
    Write-D365Step 'Database synchronization'
    $syncLogDir = Join-Path $inst 'instance\logs\DbSync'
    # SchemaVersion is updated early in a sync, so the platform alone does not prove a finished sync: a sync that
    # stopped midway (lost connection, reboot) leaves the new platform behind. Its last log tells.
    $lastSyncLog = Get-ChildItem $syncLogDir -Filter 'syncengine-*.stdout.log' -ErrorAction SilentlyContinue | Sort-Object LastWriteTime | Select-Object -Last 1
    $lastSyncFailed = $lastSyncLog -and -not (Select-String -LiteralPath $lastSyncLog.FullName -Pattern 'Success: yes' -Quiet)
    $needSync = switch ($Sync) { 'Always' { $true } 'Never' { $false } default { $dbPlatform -ne $v.Platform -or $built.Count -gt 0 -or $lastSyncFailed } }
    if ($needSync -and $lastSyncFailed -and $Sync -ne 'Always') { Write-D365Info "The last sync did not finish ($($lastSyncLog.Name)): running it again." }
    if ($needSync) {
        # A full sync needs SQL Server to keep several GB of buffer pool. With little free RAM Windows trims it and the
        # sync fails after an hour with SQL error 802 (seen 2026-12-18 with three AOS containers and VS running).
        $freeGb = [math]::Round((Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory / 1MB, 1)
        if ($freeGb -lt 6) {
            Write-D365Info "warning: only $freeGb GB of RAM free. A full sync may fail with SQL error 802; stop other instances (docker stop d365fo-<name>) or close programs. See docs\troubleshooting.md."
        }
        if ($dbPlatform -and [version]$dbPlatform -lt [version]$v.Platform -and ([version]$dbPlatform).Build -ne ([version]$v.Platform).Build) {
            Write-D365Info "Database platform $dbPlatform is older than $($v.Platform): schema sync only; release-update data scripts are not run yet."
        }
        # The sync engine marks transient failures (lost SQL connection, SQL Server paged out or short of memory) with
        # "Should retry?: yes". Run it once more in that case: the second pass only finishes what is left, much faster.
        for ($syncAttempt = 1; $syncAttempt -le 2; $syncAttempt++) {
            $job = Start-Job -ScriptBlock { param($c) & docker exec $c powershell -NoProfile -ExecutionPolicy Bypass -File C:\D365BootstrapScripts\Invoke-SyncEngineInsideContainer.ps1 2>&1 } -ArgumentList $container
            $lastStep = ''
            while ($job.State -eq 'Running') {
                Start-Sleep -Seconds 30
                $log = Get-ChildItem $syncLogDir -Filter 'syncengine-*.stdout.log' -ErrorAction SilentlyContinue | Sort-Object LastWriteTime | Select-Object -Last 1
                if ($log) {
                    $line = (Select-String -LiteralPath $log.FullName -Pattern 'Beginning sync step: (.+?)\.?$' | Select-Object -Last 1)
                    if ($line -and $line.Matches[0].Groups[1].Value -ne $lastStep) {
                        $lastStep = $line.Matches[0].Groups[1].Value
                        Write-D365Info ("sync: {0}" -f ($lastStep -replace '^(.{0,90}).*$', '$1'))
                    }
                }
            }
            $out = Receive-Job $job; Remove-Job $job
            $log = Get-ChildItem $syncLogDir -Filter 'syncengine-*.stdout.log' | Sort-Object LastWriteTime | Select-Object -Last 1
            if (Select-String -LiteralPath $log.FullName -Pattern 'Success: yes' -Quiet) { break }
            $retryable = Select-String -LiteralPath $log.FullName -Pattern 'Should retry\?: yes' -Quiet
            if ($syncAttempt -ge 2 -or -not $retryable) { throw "Database sync failed; see $($log.FullName)" }
            $reason = (Select-String -LiteralPath $log.FullName -Pattern 'Log level - Error \| (.{0,120})' | Select-Object -Last 1)
            Write-D365Info ("The sync failed with a transient error ({0}); running it once more." -f $(if ($reason) { $reason.Matches[0].Groups[1].Value } else { $log.Name }))
        }
        $dbPlatform = (& sqlcmd -S localhost -E -b -h -1 -W -d $Database -Q "SET NOCOUNT ON; select top 1 BuildVersion from SchemaVersion" | Select-Object -First 1)
        Complete-D365Step "Success: yes; database platform $dbPlatform" @{ log = $log.Name }
    } else { Complete-D365Step "not needed (database already at $dbPlatform)" -Skipped }

    # ---------------------------------------------------------------- 10
    Write-D365Step 'Health'
    # The sync restarts the AOS, so Docker's own health probe may have marked the container unhealthy meanwhile.
    # Done only when both the direct check passes and Docker reports healthy again (what docker ps and tools show).
    $deadline = (Get-Date).AddMinutes(10)
    $ok = $false
    do {
        $h = Invoke-D365Native docker @('exec', $container, 'powershell', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', 'C:\D365BootstrapScripts\Test-AosHealth.ps1')
        $dockerHealth = ((Invoke-D365Native docker @('inspect', $container, '--format', '{{.State.Health.Status}}')).Output -join '').Trim()
        if ($h.ExitCode -eq 0 -and $dockerHealth -eq 'healthy') { $ok = $true; break }
        Start-Sleep -Seconds 15
    } while ((Get-Date) -lt $deadline)
    if (-not $ok) { throw "AOS did not become healthy after the sync (direct check exit $($h.ExitCode), Docker: $dockerHealth)." }
    Complete-D365Step "https://${Hostname}:$HttpsPort/"

    Stop-D365Run 'ok' "https://${Hostname}:$HttpsPort/ ($($v.Application), $Database)" ([ordered]@{
        container = $container; url = "https://${Hostname}:$HttpsPort/"; application = $v.Application; platform = $v.Platform; database = $Database
    })
    [pscustomobject]@{ Name = $Name; Container = $container; Url = "https://${Hostname}:$HttpsPort/"; Application = $v.Application; Platform = $v.Platform; Database = $Database }
} catch {
    Stop-D365Run 'failed' $_.Exception.Message
    throw
} finally {
    if (Test-Path variable:previousDockerHost) { $env:DOCKER_HOST = $previousDockerHost }
}
