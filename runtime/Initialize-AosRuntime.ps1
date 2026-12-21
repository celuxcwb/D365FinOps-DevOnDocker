[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingConvertToSecureStringWithPlainText', '', Justification = 'The password comes from a secrets file readable only by its owner, SYSTEM and Administrators; the cmdlet that consumes it needs a SecureString.')]
param()
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$mountedWebRoot = 'C:\D365Source\WebRoot'
$webRoot = if ($env:D365_WEB_ROOT) { $env:D365_WEB_ROOT } else { 'C:\AOSService\WebRoot' }
$packagesRoot = if ($env:D365_PACKAGES_ROOT) { $env:D365_PACKAGES_ROOT } else { 'C:\AOSService\PackagesLocalDirectory' }
# Link-farm layout: the version cache PackagesLocalDirectory is mounted read-only at D365_PACKAGES_SOURCE
# and shared by every instance of that version. The container-layer PackagesLocalDirectory only holds
# links to it, so custom packages from LocalModelPackages can be linked in next to them.
$packagesSource = $env:D365_PACKAGES_SOURCE
if ($packagesSource) {
    if (-not (Test-Path -LiteralPath (Join-Path $packagesSource 'bin'))) {
        throw "D365_PACKAGES_SOURCE does not contain a PackagesLocalDirectory: $packagesSource"
    }
    New-Item -ItemType Directory -Path $packagesRoot -Force | Out-Null
    $linkedBase = 0
    Get-ChildItem -LiteralPath $packagesSource -Force | ForEach-Object {
        $target = Join-Path $packagesRoot $_.Name
        if (-not (Test-Path -LiteralPath $target)) {
            New-Item -ItemType SymbolicLink -Path $target -Target $_.FullName | Out-Null
            $linkedBase++
        }
    }
    Write-Host "Linked $linkedBase entries from $packagesSource into $packagesRoot."
}
$sourceWebRoot = if (Test-Path -LiteralPath (Join-Path $mountedWebRoot 'web.config')) {
    $mountedWebRoot
} else {
    $webRoot
}
$secretPath = 'C:\D365Secrets\sql.json'
$aadIdentityPath = 'C:\D365Secrets\aad.json'
$certificateSecretPath = 'C:\D365Secrets\certificate.json'
$certificatePfxPath = 'C:\D365Secrets\aos-config.pfx'
$serviceCertificateSecretPath = 'C:\D365Secrets\service-certificate.json'
$serviceCertificatePfxPath = 'C:\D365Secrets\aos-service.pfx'
$tlsCertificateSecretPath = 'C:\D365Secrets\tls-certificate.json'
$tlsCertificatePfxPath = 'C:\D365Secrets\tls.pfx'
$appPoolName = 'AOSService'
$siteName = 'AOSService'
$appCmd = 'C:\Windows\System32\inetsrv\appcmd.exe'
$azuriteExe = 'C:\D365Container\azurite.exe'
$mountedHealthCheck = 'C:\D365BootstrapScripts\Test-AosHealth.ps1'
if (Test-Path -LiteralPath $mountedHealthCheck) {
    Copy-Item -LiteralPath $mountedHealthCheck -Destination 'C:\D365Container\Test-AosHealth.ps1' -Force
}

if (-not (Test-Path -LiteralPath (Join-Path $sourceWebRoot 'web.config'))) {
    throw "D365FO WebRoot was not found in the image or at the optional mount $mountedWebRoot."
}
if (-not (Test-Path -LiteralPath $secretPath)) {
    throw "SQL secret is not mounted at $secretPath."
}
if (-not (Test-Path -LiteralPath $certificateSecretPath) -or -not (Test-Path -LiteralPath $certificatePfxPath)) {
    throw 'AOS configuration certificate secrets are not mounted.'
}
if (-not (Test-Path -LiteralPath $serviceCertificateSecretPath) -or -not (Test-Path -LiteralPath $serviceCertificatePfxPath)) {
    throw 'AOS WCF service certificate secrets are not mounted.'
}
if (-not (Test-Path -LiteralPath $tlsCertificateSecretPath) -or -not (Test-Path -LiteralPath $tlsCertificatePfxPath)) {
    throw 'TLS certificate secrets are not mounted.'
}
if (-not (Test-Path -LiteralPath $packagesRoot)) {
    throw "PackagesLocalDirectory was not found in the image or at $packagesRoot."
}
$localModelRoot = 'C:\AOSService\LocalModelPackages'
if (Test-Path -LiteralPath $localModelRoot) {
    $modelLinks = [Collections.Generic.List[string]]::new()
    Get-ChildItem -LiteralPath $localModelRoot -Directory | ForEach-Object {
        $target = Join-Path $packagesRoot $_.Name
        if (-not (Test-Path -LiteralPath $target)) {
            New-Item -ItemType SymbolicLink -Path $target -Target $_.FullName -Force | Out-Null
            $modelLinks.Add("$($_.FullName) -> $target")
        }
    }
    if ($modelLinks.Count -gt 0) {
        $modelLinks | Set-Content -LiteralPath 'C:\D365Logs\model-links.txt' -Encoding UTF8
        Write-Host "Linked $($modelLinks.Count) mounted model package(s) into PackagesLocalDirectory."
    }
}
if (-not $env:D365_AZURITE_SCRIPT -and -not (Test-Path -LiteralPath $azuriteExe)) {
    throw "Azurite executable was not found at $azuriteExe."
}

$runtimeBin = Join-Path $packagesRoot 'bin'
$webBin = Join-Path $webRoot 'bin'
$env:Path = "$runtimeBin;$webBin;$env:Path"
$aosHostname = if ($env:D365_AOS_HOSTNAME) { $env:D365_AOS_HOSTNAME } else { 'd365finance.ondocker.local' }
$httpsHostPort = if ($env:D365_AOS_HTTPS_PORT) { [int]$env:D365_AOS_HTTPS_PORT } else { 18443 }
$externalUrl = "https://${aosHostname}:$httpsHostPort/"

$aadIdentity = if (Test-Path -LiteralPath $aadIdentityPath) {
    Get-Content -LiteralPath $aadIdentityPath -Raw | ConvertFrom-Json
} else { $null }
$effectiveAadTenantId = if ($env:D365_AAD_TENANT_ID) { $env:D365_AAD_TENANT_ID } elseif ($aadIdentity) { $aadIdentity.tenantId } else { $null }
$effectiveAadTenantGuid = if ($env:D365_AAD_TENANT_GUID) { $env:D365_AAD_TENANT_GUID } elseif ($aadIdentity) { $aadIdentity.tenantGuid } else { $null }
$effectiveAdminPrincipal = if ($env:D365_ADMIN_PRINCIPAL) { $env:D365_ADMIN_PRINCIPAL } elseif ($aadIdentity) { $aadIdentity.adminPrincipal } else { $null }
$effectiveAadRealm = if ($env:D365_AAD_REALM) {
    $env:D365_AAD_REALM
} elseif ($aadIdentity.applicationId) {
    "spn:$($aadIdentity.applicationId)"
} elseif ($aadIdentity.realm) {
    $aadIdentity.realm
} else { $null }
if (-not $effectiveAadTenantId -or -not $effectiveAadRealm) {
    throw 'AAD tenant and Application ID/realm are required. Supply container environment values or C:\D365Secrets\aad.json.'
}
if ($effectiveAadRealm -notmatch '^spn:[0-9a-fA-F-]{36}$' -or $effectiveAadRealm -match '^spn:0{8}-0{4}-0{4}-0{4}-0{12}$') {
    throw "Invalid AAD realm: $effectiveAadRealm"
}

# Process isolation shares the host kernel. When the host has a hotpatch for an OS DLL that the
# container's (older) copy cannot take, loading it fails with STATUS_INVALID_IMAGE_HASH. Observed with
# inetsrv\gzip.dll: every compressible response became HTTP 500.19 / Win32 577. Compression is
# pointless on a local dev box, so the gzip scheme is removed.
$gzipScheme = & $appCmd list config -section:system.webServer/httpCompression | Select-String "name=.gzip."
if ($gzipScheme) { & $appCmd set config -section:system.webServer/httpCompression "/-[name='gzip']" /commit:apphost | Out-Null }
& $appCmd set config -section:system.webServer/urlCompression /doStaticCompression:false /doDynamicCompression:false /commit:apphost | Out-Null
Write-Host 'Starting Azurite blob, queue and table services...'
$azuriteArguments = @(
    '--blobHost', '0.0.0.0', '--blobPort', '10000',
    '--queueHost', '0.0.0.0', '--queuePort', '10001',
    '--tableHost', '0.0.0.0', '--tablePort', '10002',
    '--loose',
    '--skipApiVersionCheck',
    '--disableTelemetry',
    '--silent'
)
if ($env:D365_AZURITE_IN_MEMORY -eq 'true') {
    $azuriteArguments += '--inMemoryPersistence'
} else {
    $azuriteArguments += @('--location', 'C:\D365Storage')
}
$azuriteStdout = 'C:\D365Logs\azurite.stdout.log'
$azuriteStderr = 'C:\D365Logs\azurite.stderr.log'
$azuriteFile = $azuriteExe
if ($env:D365_AZURITE_SCRIPT) {
    # npm Azurite has no telemetry switch; it is only accepted by newer builds.
    $azuriteFile = $env:D365_AZURITE_EXE
    $azuriteArguments = @($env:D365_AZURITE_SCRIPT) + @($azuriteArguments | Where-Object { $_ -ne '--disableTelemetry' })
}
# Azurite saves its metadata by writing <db>.json~ and renaming it to <db>.json. On a mounted folder (named volume or
# bind mount) that save fails with ENOENT on a new container and Azurite exits; in the container layer it never
# failed (tested 2026-12-17). So C:\D365Storage is a plain folder of the container layer: it survives stop, start and
# restart, and is lost only when the container is replaced. Older containers that mount a volume there still work.
# Connecting before all three services log "successfully listening" can also start a second save mid-rename: wait
# for those lines first. Retry anyway, keeping any .json~ left behind.
if ($env:D365_AZURITE_IN_MEMORY -ne 'true') { New-Item -ItemType Directory -Path 'C:\D365Storage' -Force | Out-Null }
$storageReady = $false
for ($attempt = 1; $attempt -le 3 -and -not $storageReady; $attempt++) {
    $azuriteProcess = Start-Process -FilePath $azuriteFile -ArgumentList $azuriteArguments -WorkingDirectory 'C:\D365Storage' -PassThru -WindowStyle Hidden -RedirectStandardOutput $azuriteStdout -RedirectStandardError $azuriteStderr
    # Under memory pressure Node can take well over a minute to open the three ports.
    $azuriteDeadline = (Get-Date).AddSeconds(120)
    do {
        Start-Sleep -Seconds 1
        $azuriteOutput = [string](Get-Content -LiteralPath $azuriteStdout -Raw -ErrorAction SilentlyContinue)
        $listening = ([regex]::Matches($azuriteOutput, 'successfully listening')).Count
    } until ($azuriteProcess.HasExited -or $listening -ge 3 -or (Get-Date) -ge $azuriteDeadline)
    do {
        if ($azuriteProcess.HasExited) { break }
        $storageReady =
            (Test-NetConnection 127.0.0.1 -Port 10000 -InformationLevel Quiet) -and
            (Test-NetConnection 127.0.0.1 -Port 10001 -InformationLevel Quiet) -and
            (Test-NetConnection 127.0.0.1 -Port 10002 -InformationLevel Quiet)
        if (-not $storageReady) { Start-Sleep -Seconds 2 }
    } until ($storageReady -or (Get-Date) -ge $azuriteDeadline)
    if ($storageReady -and $azuriteProcess.HasExited) { $storageReady = $false }
    if (-not $storageReady) {
        # An empty stderr reads as $null: cast before trimming, or the retry itself fails.
        $details = if (Test-Path -LiteralPath $azuriteStderr) { ([string](Get-Content -LiteralPath $azuriteStderr -Raw -ErrorAction SilentlyContinue)).Trim() } else { '' }
        if (-not $details) { $details = if ($azuriteProcess.HasExited) { "exited with code $($azuriteProcess.ExitCode)" } else { 'ports not open in time' } }
        if (-not $azuriteProcess.HasExited) { Stop-Process -Id $azuriteProcess.Id -Force -ErrorAction SilentlyContinue }
        if ($attempt -ge 3) { throw "Azurite did not start after $attempt attempts (exit code $($azuriteProcess.ExitCode)). $details" }
        Write-Host "Azurite attempt $attempt failed ($details); retrying."
        Start-Sleep -Seconds 3
    }
}
Write-Host 'Azurite is ready on ports 10000, 10001 and 10002.'

if ($sourceWebRoot -ne $webRoot -and -not (Test-Path -LiteralPath (Join-Path $webRoot 'bin\Batch.exe'))) {
    Write-Host 'Copying D365FO WebRoot into the container writable layer...'
    New-Item -ItemType Directory -Path $webRoot -Force | Out-Null
    & robocopy.exe $sourceWebRoot $webRoot /E /COPY:DAT /DCOPY:DAT /MT:16 /R:2 /W:2 /NFL /NDL /NJH /NJS /NP `
        /XF '*.bak' '*.candidate' '*.pre-*' 'web.config.before-*'
    if ($LASTEXITCODE -gt 7) {
        throw "Robocopy failed with exit code $LASTEXITCODE."
    }
}

# Custom models publish web resources (AxResource) the way the installer does for standard modules:
# <Module>\<Model>\AxResource\ResourceContent\<Type>\* -> WebRoot\Resources\<Type>\*. Each file is
# copied, not linked: WebRoot is a bind mount, so IIS resolves a symbolic link on the host, where the
# container path of the package does not exist (404, Win32 error 2). The files published at the previous
# start (the manifest) are removed first, so a model taken out of models\active leaves nothing behind.
# The Visual Studio extension republishes the same way, with the same manifest, after each deploy.
$customPackages = 'C:\AOSService\LocalModelPackages'
$webResourceRoot = Join-Path $webRoot 'Resources'
$resourceLinkManifest = 'C:\D365Logs\custom-resource-links.txt'
if (Test-Path -LiteralPath $resourceLinkManifest) {
    foreach ($old in Get-Content -LiteralPath $resourceLinkManifest) {
        # Get-Item -Force also finds a broken symbolic link left by an older version.
        if ($old -and (Get-Item -LiteralPath $old -Force -ErrorAction SilentlyContinue)) { Remove-Item -LiteralPath $old -Force }
    }
    Remove-Item -LiteralPath $resourceLinkManifest -Force
}
$linkedResourcePaths = [Collections.Generic.List[string]]::new()
if (Test-Path -LiteralPath $customPackages) {
    foreach ($content in Get-ChildItem -LiteralPath $customPackages -Directory | ForEach-Object { Get-ChildItem -LiteralPath $_.FullName -Directory } |
            ForEach-Object { Join-Path $_.FullName 'AxResource\ResourceContent' } | Where-Object { Test-Path -LiteralPath $_ }) {
        Get-ChildItem -LiteralPath $content -File -Recurse | ForEach-Object {
            $targetPath = Join-Path $webResourceRoot $_.FullName.Substring($content.Length).TrimStart('\')
            if (Get-Item -LiteralPath $targetPath -Force -ErrorAction SilentlyContinue) {
                Write-Warning "Custom resource not published, a standard file has the same name: $targetPath"
                return
            }
            New-Item -ItemType Directory -Path (Split-Path -Parent $targetPath) -Force | Out-Null
            Copy-Item -LiteralPath $_.FullName -Destination $targetPath -Force
            $linkedResourcePaths.Add($targetPath)
        }
    }
}
$linkedResourcePaths | Set-Content -LiteralPath $resourceLinkManifest -Encoding UTF8
Write-Host "Published $($linkedResourcePaths.Count) custom web resources into $webResourceRoot."

$secret = Get-Content -LiteralPath $secretPath -Raw | ConvertFrom-Json
$declaredSqlServer = [string]$secret.Server
if ($secret.Server -match '^host\.docker\.internal,(\d+)$') {
    $sqlPort = [int]$Matches[1]
    $reachableHost = Resolve-DnsName host.docker.internal -Type A -ErrorAction SilentlyContinue |
        Where-Object IPAddress |
        ForEach-Object {
            if (Test-NetConnection $_.IPAddress -Port $sqlPort -InformationLevel Quiet -WarningAction SilentlyContinue) { $_.IPAddress }
        } |
        Select-Object -First 1
    if ($reachableHost) { $secret.Server = "$reachableHost,$sqlPort" }
}
$configPath = Join-Path $webRoot 'web.config'
[xml]$config = Get-Content -LiteralPath $configPath
$settings = @($config.configuration.appSettings.add)

function Set-AppSetting([string]$Key, [string]$Value) {
    $node = $settings | Where-Object key -eq $Key | Select-Object -First 1
    if ($node) {
        $node.value = $Value
    } else {
        $node = $config.CreateElement('add')
        $node.SetAttribute('key', $Key)
        $node.SetAttribute('value', $Value)
        [void]$config.configuration.appSettings.AppendChild($node)
        $script:settings += $node
    }
}

$certificateSecret = Get-Content -LiteralPath $certificateSecretPath -Raw | ConvertFrom-Json
$certificate = Get-Item -LiteralPath "Cert:\LocalMachine\My\$($certificateSecret.Thumbprint)" -ErrorAction SilentlyContinue
if (-not $certificate) {
    $certificatePassword = ConvertTo-SecureString $certificateSecret.Password -AsPlainText -Force
    $certificate = Import-PfxCertificate `
        -FilePath $certificatePfxPath `
        -CertStoreLocation 'Cert:\LocalMachine\My' `
        -Password $certificatePassword `
        -Exportable
}
if (-not $certificate.HasPrivateKey) {
    throw "Imported certificate $($certificate.Thumbprint) has no private key."
}

$serviceCertificateSecret = Get-Content -LiteralPath $serviceCertificateSecretPath -Raw | ConvertFrom-Json
$serviceCertificate = Get-Item -LiteralPath "Cert:\LocalMachine\My\$($serviceCertificateSecret.Thumbprint)" -ErrorAction SilentlyContinue
if (-not $serviceCertificate) {
    $serviceCertificatePassword = ConvertTo-SecureString $serviceCertificateSecret.Password -AsPlainText -Force
    $serviceCertificate = Import-PfxCertificate `
        -FilePath $serviceCertificatePfxPath `
        -CertStoreLocation 'Cert:\LocalMachine\My' `
        -Password $serviceCertificatePassword `
        -Exportable
}
if (-not $serviceCertificate.HasPrivateKey) {
    throw "Imported WCF service certificate $($serviceCertificate.Thumbprint) has no private key."
}

$tlsCertificateSecret = Get-Content -LiteralPath $tlsCertificateSecretPath -Raw | ConvertFrom-Json
$tlsCertificate = Get-Item -LiteralPath "Cert:\LocalMachine\My\$($tlsCertificateSecret.Thumbprint)" -ErrorAction SilentlyContinue
if (-not $tlsCertificate) {
    $tlsCertificatePassword = ConvertTo-SecureString $tlsCertificateSecret.Password -AsPlainText -Force
    $tlsCertificate = Import-PfxCertificate `
        -FilePath $tlsCertificatePfxPath `
        -CertStoreLocation 'Cert:\LocalMachine\My' `
        -Password $tlsCertificatePassword `
        -Exportable
}
if (-not $tlsCertificate.HasPrivateKey) {
    throw "Imported TLS certificate $($tlsCertificate.Thumbprint) has no private key."
}

$runtimeSecretStatePath = 'C:\D365Container\runtime-secret-state.json'
$identityMaterial = "$declaredSqlServer|$($secret.Database)|$($secret.Login)|$($certificate.Thumbprint)"
$identityBytes = [Text.Encoding]::UTF8.GetBytes($identityMaterial)
$identityHasher = [Security.Cryptography.SHA256]::Create()
try { $runtimeSecretIdentity = ([BitConverter]::ToString($identityHasher.ComputeHash($identityBytes))).Replace('-','') }
finally { $identityHasher.Dispose() }
$runtimeSecretsInitialized = Test-Path -LiteralPath $runtimeSecretStatePath
if ($runtimeSecretsInitialized) {
    $runtimeSecretState = Get-Content -LiteralPath $runtimeSecretStatePath -Raw | ConvertFrom-Json
    if ($runtimeSecretState.schema -ne 1 -or $runtimeSecretState.identitySha256 -ne $runtimeSecretIdentity) {
        throw 'SQL identity or configuration certificate changed. Create a new isolated container to preserve encrypted configuration state.'
    }
}

foreach ($node in $settings) {
    if ($node.value -match '^[0-9A-Fa-f]{40}$') {
        $node.value = $certificate.Thumbprint
    } elseif ($node.key -match 'Thumbprint|TrustedCertificates') {
        $node.value = [regex]::Replace($node.value, '[0-9A-Fa-f]{40}', $certificate.Thumbprint)
    }
}

# WCF endpoints use a separate certificate from the general AOS configuration
# certificate. Rewriting these nodes makes the image portable while keeping the
# private keys outside the image.
foreach ($serviceCertificateNode in $config.SelectNodes('//serviceCertificate[@findValue]')) {
    $serviceCertificateNode.SetAttribute('findValue', $serviceCertificate.Thumbprint)
}

$certificateConfigFiles = @(
    (Join-Path $webRoot 'wif.config'),
    (Join-Path $webRoot 'wif.services.config'),
    (Join-Path $webRoot 'data\web.config')
)
foreach ($certificateConfigFile in $certificateConfigFiles) {
    if (Test-Path -LiteralPath $certificateConfigFile) {
        $content = Get-Content -LiteralPath $certificateConfigFile -Raw
        $content = [regex]::Replace($content, '(?i)[0-9a-f]{40}', $certificate.Thumbprint)
        $content = $content.Replace('SESSION_AUTHENTICATION_HANDLER_CERT_THUMBPRINT', $certificate.Thumbprint)
        $content = $content.Replace('TRUSTED_CERTIFICATE_THUMBPRINT_PLACEHOLDER', $certificate.Thumbprint)
        if ([IO.Path]::GetFileName($certificateConfigFile) -eq 'wif.config') {
            [xml]$wifConfig = $content
            if ($effectiveAadRealm) {
                $audience = $wifConfig.SelectSingleNode('//audienceUris/add')
                if ($audience) { $audience.SetAttribute('value', $effectiveAadRealm) }
            }
            $registry = $wifConfig.SelectSingleNode('//issuerNameRegistry')
            if ($registry) {
                foreach ($child in @($registry.ChildNodes)) { [void]$registry.RemoveChild($child) }
                foreach ($issuerName in @('SSRS_TOKEN_ISSUER_URI','MDS_RUNNER_TOKEN_ISSUER_URI','LOCATOR_SERVICE_CLIENT_CERT_ISSUER_URI')) {
                    $authority = $wifConfig.CreateElement('authority')
                    $authority.SetAttribute('name', $issuerName)
                    $keys = $wifConfig.CreateElement('keys')
                    $key = $wifConfig.CreateElement('add')
                    $key.SetAttribute('thumbprint', $certificate.Thumbprint)
                    [void]$keys.AppendChild($key)
                    [void]$authority.AppendChild($keys)
                    $validIssuers = $wifConfig.CreateElement('validIssuers')
                    $issuer = $wifConfig.CreateElement('add')
                    $issuer.SetAttribute('name', $issuerName)
                    [void]$validIssuers.AppendChild($issuer)
                    [void]$authority.AppendChild($validIssuers)
                    [void]$registry.AppendChild($authority)
                }
            }
            $wifConfig.Save($certificateConfigFile)
        } else {
            Set-Content -LiteralPath $certificateConfigFile -Value $content -Encoding UTF8
        }
    }
}

$wifServicesPath = Join-Path $webRoot 'wif.services.config'
[xml]$wifServices = Get-Content -LiteralPath $wifServicesPath
$wsFederation = $wifServices.'system.identityModel.services'.federationConfiguration.wsFederation
$cookieHandler = $wifServices.'system.identityModel.services'.federationConfiguration.cookieHandler
$wsFederation.reply = $externalUrl
if ($effectiveAadTenantId) { $wsFederation.issuer = "https://login.windows.net/$effectiveAadTenantId/wsfed" }
$wsFederation.realm = $effectiveAadRealm
$cookieHandler.domain = $aosHostname
$wifServices.Save($wifServicesPath)

[xml]$wifAudienceConfig = Get-Content -LiteralPath (Join-Path $webRoot 'wif.config')
$audienceNode = $wifAudienceConfig.SelectSingleNode('//audienceUris/add')
if ($audienceNode) { $audienceNode.SetAttribute('value', $effectiveAadRealm) }
$wifAudienceConfig.Save((Join-Path $webRoot 'wif.config'))

Set-AppSetting 'DataAccess.DbServer' $secret.Server
Set-AppSetting 'DataAccess.Database' $secret.Database
if (-not $runtimeSecretsInitialized) {
    Set-AppSetting 'DataAccess.SqlUser' $secret.Login
    Set-AppSetting 'DataAccess.SqlPwd' $secret.Password
    Set-AppSetting 'DataAccess.AxAdminSqlUser' $secret.Login
    Set-AppSetting 'DataAccess.AxAdminSqlPwd' $secret.Password
}
Set-AppSetting 'DataAccess.ReadOnlySecondaryDbServers' $secret.Server
Set-AppSetting 'Common.HostingEnvironment' 'ComputeEmulator'
Set-AppSetting 'Aos.MetadataDirectory' $packagesRoot
Set-AppSetting 'Aos.PackageDirectory' $packagesRoot
Set-AppSetting 'Aos.AppRoot' $webRoot
Set-AppSetting 'Infrastructure.WebRoot' $webRoot
Set-AppSetting 'Common.BinDir' $packagesRoot
Set-AppSetting 'bindir' $packagesRoot
foreach ($certificateSetting in @(
    'Infrastructure.ClientCertificateThumbprint',
    'Infrastructure.CsuClientCertThumbprint',
    'Infrastructure.DaxRunnerTokenUserCertThumbprint',
    'Infrastructure.InternalServiceCertificateThumbprints',
    'Infrastructure.SessionAuthenticationCertificateThumbprint',
    'Infrastructure.S2SCertThumbprint',
    'Infrastructure.TrustedCertificates',
    'DataAccess.DataEncryptionCertificateThumbprint',
    'DataAccess.DataSigningCertificateThumbprint',
    'DataAccess.DataEncryptionCertificateThumbprintLegacy',
    'DataAccess.DataSigningCertificateThumbprintLegacy'
)) {
    Set-AppSetting $certificateSetting $certificate.Thumbprint
}
Set-AppSetting 'Infrastructure.HostUrl' $externalUrl
Set-AppSetting 'Infrastructure.FullyQualifiedDomainName' $aosHostname
Set-AppSetting 'Infrastructure.HostName' $aosHostname
Set-AppSetting 'Infrastructure.ApplicationName' $siteName
Set-AppSetting 'AzureStorage.StorageConnectionString' 'UseDevelopmentStorage=true'
Set-AppSetting 'Aos.AxPackageStorage' 'UseDevelopmentStorage=true'
Set-AppSetting 'Infrastructure.StartStorageEmulator' 'false'
Set-AppSetting 'IsOneboxEnvironment' 'True'
Set-AppSetting 'UseLazyTypeLoader' 'True'
Set-AppSetting 'DataAccess.UseManagedDatastack' 'False'
Set-AppSetting 'Infrastructure.HttpProtocol' 'Https'
Set-AppSetting 'Infrastructure.ClickonceAppsDirectory' 'apps'
Set-AppSetting 'Infrastructure.VSToolsCount' '1'
Set-AppSetting 'Aos.PackageMountDrive' 'DeploymentBinding'
Set-AppSetting 'Aos.Packages' 'dynamicsax-meta-platform-development,dynamicsax-meta-application-development'
Set-AppSetting 'Common.DevToolsBinDir' (Join-Path $packagesRoot 'bin')
Set-AppSetting 'Microsoft.Dynamics.AX.AosConfig.AzureConfig.bindir' $packagesRoot
Set-AppSetting 'PersistentVirtualMachineIPAddress' 'localhost'
Set-AppSetting 'PersistentVirtualMachineIPAddressSSAS' '127.0.0.1'
Set-AppSetting 'PersistentVirtualMachineIPAddressSSRS' '127.0.0.1'
Set-AppSetting 'Aad.AcsTokenIssuer' 'https://fakeacs.accesscontrol.windows.net/'
Set-AppSetting 'SmbStorage.FileSharePath' 'C:\AXWeb_SMBShare'
Set-AppSetting 'SmbStorage.SharedAccessThumbprint' '[InProc Test]'
Set-AppSetting 'Infrastructure.ServiceControllerAddress' ''
Set-AppSetting 'Services.ServiceControllerAddress' ''
Set-AppSetting 'Infrastructure.ServiceUnitName' 'AOS'
Set-AppSetting 'Infrastructure.InstanceEndpointIPAddress' 'localhost'
Set-AppSetting 'Infrastructure.PersistentVirtualMachineIPAddress' 'localhost'

# Tenant-specific one-box identity values remain configurable at runtime.
if ($effectiveAadTenantId) {
    Set-AppSetting 'Aad.AADTenantId' $effectiveAadTenantId
    Set-AppSetting 'Aad.AADIssuerNameFormat' 'https://sts.windows.net/{0}/'
    Set-AppSetting 'Aad.AADLoginWsfedEndpointFormat' 'https://login.windows.net/{0}/wsfed'
    Set-AppSetting 'Aad.AADMetadataLocationFormat' 'https://login.windows.net/{0}/FederationMetadata/2007-06/FederationMetadata.xml'
    Set-AppSetting 'Aad.AADValidAudience' ''
    Set-AppSetting 'Aad.FederationMetadataLocation' 'https://login.windows.net/common/FederationMetadata/2007-06/FederationMetadata.xml'
    Set-AppSetting 'FederationMetadataLocation' 'https://login.windows.net/common/FederationMetadata/2007-06/FederationMetadata.xml'
    Set-AppSetting 'GraphApi.GraphAPIAADResource' 'https://graph.windows.net'
    Set-AppSetting 'GraphApi.MicrosoftGraphResource' 'https://graph.microsoft.com'
}
Set-AppSetting 'Aad.Realm' $effectiveAadRealm
if ($effectiveAadTenantGuid) { Set-AppSetting 'Aad.TenantDomainGUID' $effectiveAadTenantGuid }
if ($effectiveAdminPrincipal) {
    Set-AppSetting 'Provisioning.AdminPrincipalName' $effectiveAdminPrincipal
    Set-AppSetting 'Provisioning.AdminIdentityProvider' 'https://sts.windows.net/'
    Set-AppSetting 'Provisioning.TenantId' 'OneBox'
}
$axHostConfig = Join-Path $webRoot 'AxHost.exe.config'
if ($effectiveAadRealm -and (Test-Path -LiteralPath $axHostConfig)) {
    $axContent = Get-Content -LiteralPath $axHostConfig -Raw
    $axContent = [regex]::Replace($axContent, '(?i)(key="Aad\.Realm"\s+value=")[^"]*', "`$1$effectiveAadRealm")
    Set-Content -LiteralPath $axHostConfig -Value $axContent -Encoding UTF8
}

$config.Save($configPath)

$encryptor = Join-Path $webRoot 'bin\Microsoft.Dynamics.AX.Framework.ConfigEncryptor.exe'
function New-EncryptedRuntimeSecret([int]$ByteLength) {
    $bytes = New-Object byte[] $ByteLength
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    $plain = [Convert]::ToBase64String($bytes)
    $encrypted = (& $encryptor -encrypt $plain -encryptCert $certificate.Thumbprint -signCert $certificate.Thumbprint | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($encrypted)) {
        throw 'ConfigEncryptor could not generate a runtime encryption secret.'
    }
    return $encrypted
}

# Clean VHDs intentionally leave these values empty. Generate them per host so
# the image remains portable and does not carry another machine's encryption
# material. Existing values are preserved on container restarts.
$dataEncryptionKeyNode = $settings | Where-Object key -eq 'CertificateHandler.DataEncryptionKey' | Select-Object -First 1
$dataEncryptionIvNode = $settings | Where-Object key -eq 'CertificateHandler.DataEncryptionIV' | Select-Object -First 1
if ($dataEncryptionKeyNode -and [string]::IsNullOrWhiteSpace($dataEncryptionKeyNode.value)) {
    $dataEncryptionKeyNode.value = New-EncryptedRuntimeSecret 32
}
if ($dataEncryptionIvNode -and [string]::IsNullOrWhiteSpace($dataEncryptionIvNode.value)) {
    $dataEncryptionIvNode.value = New-EncryptedRuntimeSecret 16
}

$config.Save($configPath)
if (-not $runtimeSecretsInitialized) {
    & $encryptor -encrypt $configPath
    if ($LASTEXITCODE -ne 0) {
        throw "ConfigEncryptor failed with exit code $LASTEXITCODE."
    }
    [ordered]@{
        schema=1
        identitySha256=$runtimeSecretIdentity
        certificateThumbprint=$certificate.Thumbprint
        initializedUtc=[datetime]::UtcNow.ToString('o')
    } | ConvertTo-Json | Set-Content -LiteralPath $runtimeSecretStatePath -Encoding UTF8
} else {
    Write-Host 'Preserved previously encrypted SQL and runtime secrets.'
}

$formsServerCounterCategory = 'Microsoft Dynamics AX Forms Server'
if (-not [Diagnostics.PerformanceCounterCategory]::Exists($formsServerCounterCategory)) {
    Write-Host "Registering D365FO performance counter category '$formsServerCounterCategory'..."
    Push-Location (Join-Path $webRoot 'bin')
    try {
        [Reflection.Assembly]::LoadFrom((Join-Path $webRoot 'bin\Microsoft.Dynamics.ApplicationPlatform.PerformanceCounters.dll')) | Out-Null
        $instrumentationAssembly = [Reflection.Assembly]::LoadFrom((Join-Path $webRoot 'bin\Microsoft.Dynamics.ApplicationPlatform.XppServices.Instrumentation.dll'))
        $counterType = $instrumentationAssembly.GetType(
            'Microsoft.Dynamics.ApplicationPlatform.XppServices.Instrumentation.FormsServerPerformanceCounters',
            $true
        )
        $counterInstance = $counterType.GetProperty('Instance', [Reflection.BindingFlags]'Public,Static').GetValue($null)
        $counterInstance.CreatePerformanceCounters()
    } finally {
        Pop-Location
    }
}
if (-not [Diagnostics.PerformanceCounterCategory]::Exists($formsServerCounterCategory)) {
    throw "Performance counter category '$formsServerCounterCategory' was not registered."
}

$serviceCounterCategories = @(
    @('Microsoft.Dynamics.ApplicationPlatform.Services.Instrumentation.ConnectorServicePerformanceCounters', 'Microsoft Dynamics AX Connector Service'),
    @('Microsoft.Dynamics.ApplicationPlatform.Services.Instrumentation.CustomServicesPerformanceCounters', 'Microsoft Dynamics AX Custom Services'),
    @('Microsoft.Dynamics.ApplicationPlatform.Services.Instrumentation.McpServerPerformanceCounters', 'Microsoft Dynamics AX MCP Server'),
    @('Microsoft.Dynamics.ApplicationPlatform.Services.Instrumentation.MetadataServicePerformanceCounters', 'Microsoft Dynamics AX OData Metadata Service'),
    @('Microsoft.Dynamics.ApplicationPlatform.Services.Instrumentation.ODataServicePerformanceCounters', 'Microsoft Dynamics AX OData Service')
)
$serviceInstrumentationAssembly = [Reflection.Assembly]::LoadFrom(
    (Join-Path $webRoot 'bin\Microsoft.Dynamics.ApplicationPlatform.Services.Instrumentation.dll')
)
foreach ($serviceCounterCategory in $serviceCounterCategories) {
    $counterTypeName = $serviceCounterCategory[0]
    $counterCategoryName = $serviceCounterCategory[1]

    if (-not [Diagnostics.PerformanceCounterCategory]::Exists($counterCategoryName)) {
        Write-Host "Registering D365FO performance counter category '$counterCategoryName'..."
        $counterType = $serviceInstrumentationAssembly.GetType($counterTypeName, $true)
        $counterInstance = $counterType.GetProperty(
            'Instance',
            [Reflection.BindingFlags]'Public,Static'
        ).GetValue($null)
        $counterInstance.CreatePerformanceCounters()
    }

    if (-not [Diagnostics.PerformanceCounterCategory]::Exists($counterCategoryName)) {
        throw "Performance counter category '$counterCategoryName' was not registered."
    }
}

& $appCmd delete site $siteName 2>$null | Out-Null
& $appCmd delete site 'Default Web Site' 2>$null | Out-Null
& $appCmd delete apppool $appPoolName 2>$null | Out-Null
& $appCmd add apppool /name:$appPoolName /managedRuntimeVersion:v4.0 /managedPipelineMode:Integrated | Out-Null
if ($LASTEXITCODE -ne 0) { throw "IIS application pool creation failed with exit code $LASTEXITCODE." }
& $appCmd set apppool /apppool.name:$appPoolName /processModel.identityType:LocalSystem /processModel.startupTimeLimit:00:10:00 /processModel.pingingEnabled:false /startMode:AlwaysRunning | Out-Null
if ($LASTEXITCODE -ne 0) { throw "IIS application pool configuration failed with exit code $LASTEXITCODE." }
& $appCmd add site /name:$siteName /bindings:'http/*:80:' /physicalPath:$webRoot | Out-Null
if ($LASTEXITCODE -ne 0) { throw "IIS site creation failed with exit code $LASTEXITCODE." }
$httpsBindingArgument = "/+bindings.[protocol='https',bindingInformation='*:443:$aosHostname']"
& $appCmd set site /site.name:$siteName $httpsBindingArgument | Out-Null
if ($LASTEXITCODE -ne 0) { throw "IIS HTTPS binding failed with exit code $LASTEXITCODE." }
& $appCmd set app "$siteName/" /applicationPool:$appPoolName /preloadEnabled:true | Out-Null
if ($LASTEXITCODE -ne 0) { throw "IIS application configuration failed with exit code $LASTEXITCODE." }

$productConfiguration = Join-Path $webRoot 'ProductConfiguration'
if (Test-Path -LiteralPath $productConfiguration) {
    & $appCmd delete apppool 'ProductConfiguration' 2>$null | Out-Null
    & $appCmd add apppool /name:ProductConfiguration /managedRuntimeVersion:v4.0 /managedPipelineMode:Integrated | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'ProductConfiguration app pool creation failed.' }
    & $appCmd set apppool /apppool.name:ProductConfiguration /processModel.identityType:LocalSystem | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'ProductConfiguration app pool configuration failed.' }
    & $appCmd add app /site.name:$siteName /path:/ProductConfiguration /physicalPath:$productConfiguration /applicationPool:ProductConfiguration | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'ProductConfiguration application creation failed.' }
}

