[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Destination,
    [string]$Manifest = (Join-Path $PSScriptRoot 'prerequisites.json')
)
# Downloads the redistributable prerequisites for the generic base image from their
# official sources, verifies them and writes prerequisites.lock.json.
# No Dynamics 365 binaries are involved.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

if ((Test-Path -LiteralPath $Destination) -and (Get-ChildItem -LiteralPath $Destination -Force | Select-Object -First 1)) {
    throw "Destination must be empty: $Destination"
}
New-Item -ItemType Directory -Force -Path $Destination | Out-Null
$spec = Get-Content -LiteralPath $Manifest -Raw | ConvertFrom-Json

function Get-MsiProperty([string]$Path, [string]$Name) {
    $installer = New-Object -ComObject WindowsInstaller.Installer
    $db = $installer.GetType().InvokeMember('OpenDatabase', 'InvokeMethod', $null, $installer, @($Path, 0))
    $view = $db.GetType().InvokeMember('OpenView', 'InvokeMethod', $null, $db, @("SELECT Value FROM Property WHERE Property='$Name'"))
    $view.GetType().InvokeMember('Execute', 'InvokeMethod', $null, $view, $null) | Out-Null
    $record = $view.GetType().InvokeMember('Fetch', 'InvokeMethod', $null, $view, $null)
    $value = $record.GetType().InvokeMember('StringData', 'GetProperty', $null, $record, 1)
    [Runtime.InteropServices.Marshal]::ReleaseComObject($view) | Out-Null
    [Runtime.InteropServices.Marshal]::ReleaseComObject($db) | Out-Null
    return $value
}

$lock = [ordered]@{ schema = 1; createdUtc = [DateTime]::UtcNow.ToString('o'); baseImage = $spec.baseImage; items = @(); npm = $spec.npm }
foreach ($item in $spec.items) {
    $path = Join-Path $Destination $item.name
    Write-Host "Downloading $($item.name) from $($item.url)"
    Invoke-WebRequest -Uri $item.url -OutFile $path -UseBasicParsing
    $hash = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
    $entry = [ordered]@{ name = $item.name; url = $item.url; sha256 = $hash; bytes = (Get-Item $path).Length }

    if ($item.verify.authenticodeSubject) {
        $sig = Get-AuthenticodeSignature -LiteralPath $path
        if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch [regex]::Escape($item.verify.authenticodeSubject)) {
            throw "Signature check failed for $($item.name): $($sig.Status) $($sig.SignerCertificate.Subject)"
        }
        $entry.signer = ($sig.SignerCertificate.Subject -split ',')[0]
    }
    if ($item.verify.productNameContains) {
        $vi = (Get-Item $path).VersionInfo
        if ($vi.ProductName -notmatch [regex]::Escape($item.verify.productNameContains)) { throw "Unexpected product for $($item.name): $($vi.ProductName)" }
        $entry.version = $vi.FileVersion
    }
    if ($item.verify.msiProductName) {
        $pn = Get-MsiProperty $path 'ProductName'; $pv = Get-MsiProperty $path 'ProductVersion'
        if ($pn -ne $item.verify.msiProductName -or -not $pv.StartsWith($item.verify.msiVersionPrefix)) { throw "Unexpected MSI for $($item.name): $pn $pv" }
        $entry.version = $pv
    }
    if ($item.verify.sha256From) {
        $sums = (Invoke-WebRequest -Uri $item.verify.sha256From -UseBasicParsing).Content
        $expected = ($sums -split "`n" | Where-Object { $_ -match "\s$([regex]::Escape($item.name))\s*$" } | Select-Object -First 1) -split '\s+' | Select-Object -First 1
        if (-not $expected -or $expected.ToUpperInvariant() -ne $hash) { throw "SHA256 mismatch for $($item.name)" }
        $entry.verifiedAgainst = $item.verify.sha256From
    }
    $lock.items += $entry
    Write-Host ("  OK {0} {1}" -f $entry.version, $hash.Substring(0, 16))
}
$lock | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $Destination 'prerequisites.lock.json') -Encoding UTF8
Get-Content -LiteralPath (Join-Path $Destination 'prerequisites.lock.json')
