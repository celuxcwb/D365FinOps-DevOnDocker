[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BootstrapDirectory,
    [Parameter(Mandatory)][string]$SecretsDirectory,
    # Base image built by images\base\Build-BaseImage.ps1 (New-D365FoInstance passes the one in config.json).
    [string]$Image = 'd365fo-base:ltsc2025-26100.33828-r2',
    [Parameter(Mandatory)][string]$Name,
    [string]$Hostname = 'd365finance.ondocker.local',
    [ValidateRange(1024,65535)][int]$HttpsPort = 23443,
    [string[]]$DnsServers = @('1.1.1.1','8.8.8.8'),
    [string]$AadTenantId,
    [string]$AadApplicationId,
    [string]$AadRealm,
    [string]$AadTenantGuid,
    [string]$AdminPrincipal,
    [string]$DockerHostAddress,
    # Default: <BootstrapDirectory>\instance
    [string]$InstanceDirectory,
    # Windows-containers engine. Default: DOCKER_HOST, else Docker Desktop's Windows engine pipe.
    [string]$DockerHost = $(if ($env:DOCKER_HOST) { $env:DOCKER_HOST } else { 'npipe:////./pipe/docker_engine_windows' }),
    [ValidateRange(60,1800)][int]$HealthTimeoutSeconds = 900,
    # PackagesLocalDirectory to mount (default: <bootstrap>\PackagesLocalDirectory).
    [string]$PackagesDirectory,
    # Mount the packages read-only at C:\D365Source\PackagesLocalDirectory and let the initializer
    # build a link farm in the container layer (shared version cache + custom packages).
    [switch]$LinkFarm,
    # Folder with compiled custom packages, mounted read-write at C:\AOSService\LocalModelPackages.
    [string]$ModelsDirectory,
    # Batch service at creation. Disabled: lighter and faster developer instance; batch jobs do not run.
    [ValidateSet('Enabled', 'Disabled')][string]$Batch = 'Enabled'
)

$ErrorActionPreference = 'Stop'

function Resolve-Directory([string]$Path, [string]$Name) {
    if (-not (Test-Path -LiteralPath $Path -PathType Container)) { throw "$Name was not found: $Path" }
    return (Resolve-Path -LiteralPath $Path).Path
}

$bootstrap = Resolve-Directory $BootstrapDirectory 'Bootstrap directory'
$secrets = Resolve-Directory $SecretsDirectory 'Secrets directory'

if (-not $AadTenantId -or -not $AadTenantGuid -or -not $AdminPrincipal) {
    throw 'AadTenantId, AadTenantGuid and AdminPrincipal are required.'
}
if ($AadApplicationId) {
    $parsedApplicationId = [Guid]::Empty
    if (-not [Guid]::TryParse($AadApplicationId, [ref]$parsedApplicationId) -or $parsedApplicationId -eq [Guid]::Empty) {
        throw "Invalid AadApplicationId: $AadApplicationId"
    }
    $derivedRealm = "spn:$($parsedApplicationId.ToString())"
    if ($AadRealm -and $AadRealm -ine $derivedRealm) {
        throw "AadRealm does not match AadApplicationId: $AadRealm"
    }
    $AadRealm = $derivedRealm
} elseif ($AadRealm -match '^spn:([0-9a-fA-F-]{36})$') {
    $AadApplicationId = $Matches[1]
    if ([Guid]$AadApplicationId -eq [Guid]::Empty) { throw 'The zero AAD Application ID is forbidden.' }
} else {
    throw 'AadApplicationId is required (or provide a valid non-zero spn: GUID in AadRealm).'
}

$aadIdentityPath = Join-Path $secrets 'aad.json'
[ordered]@{
    schema = 1
    tenantId = $AadTenantId
    tenantGuid = $AadTenantGuid
    applicationId = $AadApplicationId
    realm = $AadRealm
    adminPrincipal = $AdminPrincipal
} | ConvertTo-Json | Set-Content -LiteralPath $aadIdentityPath -Encoding UTF8
$webRoot = Resolve-Directory (Join-Path $bootstrap 'WebRoot') 'Bootstrap WebRoot'
if (-not $PackagesDirectory) { $PackagesDirectory = Join-Path $bootstrap 'PackagesLocalDirectory' }
$packages = Resolve-Directory $PackagesDirectory 'PackagesLocalDirectory'
if ($ModelsDirectory) { $models = Resolve-Directory $ModelsDirectory 'Models directory' }
$manifestPath = Join-Path $bootstrap 'bootstrap-manifest.json'
if (-not (Test-Path -LiteralPath $manifestPath)) { throw 'bootstrap-manifest.json is missing.' }
$manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
if ($manifest.schema -ne 1 -or $manifest.platform -notmatch '^7\.0\.\d+\.\d+$' -or $manifest.application -notmatch '^10\.0\.\d+\.\d+$') {
    throw "Unexpected bootstrap identity: application=$($manifest.application), platform=$($manifest.platform)"
}

