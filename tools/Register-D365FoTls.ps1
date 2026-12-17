[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Hostname,
    [string]$SecretsRoot = (Join-Path $(if ($env:D365FO_ROOT) { $env:D365FO_ROOT } else { 'C:\D365Finops' }) 'Secrets')
)
# Trusts the self-signed TLS certificate of <hostname> for the current user only (CurrentUser\Root), so the
# browser opens https://<hostname>:<port>/ without a warning. Run it in an interactive session: Windows shows
# a confirmation. No administrator rights. To undo: Remove-Item Cert:\CurrentUser\Root\<thumbprint>
$ErrorActionPreference = 'Stop'
$tlsDir = Join-Path $SecretsRoot "tls\$Hostname"
$meta = Get-Content (Join-Path $tlsDir 'tls-certificate.json') -Raw | ConvertFrom-Json
if (Get-ChildItem Cert:\CurrentUser\Root | Where-Object Thumbprint -eq $meta.Thumbprint) {
    Write-Host "Already trusted: $Hostname ($($meta.Thumbprint))"
} else {
    Import-Certificate -FilePath (Join-Path $tlsDir 'tls.cer') -CertStoreLocation Cert:\CurrentUser\Root | Out-Null
    Write-Host "Trusted for the current user: $Hostname ($($meta.Thumbprint))"
}
$resolves = try { [Net.Dns]::GetHostAddresses($Hostname) | Where-Object { $_.IPAddressToString -in '127.0.0.1', '::1' } } catch { $null }
if (-not $resolves) { Write-Warning "As administrator, add '127.0.0.1 $Hostname' to C:\Windows\System32\drivers\etc\hosts." }
