[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingConvertToSecureStringWithPlainText', '', Justification = 'The password comes from a secrets file readable only by its owner, SYSTEM and Administrators; the cmdlet that consumes it needs a SecureString.')]
[CmdletBinding()]
param(
    # Instance secrets folder to (re)write; mounted read-only into the container.
    [Parameter(Mandatory)][string]$Destination,
    [Parameter(Mandatory)][ValidatePattern('^D365Exp_[A-Za-z0-9_]+$')][string]$Database,
    [Parameter(Mandatory)][string]$Hostname,
    [string]$SqlLogin = 'd365docker',
    [string]$SecretsRoot = (Join-Path $(if ($env:D365FO_ROOT) { $env:D365FO_ROOT } else { 'C:\D365Finops' }) 'Secrets'),
    # Existing instance secrets folder to adopt host-level secrets from (one-time migration).
    [string]$SeedFrom
)
# Host-level secrets are created once and shared by every instance on this machine:
#   sql-login.json                    SQL login used by containers (password generated, never printed)
#   certificate.json/aos-config.pfx   AOS data-encryption certificate (same for all DB copies)
#   service-certificate.json/aos-service.pfx   WCF service certificate
#   tls\<hostname>\                   TLS certificate per hostname, trusted for the current user
# No administrator rights are needed; trusting a new TLS certificate shows one Windows confirmation.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'D365Fo.Common.ps1')

New-Item -ItemType Directory -Force -Path $SecretsRoot | Out-Null
Protect-D365Path $SecretsRoot
$tlsDir = Join-Path $SecretsRoot "tls\$Hostname"

if ($SeedFrom) {
    $seed = (Resolve-Path -LiteralPath $SeedFrom).Path
    foreach ($pair in @(@('certificate.json', 'aos-config.pfx'), @('service-certificate.json', 'aos-service.pfx'))) {
        if (-not (Test-Path (Join-Path $SecretsRoot $pair[0])) -and (Test-Path (Join-Path $seed $pair[0]))) {
            $pair | ForEach-Object { Copy-Item (Join-Path $seed $_) (Join-Path $SecretsRoot $_) }
            Write-D365Info "Adopted $($pair[1]) from $seed"
        }
    }
    $seedSql = Join-Path $seed 'sql.json'
    if (-not (Test-Path (Join-Path $SecretsRoot 'sql-login.json')) -and (Test-Path $seedSql)) {
        $s = Get-Content $seedSql -Raw | ConvertFrom-Json
        [ordered]@{ Login = $s.Login; Password = $s.Password } | ConvertTo-Json | Set-Content (Join-Path $SecretsRoot 'sql-login.json') -Encoding UTF8
        Write-D365Info "Adopted the SQL login $($s.Login) from $seed"
    }
    $seedTls = Join-Path $seed 'tls-certificate.json'
    if (-not (Test-Path (Join-Path $tlsDir 'tls.pfx')) -and (Test-Path $seedTls) -and (Get-Content $seedTls -Raw | ConvertFrom-Json).Hostname -eq $Hostname) {
        New-Item -ItemType Directory -Force -Path $tlsDir | Out-Null
        'tls.pfx', 'tls.cer', 'tls-certificate.json' | Where-Object { Test-Path (Join-Path $seed $_) } | ForEach-Object { Copy-Item (Join-Path $seed $_) (Join-Path $tlsDir $_) }
        Write-D365Info "Adopted the TLS certificate of $Hostname from $seed"
    }
}

function New-ExportedCertificate([string]$Subject, [string[]]$DnsName, [string]$PfxPath, [string]$JsonPath, [hashtable]$Extra) {
    $p = @{ Subject = $Subject; CertStoreLocation = 'Cert:\CurrentUser\My'; KeyExportPolicy = 'Exportable'; KeySpec = 'KeyExchange'
            Provider = 'Microsoft Enhanced RSA and AES Cryptographic Provider'; KeyAlgorithm = 'RSA'; KeyLength = 2048
            HashAlgorithm = 'SHA256'; NotAfter = (Get-Date).AddYears(3) }
    if ($DnsName) { $p.DnsName = $DnsName }
    $cert = New-SelfSignedCertificate @p
    try {
        $secret = New-D365Password
        Export-PfxCertificate -Cert $cert -FilePath $PfxPath -Password (ConvertTo-SecureString $secret -AsPlainText -Force) | Out-Null
        $meta = [ordered]@{ Password = $secret; Thumbprint = $cert.Thumbprint; NotAfter = $cert.NotAfter.ToString('o'); CreatedUtc = [DateTime]::UtcNow.ToString('o') }
        if ($Extra) { foreach ($k in $Extra.Keys) { $meta[$k] = $Extra[$k] } }
        $meta | ConvertTo-Json | Set-Content -LiteralPath $JsonPath -Encoding UTF8
        $cert
    } finally {
        Remove-Item -LiteralPath "Cert:\CurrentUser\My\$($cert.Thumbprint)" -DeleteKey -ErrorAction SilentlyContinue
    }
}

# --- SQL login
$sqlLoginPath = Join-Path $SecretsRoot 'sql-login.json'
if (-not (Test-Path $sqlLoginPath)) {
    $exists = & sqlcmd -S localhost -E -b -h -1 -W -Q "SET NOCOUNT ON; select count(*) from sys.server_principals where name = N'$SqlLogin'"
    if ($LASTEXITCODE -ne 0) { throw 'Cannot reach the local SQL Server with Windows authentication.' }
    if ([int]($exists | Select-Object -First 1) -gt 0) {
        throw "SQL login $SqlLogin exists but its password is not in $sqlLoginPath. Use -SeedFrom <old secrets folder> or another login name."
    }
    $secret = New-D365Password 36
    $q = "CREATE LOGIN [$SqlLogin] WITH PASSWORD=N'$($secret.Replace("'", "''"))', CHECK_POLICY=ON"
    & sqlcmd -S localhost -E -b -Q $q | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Could not create the SQL login $SqlLogin." }
    [ordered]@{ Login = $SqlLogin; Password = $secret } | ConvertTo-Json | Set-Content $sqlLoginPath -Encoding UTF8
    Write-D365Info "Created the SQL login $SqlLogin"
}

# --- AOS certificates (shared)
if (-not (Test-Path (Join-Path $SecretsRoot 'aos-config.pfx'))) {
    New-ExportedCertificate 'CN=D365FO Docker AOS configuration' $null (Join-Path $SecretsRoot 'aos-config.pfx') (Join-Path $SecretsRoot 'certificate.json') | Out-Null
    Write-D365Info 'Created the AOS configuration certificate'
}
if (-not (Test-Path (Join-Path $SecretsRoot 'aos-service.pfx'))) {
    New-ExportedCertificate 'CN=D365FO Docker AOS service' $null (Join-Path $SecretsRoot 'aos-service.pfx') (Join-Path $SecretsRoot 'service-certificate.json') | Out-Null
    Write-D365Info 'Created the WCF service certificate'
}

# --- TLS per hostname
if (-not (Test-Path (Join-Path $tlsDir 'tls.pfx'))) {
    New-Item -ItemType Directory -Force -Path $tlsDir | Out-Null
    $cert = New-ExportedCertificate "CN=$Hostname" @($Hostname) (Join-Path $tlsDir 'tls.pfx') (Join-Path $tlsDir 'tls-certificate.json') @{ Hostname = $Hostname; TrustedForCurrentUser = $true }
    [IO.File]::WriteAllBytes((Join-Path $tlsDir 'tls.cer'), $cert.Export('Cert'))
    Write-D365Info "Created the TLS certificate for $Hostname"
}
$tlsMeta = Get-Content (Join-Path $tlsDir 'tls-certificate.json') -Raw | ConvertFrom-Json
# Trusting a root certificate needs a Windows confirmation, which a background run cannot show, and it is
# the user's decision: report it and leave it to tools\Register-D365FoTls.ps1. Containers do not need it.
$tlsTrusted = [bool](Get-ChildItem Cert:\CurrentUser\Root | Where-Object Thumbprint -eq $tlsMeta.Thumbprint)
if (-not $tlsTrusted) {
    Write-D365Info "TLS certificate of $Hostname is not trusted yet; the browser will warn until you run: tools\Register-D365FoTls.ps1 -Hostname $Hostname -SecretsRoot `"$SecretsRoot`""
}
$resolves = try { [Net.Dns]::GetHostAddresses($Hostname) | Where-Object { $_.IPAddressToString -in '127.0.0.1', '::1' } } catch { $null }
if (-not $resolves) {
    Write-Warning "$Hostname does not resolve to this machine. As administrator, add '127.0.0.1 $Hostname' to C:\Windows\System32\drivers\etc\hosts."
}

# --- Instance folder
if (Test-Path -LiteralPath $Destination) { cmd /c rmdir /s /q "$Destination" }
New-Item -ItemType Directory -Force -Path $Destination | Out-Null
'certificate.json', 'aos-config.pfx', 'service-certificate.json', 'aos-service.pfx' | ForEach-Object { Copy-Item (Join-Path $SecretsRoot $_) $Destination }
'tls.pfx', 'tls.cer', 'tls-certificate.json' | ForEach-Object { Copy-Item (Join-Path $tlsDir $_) $Destination }
$login = Get-Content $sqlLoginPath -Raw | ConvertFrom-Json
[ordered]@{ Server = 'host.docker.internal,1433'; Database = $Database; Login = $login.Login; Password = $login.Password; IsolatedForExperiment = $true } |
    ConvertTo-Json | Set-Content (Join-Path $Destination 'sql.json') -Encoding UTF8
Protect-D365Path $Destination
[pscustomobject]@{ Secrets = $Destination; SqlLogin = $login.Login; TlsThumbprint = $tlsMeta.Thumbprint; TlsTrusted = $tlsTrusted; Hostname = $Hostname }