foreach ($path in @(
    (Join-Path $webRoot 'AxHost.exe'),
    (Join-Path $webRoot 'bin\Batch.exe'),
    (Join-Path $webRoot 'bin\AOSKernel.dll'),
    (Join-Path $packages 'bin\AOSKernel.dll'),
    (Join-Path $packages 'bin\xppc.exe'),
    (Join-Path $secrets 'sql.json'),
    (Join-Path $secrets 'certificate.json'),
    (Join-Path $secrets 'aos-config.pfx'),
    (Join-Path $secrets 'service-certificate.json'),
    (Join-Path $secrets 'aos-service.pfx'),
    (Join-Path $secrets 'tls-certificate.json'),
    (Join-Path $secrets 'tls.pfx')
)) {
    if (-not (Test-Path -LiteralPath $path)) { throw "Required runtime input is missing: $path" }
}

$sql = Get-Content -LiteralPath (Join-Path $secrets 'sql.json') -Raw | ConvertFrom-Json
if (-not $sql.IsolatedForExperiment -or $sql.Database -notmatch '^D365Exp_') {
    throw 'The clean AOS container requires an isolated D365Exp_* database.'
}

$sqlServerName = (($sql.Server -split ',')[0]).Trim()
if ($sqlServerName -ieq 'host.docker.internal') {
    if (-not $DockerHostAddress) {
        $defaultRoute = Get-NetRoute -AddressFamily IPv4 -DestinationPrefix '0.0.0.0/0' -ErrorAction Stop |
            Sort-Object @{ Expression = { $_.RouteMetric + (Get-NetIPInterface -InterfaceIndex $_.InterfaceIndex -AddressFamily IPv4).InterfaceMetric } } |
            Select-Object -First 1
        $DockerHostAddress = Get-NetIPAddress -InterfaceIndex $defaultRoute.InterfaceIndex -AddressFamily IPv4 -AddressState Preferred -ErrorAction Stop |
            Where-Object { $_.IPAddress -notlike '169.254.*' } |
            Select-Object -ExpandProperty IPAddress -First 1
    }
    $parsedHostAddress = $null
    if (-not [Net.IPAddress]::TryParse($DockerHostAddress, [ref]$parsedHostAddress) -or
        $parsedHostAddress.AddressFamily -ne [Net.Sockets.AddressFamily]::InterNetwork) {
        throw "Unable to resolve an IPv4 host address for SQL: $DockerHostAddress"
    }
}

# The instance WebRoot is mounted read-write (no copy into the container). Refuse it if any file the
# container rewrites is still hard-linked to the shared cache.
& (Join-Path $PSScriptRoot 'Test-InstanceWebRoot.ps1') -WebRoot $webRoot
$webPlatform = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $webRoot 'bin\AOSKernel.dll')).FileVersion.Trim()
$packagePlatform = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $packages 'bin\AOSKernel.dll')).FileVersion.Trim()
if ($webPlatform -ne $manifest.platform -or $packagePlatform -ne $manifest.platform) {
    throw "Platform mismatch: manifest=$($manifest.platform), webroot=$webPlatform, packages=$packagePlatform"
}

$existing = ((@(& docker --host $DockerHost ps -a --filter "name=^/$Name$" --format '{{.ID}}')) -join '').Trim()
if ($LASTEXITCODE -ne 0) { throw 'Docker container lookup failed.' }
if ($existing) { throw "Container already exists: $Name" }

# The host port must be free and outside the ranges Windows reserves (Hyper-V/WinNAT); checked here
# instead of a fixed minimum port.
$excluded = foreach ($line in (& netsh.exe int ipv4 show excludedportrange protocol=tcp)) {
    if ($line -match '^\s*(\d+)\s+(\d+)') { , @([int]$Matches[1], [int]$Matches[2]) }
}
foreach ($r in $excluded) {
    if ($HttpsPort -ge $r[0] -and $HttpsPort -le $r[1]) { throw "Port $HttpsPort is reserved by Windows ($($r[0])-$($r[1])). Choose another -HttpsPort." }
}
if (Get-NetTCPConnection -LocalPort $HttpsPort -State Listen -ErrorAction SilentlyContinue) {
    throw "Port $HttpsPort is already in use on this machine. Choose another -HttpsPort."
}

$imageId = ((@(& docker --host $DockerHost image inspect $Image --format '{{.Id}}')) -join '').Trim()
if ($LASTEXITCODE -ne 0 -or $imageId -notmatch '^sha256:[a-f0-9]{64}$') { throw "Image is unavailable: $Image" }

if (-not $InstanceDirectory) { $InstanceDirectory = Join-Path $BootstrapDirectory 'instance' }
$instance = [IO.Path]::GetFullPath($InstanceDirectory)
if (-not (Test-Path -LiteralPath $instance)) { New-Item -ItemType Directory -Path $instance -Force | Out-Null }
$logs = Join-Path $instance 'logs'
New-Item -ItemType Directory -Path $logs -Force | Out-Null
# Azurite data stays in the container layer (C:\D365Storage, created by the initializer). On any mounted folder, named
# volume or bind mount, its first metadata save on a new container fails with ENOENT (rename of <db>.json~), so the
# instance never starts; in the layer it never failed. The data survives stop/start/restart, not a container replacement.
$scriptRoot = (Resolve-Path -LiteralPath $PSScriptRoot).Path
$initializer = Join-Path $scriptRoot 'Initialize-AosRuntime.ps1'
if (-not (Test-Path -LiteralPath $initializer)) { throw "Initializer is missing: $initializer" }

