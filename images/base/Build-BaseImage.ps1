[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Tag,
    [string]$WorkRoot = (Join-Path $(if ($env:D365FO_ROOT) { $env:D365FO_ROOT } else { 'C:\D365Finops' }) "Build\base-$(Get-Date -Format yyyyMMdd-HHmmss)")
)
# Builds the generic base image from the recipe, from scratch:
#   1. Get-BasePrerequisites.ps1 downloads VC++, ODBC 17 and Node from their official sources and verifies them.
#   2. Azurite is resolved from npm on the host with the downloaded Node (package-lock.json kept) and zipped.
#   3. docker build runs with --network none: everything it installs is in the verified build context.
# Contains no Dynamics 365 binaries.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$context = Join-Path $WorkRoot 'context'
$downloads = Join-Path $context 'downloads'
New-Item -ItemType Directory -Force -Path $context | Out-Null

& (Join-Path $PSScriptRoot 'Get-BasePrerequisites.ps1') -Destination $downloads | Out-Null
$lockPath = Join-Path $downloads 'prerequisites.lock.json'
$lock = Get-Content $lockPath -Raw | ConvertFrom-Json
$spec = Get-Content (Join-Path $PSScriptRoot 'prerequisites.json') -Raw | ConvertFrom-Json

# Azurite from npm, resolved with the verified Node.
$nodeZip = Get-ChildItem $downloads -Filter 'node-v*-win-x64.zip' | Select-Object -First 1
$hostNode = Join-Path $WorkRoot 'host-node'
Expand-Archive $nodeZip.FullName -DestinationPath $hostNode
$nodeDir = Join-Path $hostNode $nodeZip.BaseName
$npm = Join-Path $nodeDir 'npm.cmd'
foreach ($pkg in $spec.npm) {
    $stage = Join-Path $WorkRoot "npm-$($pkg.package)"
    New-Item -ItemType Directory -Force -Path $stage | Out-Null
    @{ name = "d365fo-$($pkg.package)"; private = $true; version = '1.0.0' } | ConvertTo-Json | Set-Content (Join-Path $stage 'package.json') -Encoding ASCII
    $env:Path = "$nodeDir;$env:Path"
    Push-Location $stage
    try {
        & $npm install "$($pkg.package)@$($pkg.version)" --save-exact --no-fund --no-audit --loglevel=error | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "npm install $($pkg.package)@$($pkg.version) failed" }
    } finally { Pop-Location }
    $zip = Join-Path $downloads "$($pkg.package)-npm.zip"
    & tar.exe -a -c -f $zip -C $stage package.json package-lock.json node_modules
    if ($LASTEXITCODE -ne 0) { throw "tar failed for $($pkg.package)" }
    $lock.items += [pscustomobject][ordered]@{
        name = Split-Path $zip -Leaf; url = "npm:$($pkg.package)@$($pkg.version) (resolved on host with package-lock.json)"
        sha256 = (Get-FileHash $zip).Hash; bytes = (Get-Item $zip).Length; version = $pkg.version
        packageLockSha256 = (Get-FileHash (Join-Path $stage 'package-lock.json')).Hash
    }
}
$lock | ConvertTo-Json -Depth 5 | Set-Content $lockPath -Encoding UTF8

Copy-Item (Join-Path $PSScriptRoot 'Dockerfile'), (Join-Path $PSScriptRoot 'Install-BasePrerequisites.ps1') $context
$recipe = (Get-FileHash -InputStream ([IO.MemoryStream]::new([Text.Encoding]::UTF8.GetBytes(
    ((Get-ChildItem $PSScriptRoot -File | Sort-Object Name | ForEach-Object { (Get-FileHash $_.FullName).Hash }) -join '')))) ).Hash
& docker build --network none --isolation process -t $Tag --build-arg "RECIPE_SHA256=$recipe" $context
if ($LASTEXITCODE -ne 0) { throw "docker build failed for $Tag" }
"Built $Tag (recipe $($recipe.Substring(0, 12))) from $context"
