$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = 'C:\D365Prerequisites'
$lock = Get-Content (Join-Path $root 'prerequisites.lock.json') -Raw | ConvertFrom-Json

foreach ($i in $lock.items) {
    if (-not (Test-Path (Join-Path $root $i.name))) { throw "Missing prerequisite: $($i.name)" }
    if ((Get-FileHash (Join-Path $root $i.name) -Algorithm SHA256).Hash -ne $i.sha256) { throw "Hash mismatch: $($i.name)" }
}

foreach ($f in 'vc_redist.x64.exe', 'vc_redist.x86.exe') {
    $p = Start-Process (Join-Path $root $f) -ArgumentList '/install', '/quiet', '/norestart' -Wait -PassThru
    if ($p.ExitCode -notin 0, 1638, 3010) { throw "$f failed: $($p.ExitCode)" }
    Write-Output "$f exit=$($p.ExitCode)"
}

$msi = Join-Path $root 'msodbcsql17.msi'
$p = Start-Process msiexec.exe -ArgumentList '/i', "`"$msi`"", 'IACCEPTMSODBCSQLLICENSETERMS=YES', 'ADDLOCAL=ALL', '/qn', '/norestart' -Wait -PassThru
if ($p.ExitCode -notin 0, 1638, 3010) { throw "ODBC failed: $($p.ExitCode)" }
if (-not (Test-Path 'HKLM:\SOFTWARE\ODBC\ODBCINST.INI\ODBC Driver 17 for SQL Server')) { throw 'ODBC Driver 17 not registered' }
Write-Output "ODBC 17 exit=$($p.ExitCode)"

$node = Get-ChildItem $root -Filter 'node-v*-win-x64.zip' | Select-Object -First 1
Expand-Archive $node.FullName -DestinationPath C:\D365Tools
Rename-Item (Join-Path C:\D365Tools $node.BaseName) 'node'
# Azurite is resolved on the host (npm + package-lock.json integrity) and shipped as one zip,
# so the build needs no network access and the build context stays small.
$azuriteZip = Join-Path $root 'azurite-npm.zip'
if (-not (Test-Path $azuriteZip)) { throw 'Pre-resolved Azurite (azurite-npm.zip) is missing.' }
Expand-Archive $azuriteZip -DestinationPath C:\D365Tools\azurite
if (-not (Test-Path 'C:\D365Tools\azurite\package-lock.json')) { throw 'Azurite package-lock.json missing.' }
$script = 'C:\D365Tools\azurite\node_modules\azurite\dist\src\azurite.js'
if (-not (Test-Path $script)) { throw "Azurite entry point not found: $script" }
$v = & C:\D365Tools\node\node.exe $script --version
Write-Output "Node $(& C:\D365Tools\node\node.exe --version) / Azurite $v"

# Process isolation shares the host kernel: a host hotpatch for inetsrv\gzip.dll makes the
# container copy fail to load (STATUS_INVALID_IMAGE_HASH -> HTTP 500.19 / Win32 577).
# Compression is useless on a local dev box, so the gzip scheme is removed.
$appCmd = 'C:\Windows\System32\inetsrv\appcmd.exe'
& $appCmd set config -section:system.webServer/httpCompression "/-[name='gzip']" /commit:apphost | Out-Null
& $appCmd set config -section:system.webServer/urlCompression /doStaticCompression:false /doDynamicCompression:false /commit:apphost | Out-Null
Write-Output 'IIS gzip scheme removed'

Copy-Item (Join-Path $root 'prerequisites.lock.json') C:\D365Container\prerequisites.lock.json
Remove-Item $root -Recurse -Force
