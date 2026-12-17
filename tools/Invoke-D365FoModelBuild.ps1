[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Module,
    # Folder that holds <Module>\Descriptor (the UDE ModelStoreFolder). Only read.
    [Parameter(Mandatory)][string]$SourceRoot,
    # UDE PackagesLocalDirectory of the target build (compiler + reference packages).
    [Parameter(Mandatory)][string]$UdePackages,
    [Parameter(Mandatory)][string]$Platform,
    # Build root for this application build, e.g. C:\D365Finops\Build\10.0.2790.127
    [Parameter(Mandatory)][string]$BuildRoot
)
# Compiles one custom module against the UDE packages of the same build, from a fresh copy of its source.
# Output: <BuildRoot>\pld\<Module> with build-manifest.json. The source folder is never written.
$ErrorActionPreference = 'Stop'
$stage = Join-Path $BuildRoot 'pld'
$logs = Join-Path $BuildRoot 'logs'
$xppc = Join-Path $UdePackages 'bin\xppc.exe'
$labelc = Join-Path $UdePackages 'bin\LabelC.exe'
$ver = (Get-Item $xppc).VersionInfo.FileVersion.Trim()
if ($ver -ne $Platform) { throw "xppc $ver does not match the platform $Platform." }
New-Item -ItemType Directory -Force $stage, $logs | Out-Null

# 1. Junctions to every reference package (no copy); custom modules stay real folders.
$customNames = @(Get-ChildItem -LiteralPath $SourceRoot -Directory | Where-Object { Test-Path (Join-Path $_.FullName 'Descriptor') } | ForEach-Object Name)
foreach ($pkg in Get-ChildItem -LiteralPath $UdePackages -Directory) {
    if ($customNames -contains $pkg.Name) { continue }
    $link = Join-Path $stage $pkg.Name
    if (-not (Test-Path -LiteralPath $link)) {
        cmd /c mklink /J "$link" "$($pkg.FullName)" | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "mklink /J failed: $($pkg.Name)" }
    }
}
# Already built custom dependencies of this build are visible to the compiler as they are.

# 2. Fresh source copy (Descriptor + model folders).
$src = Join-Path $SourceRoot $Module
$dst = Join-Path $stage $Module
if (Test-Path -LiteralPath $dst) { cmd /c rmdir /s /q "$dst" }
$bin = Join-Path $dst 'bin'
New-Item -ItemType Directory -Force $bin | Out-Null
robocopy (Join-Path $src 'Descriptor') (Join-Path $dst 'Descriptor') /E /NFL /NDL /NJH /NJS /NP /R:1 /W:1 | Out-Null
if ($LASTEXITCODE -ge 8) { throw 'robocopy Descriptor failed' }
$models = foreach ($d in Get-ChildItem (Join-Path $src 'Descriptor') -Filter *.xml) { ([xml](Get-Content -LiteralPath $d.FullName)).AxModelInfo.Name }
foreach ($m in $models) {
    robocopy (Join-Path $src $m) (Join-Path $dst $m) /E /NFL /NDL /NJH /NJS /NP /R:1 /W:1 | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy model $m failed" }
}
$global:LASTEXITCODE = 0

# 3. Referenced .NET assemblies: AxReference entries found in the source bin, plus their own dependencies that
#    exist there and are not provided by the platform bin. No fixed list.
$srcBin = Join-Path $src 'bin'
$udeBin = Join-Path $UdePackages 'bin'
$queue = [Collections.Generic.Queue[string]]::new()
foreach ($m in $models) {
    foreach ($r in Get-ChildItem (Join-Path $src "$m\AxReference") -Filter *.xml -File -ErrorAction SilentlyContinue) { $queue.Enqueue($r.BaseName) }
}
$picked = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
while ($queue.Count -gt 0) {
    $name = $queue.Dequeue()
    $file = Join-Path $srcBin "$name.dll"
    if ($picked.Contains($name) -or -not (Test-Path -LiteralPath $file) -or (Test-Path -LiteralPath (Join-Path $udeBin "$name.dll"))) { continue }
    [void]$picked.Add($name)
    Copy-Item -LiteralPath $file -Destination $bin
    if (Test-Path -LiteralPath "$file.config") { Copy-Item -LiteralPath "$file.config" -Destination $bin }
    # Read references in a child process: a reflection-only load keeps the file locked until the process exits.
    $copied = (Join-Path $bin "$name.dll").Replace("'", "''")
    $refs = & powershell.exe -NoProfile -NonInteractive -Command "try { [Reflection.Assembly]::ReflectionOnlyLoadFrom('$copied').GetReferencedAssemblies() | ForEach-Object Name } catch { }"
    foreach ($ref in @($refs)) { if ($ref) { $queue.Enqueue($ref) } }
}

# 4. Compile + labels.
$sw = [Diagnostics.Stopwatch]::StartNew()
& $xppc "-metadata=$stage" "-compilermetadata=$stage" "-modelmodule=$Module" `
    "-output=$bin" "-referenceFolder=$stage" "-refPath=$bin" "-appBase=$udeBin" `
    "-log=$(Join-Path $logs "$Module.xppc.log")" "-xmlLog=$(Join-Path $logs "$Module.xppc.xml")" '-verbose' |
    Out-File (Join-Path $logs "$Module.xppc.stdout.txt") -Encoding UTF8
$xppcExit = $LASTEXITCODE
$compileSeconds = [int]$sw.Elapsed.TotalSeconds
$errors = @(Select-String -LiteralPath (Join-Path $logs "$Module.xppc.log") -Pattern '^\s*Errors:\s*(\d+)' -ErrorAction SilentlyContinue | Select-Object -Last 1 | ForEach-Object { [int]$_.Matches[0].Groups[1].Value })
& $labelc "-metadata=$stage" "-modelmodule=$Module" "-output=$(Join-Path $dst 'Resources')" `
    "-outlog=$(Join-Path $logs "$Module.labelc.log")" "-errlog=$(Join-Path $logs "$Module.labelc.err")" |
    Out-File (Join-Path $logs "$Module.labelc.stdout.txt") -Encoding UTF8
$labelExit = $LASTEXITCODE
$dll = Join-Path $bin "Dynamics.AX.$Module.dll"
if ($xppcExit -ne 0 -or -not (Test-Path $dll)) { throw "xppc failed for $Module (exit $xppcExit); see $logs\$Module.xppc.log" }
if ($labelExit -ne 0) { throw "LabelC failed for $Module (exit $labelExit)" }

$result = [ordered]@{
    module = $Module; platform = $ver; source = $src; references = @($picked); compileSeconds = $compileSeconds
    errors = $(if ($errors) { $errors[0] } else { 0 }); dllSha256 = (Get-FileHash $dll).Hash; builtUtc = [DateTime]::UtcNow.ToString('o')
}
$result | ConvertTo-Json | Set-Content (Join-Path $dst 'build-manifest.json') -Encoding UTF8
[pscustomobject]$result | Add-Member -NotePropertyName Package -NotePropertyValue $dst -PassThru