$sslApplicationId = '{8E893FA0-5C7D-4F31-B495-7A48E21B9C31}'
& netsh.exe http delete sslcert ipport=0.0.0.0:443 2>$null | Out-Null
& netsh.exe http add sslcert ipport=0.0.0.0:443 certhash=$($tlsCertificate.Thumbprint) appid=$sslApplicationId certstorename=MY | Out-Null
if ($LASTEXITCODE -ne 0) { throw "HTTPS certificate binding failed with exit code $LASTEXITCODE." }

Set-Service -Name WAS -StartupType Automatic
Set-Service -Name W3SVC -StartupType Automatic
Start-Service WAS
Start-Service W3SVC

$batchExe = Join-Path $webRoot 'bin\Batch.exe'
# Batch can be turned off for a faster, lighter developer instance (D365_BATCH=Disabled at creation, or
# tools\Set-D365FoBatch.ps1 later). The service's startup type is the switch: it lives in the container layer, so
# it survives docker restart, and every start below (and the VS extension's sc start) leaves a Disabled service alone.
if (-not (Get-Service -Name DynamicsAxBatch -ErrorAction SilentlyContinue)) {
    $binaryPath = "`"$batchExe`" -service `"$configPath`""
    $batchStartup = if ($env:D365_BATCH -eq 'Disabled') { 'Disabled' } else { 'Manual' }
    New-Service -Name DynamicsAxBatch `
        -BinaryPathName $binaryPath `
        -DisplayName 'Microsoft Dynamics 365 Unified Operations: Batch Management Service' `
        -StartupType $batchStartup | Out-Null
}

if ((Get-Service -Name DynamicsAxBatch).StartType -eq 'Disabled') {
    Write-Host 'Batch is disabled for this instance (tools\Set-D365FoBatch.ps1 -State Enabled turns it on).'
} else {
    try {
        Start-Service -Name DynamicsAxBatch -ErrorAction Stop
    } catch {
        Write-Warning "Batch did not start yet: $($_.Exception.Message)"
    }
}

Write-Host 'D365FO container initialization completed.'
Write-Host "IIS site: $siteName on port 80"
Write-Host "Batch status: $((Get-Service DynamicsAxBatch).Status)"

# Batch stops by itself when the database schema is behind the binaries (a new instance before its sync: "Invalid
# column name"). It is not part of the health check, so restart it here, at most every 5 minutes, unless it was
# turned off on purpose (startup type Disabled).
$lastBatchStart = Get-Date
while ($true) {
    if ($azuriteProcess.HasExited) {
        throw "Azurite exited unexpectedly with code $($azuriteProcess.ExitCode)."
    }
    $siteState = (& $appCmd list site $siteName /text:state 2>$null)
    $batchService = Get-Service DynamicsAxBatch -ErrorAction SilentlyContinue
    if ($batchService -and $batchService.StartType -ne 'Disabled' -and $batchService.Status -eq 'Stopped' -and
        ((Get-Date) - $lastBatchStart).TotalMinutes -ge 5) {
        Write-Host "$(Get-Date -Format o) Batch is stopped; starting it again."
        & sc.exe start DynamicsAxBatch | Out-Null
        $lastBatchStart = Get-Date
    }
    $batchState = (Get-Service DynamicsAxBatch -ErrorAction SilentlyContinue).Status
    Write-Host "$(Get-Date -Format o) Azurite=Running IIS=$siteState Batch=$batchState"
    Start-Sleep -Seconds 30
}