$dnsArguments = @()
foreach ($dnsServer in $DnsServers) {
    if ($dnsServer) { $dnsArguments += @('--dns',$dnsServer) }
}

$arguments = @(
    '--host',$DockerHost,'run','-d','--name',$Name,'--isolation=process','--restart=no',
    '--label','com.d365fo.experimental=clean-deployable-aos',
    '--health-cmd','powershell.exe -NoProfile -File C:/D365Container/Test-AosHealth.ps1','--health-interval','30s','--health-timeout','20s','--health-start-period','300s','--health-retries','5',
    '--publish',"${HttpsPort}:443"
)
$arguments += $dnsArguments
if ($sqlServerName -ieq 'host.docker.internal') {
    $arguments += @('--add-host',"host.docker.internal:$DockerHostAddress")
}
$identityEnvironment = [ordered]@{
    D365_AAD_TENANT_ID = $AadTenantId
    D365_AAD_REALM = $AadRealm
    D365_AAD_TENANT_GUID = $AadTenantGuid
    D365_ADMIN_PRINCIPAL = $AdminPrincipal
}
foreach ($identitySetting in $identityEnvironment.GetEnumerator()) {
    if ($identitySetting.Value) { $arguments += @('--env',"$($identitySetting.Key)=$($identitySetting.Value)") }
}
$arguments += @(
    '--mount',"type=bind,source=$webRoot,target=C:\AOSService\WebRoot",
    '--mount',"type=bind,source=$secrets,target=C:\D365Secrets,readonly",
    '--mount',"type=bind,source=$logs,target=C:\D365Logs",
    '--mount',"type=bind,source=$scriptRoot,target=C:\D365BootstrapScripts,readonly",
    '--env',"D365_AOS_HOSTNAME=$Hostname",
    '--env',"D365_AOS_HTTPS_PORT=$HttpsPort",
    '--env',"D365_BATCH=$Batch"
)
if ($LinkFarm) {
    $arguments += @('--mount',"type=bind,source=$packages,target=C:\D365Source\PackagesLocalDirectory,readonly",
                    '--env','D365_PACKAGES_SOURCE=C:\D365Source\PackagesLocalDirectory')
} else {
    $arguments += @('--mount',"type=bind,source=$packages,target=C:\AOSService\PackagesLocalDirectory,readonly")
}
if ($ModelsDirectory) {
    $arguments += @('--mount',"type=bind,source=$models,target=C:\AOSService\LocalModelPackages")
}
$arguments += @(
    '--entrypoint','powershell.exe',$imageId,
    '-NoProfile','-ExecutionPolicy','Bypass','-File','C:\D365BootstrapScripts\Initialize-AosRuntime.ps1'
)

[ordered]@{
    schema = 1
    imageId = $imageId
    container = $Name
    hostname = $Hostname
    httpsPort = $HttpsPort
    dnsServers = @($DnsServers)
    dockerHostAddress = $DockerHostAddress
    aadTenantId = $AadTenantId
    aadApplicationId = $AadApplicationId
    aadRealm = $AadRealm
    aadTenantGuid = $AadTenantGuid
    adminPrincipal = $AdminPrincipal
    application = $manifest.application
    platform = $manifest.platform
    bootstrap = $bootstrap
    packages = $packages
    linkFarm = [bool]$LinkFarm
    batchAtCreation = $Batch
    models = $(if ($ModelsDirectory) { $models } else { $null })
    database = $sql.Database
    storage = 'container layer (C:\D365Storage)'
    initializerSha256 = (Get-FileHash -LiteralPath $initializer -Algorithm SHA256).Hash
    createdUtc = [DateTime]::UtcNow.ToString('o')
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $instance 'deployment.json') -Encoding UTF8

& docker @arguments
if ($LASTEXITCODE -ne 0) { throw 'Clean AOS container creation failed.' }

$deadline = (Get-Date).AddSeconds($HealthTimeoutSeconds)
do {
    Start-Sleep -Seconds 10
    $state = ((@(& docker --host $DockerHost inspect $Name --format '{{.State.Status}}|{{if .State.Health}}{{.State.Health.Status}}{{end}}')) -join '').Trim()
    if ($state -match '^exited|^dead') {
        & docker --host $DockerHost logs --tail 200 $Name
        throw "Clean AOS container stopped during initialization: $state"
    }
    Write-Host "$(Get-Date -Format o) $Name $state"
} until ($state -eq 'running|healthy' -or (Get-Date) -ge $deadline)

if ($state -ne 'running|healthy') {
    & docker --host $DockerHost logs --tail 200 $Name
    throw "Clean AOS container did not become healthy within $HealthTimeoutSeconds seconds."
}

[pscustomobject]@{
    Container = $Name
    State = 'healthy'
    Url = "https://${Hostname}:$HttpsPort/"
    Application = $manifest.application
    Platform = $manifest.platform
    Database = $sql.Database
}

