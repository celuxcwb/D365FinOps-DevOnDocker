using System.Collections.Generic;
using System.Linq;
using D365FinOpsOnDockerTools.Infrastructure;

namespace D365FinOpsOnDockerTools.Deployment;

/// <summary>PowerShell run inside the container with docker exec. Names come from the helper's layout.</summary>
internal static class ContainerScripts
{
    private const string Prologue = @"
$ErrorActionPreference = 'Stop'
$appcmd = Join-Path $env:windir 'System32\inetsrv\appcmd.exe'
$pool = '" + ContainerLayout.AppPool + @"'
$batch = '" + ContainerLayout.BatchService + @"'
";

    /// <summary>
    /// Stops Batch and the AOS app pool, and waits until the pool's worker processes exit so the
    /// package files are no longer locked. Other pools (ProductConfiguration) are left alone.
    /// </summary>
    public const string StopAos = Prologue + @"
Stop-Service -Name $batch -Force -ErrorAction SilentlyContinue
if ((& $appcmd list apppool /name:$pool /text:state) -eq 'Started') { & $appcmd stop apppool /apppool.name:$pool | Out-Null }
$deadline = (Get-Date).AddSeconds(90)
do {
    $pids = @(& $appcmd list wp /apppool.name:$pool /text:WP.NAME | Where-Object { $_ })
    if ($pids.Count -eq 0) { break }
    Start-Sleep -Milliseconds 500
} while ((Get-Date) -lt $deadline)
foreach ($id in $pids) { Stop-Process -Id ([int]$id) -Force -ErrorAction SilentlyContinue }
$batchProcess = Get-Process -Name Batch -ErrorAction SilentlyContinue
if ($batchProcess) { $batchProcess | Stop-Process -Force }
'stopped'
";

    /// <summary>
    /// Starts the pool and asks the service manager to start Batch without waiting: Batch loads
    /// all metadata before it reports Running, which can take minutes. The health check waits.
    /// </summary>
    public const string StartAos = Prologue + @"
if ((& $appcmd list apppool /name:$pool /text:state) -ne 'Started') { & $appcmd start apppool /apppool.name:$pool | Out-Null }
$b = Get-Service -Name $batch
# Batch turned off (startup type Disabled) stays off.
if ($b.StartType -ne 'Disabled' -and $b.Status -eq 'Stopped') { & sc.exe start $batch | Out-Null }
'started'
";

    /// <summary>Batch service startup type and status, as "StartType|Status" (or "missing").</summary>
    public const string BatchState = Prologue + @"
$s = Get-Service -Name $batch -ErrorAction SilentlyContinue
if (-not $s) { 'missing' } else { '{0}|{1}' -f $s.StartType, $s.Status }
";

    /// <summary>
    /// Turns Batch on or off, the same way as the helper's tools\Set-D365FoBatch.ps1: the startup type is
    /// the switch (Disabled survives docker restart, and StartAos's sc start leaves it alone), and the
    /// health check, which ignores a disabled Batch, is refreshed from the helper's mounted copy.
    /// </summary>
    public static string SetBatch(bool enabled) => Prologue + @"
$mounted = 'C:\D365BootstrapScripts\Test-AosHealth.ps1'
if (Test-Path -LiteralPath $mounted) { Copy-Item -LiteralPath $mounted -Destination 'C:\D365Container\Test-AosHealth.ps1' -Force }
" + (enabled ? @"
Set-Service -Name $batch -StartupType Manual
if ((Get-Service -Name $batch).Status -eq 'Stopped') { & sc.exe start $batch | Out-Null }
" : @"
Set-Service -Name $batch -StartupType Disabled
Stop-Service -Name $batch -Force -ErrorAction SilentlyContinue
Get-Process -Name Batch -ErrorAction SilentlyContinue | Stop-Process -Force
") + @"
$s = Get-Service -Name $batch
'{0}|{1}' -f $s.StartType, $s.Status
";

    /// <summary>The helper's health check: services, HTTPS answer from the AOS, storage and SQL.</summary>
    public const string Health = "& '" + ContainerLayout.HealthScript + "'\nexit $LASTEXITCODE\n";

    /// <summary>
    /// Reports, per package, what PackagesLocalDirectory holds: missing, link (to LocalModelPackages),
    /// otherlink or directory. A real directory would shadow the deployed build.
    /// </summary>
    public static string InspectPackageLinks(IEnumerable<string> packages) => @"
$root = '" + ContainerLayout.PackagesRoot + @"'
$models = '" + ContainerLayout.ModelPackagesRoot + @"'
foreach ($name in @(" + List(packages) + @")) {
    $item = Get-Item -LiteralPath (Join-Path $root $name) -Force -ErrorAction SilentlyContinue
    if (-not $item) { ""$name|missing""; continue }
    if (-not $item.LinkType) { ""$name|directory""; continue }
    $target = [string]($item.Target | Select-Object -First 1)
    if ($target.TrimEnd('\') -ieq (Join-Path $models $name)) { ""$name|link"" } else { ""$name|otherlink"" }
}
";

    /// <summary>The same link the initializer creates at start, for packages added since then.</summary>
    public static string LinkPackages(IEnumerable<string> packages) => @"
$ErrorActionPreference = 'Stop'
$root = '" + ContainerLayout.PackagesRoot + @"'
$models = '" + ContainerLayout.ModelPackagesRoot + @"'
foreach ($name in @(" + List(packages) + @")) {
    New-Item -ItemType SymbolicLink -Path (Join-Path $root $name) -Target (Join-Path $models $name) | Out-Null
    ""linked $name""
}
";

    /// <summary>
    /// Publishes the web resources (AxResource) of the custom packages into WebRoot\Resources, the same
    /// way as the helper's runtime\Initialize-AosRuntime.ps1 at container start, and with the same link
    /// manifest, so the two take over each other's links:
    /// &lt;Package&gt;\&lt;Model&gt;\AxResource\ResourceContent\&lt;Type&gt;\* -> WebRoot\Resources\&lt;Type&gt;\*.
    /// The files are copied, not linked: WebRoot is a bind mount, so IIS resolves a symbolic link on the
    /// host, where the container path of the package does not exist (404, Win32 error 2). The files of
    /// the previous publication (the manifest) are removed first, so a resource or package taken away
    /// leaves nothing behind; any other existing file, a standard one, is never replaced. Prints
    /// "published|N" and one "skipped|path" per clash.
    /// </summary>
    public const string PublishCustomResources = @"
$ErrorActionPreference = 'Stop'
$webRoot = if ($env:D365_WEB_ROOT) { $env:D365_WEB_ROOT } else { 'C:\AOSService\WebRoot' }
$customPackages = '" + ContainerLayout.ModelPackagesRoot + @"'
$webResourceRoot = Join-Path $webRoot 'Resources'
$manifest = 'C:\D365Logs\custom-resource-links.txt'
if (Test-Path -LiteralPath $manifest) {
    foreach ($old in Get-Content -LiteralPath $manifest) {
        # Get-Item -Force also finds a broken symbolic link left by an older version.
        if ($old -and (Get-Item -LiteralPath $old -Force -ErrorAction SilentlyContinue)) { Remove-Item -LiteralPath $old -Force }
    }
    Remove-Item -LiteralPath $manifest -Force
}
$published = [Collections.Generic.List[string]]::new()
if (Test-Path -LiteralPath $customPackages) {
    foreach ($content in Get-ChildItem -LiteralPath $customPackages -Directory | ForEach-Object { Get-ChildItem -LiteralPath $_.FullName -Directory } |
            ForEach-Object { Join-Path $_.FullName '" + PackageLayout.ResourceContent + @"' } | Where-Object { Test-Path -LiteralPath $_ }) {
        foreach ($file in Get-ChildItem -LiteralPath $content -File -Recurse) {
            $target = Join-Path $webResourceRoot $file.FullName.Substring($content.Length).TrimStart('\')
            if (Get-Item -LiteralPath $target -Force -ErrorAction SilentlyContinue) { ""skipped|$target""; continue }
            New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
            Copy-Item -LiteralPath $file.FullName -Destination $target -Force
            $published.Add($target)
        }
    }
}
$published | Set-Content -LiteralPath $manifest -Encoding UTF8
""published|$($published.Count)""
";

    /// <summary>
    /// Runs SyncEngine.exe of the container's PackagesLocalDirectory against the instance database, like the
    /// helper's runtime\Invoke-SyncEngineInsideContainer.ps1: only an isolated D365Exp_* database, with the
    /// login the container already holds. No list: fullall. A list file (one name per line): partiallist,
    /// in batches that fit SyncEngine's command line. The AOS is stopped and started by the caller.
    /// </summary>
    public static string SyncDatabase(string? listFile, int batchCharacters, bool parallel = false) => @"
$ErrorActionPreference = 'Stop'
$secret = Get-Content -LiteralPath 'C:\D365Secrets\sql.json' -Raw | ConvertFrom-Json
if ($secret.IsolatedForExperiment -ne $true -or $secret.Database -notmatch '^D365Exp_') { throw 'Database sync is restricted to an isolated D365Exp_* database.' }
$packages = '" + ContainerLayout.PackagesRoot + @"'
$engine = Join-Path $packages 'bin\SyncEngine.exe'
if (-not (Test-Path -LiteralPath $engine)) { throw ""SyncEngine.exe not found at $engine"" }
[xml]$webConfig = Get-Content -LiteralPath 'C:\AOSService\WebRoot\web.config'
$dbServer = [string](@($webConfig.configuration.appSettings.add) | Where-Object key -eq 'DataAccess.DbServer' | Select-Object -First 1).value
if (-not $dbServer) { $dbServer = [string]$secret.Server }
$connect = ""Data Source=$dbServer;Initial Catalog=$($secret.Database);Integrated Security=False;User Id=$($secret.Login);Password=$($secret.Password);TrustServerCertificate=True;Encrypt=True""
if ($connect -match '""') { throw 'SQL connection values contain unsupported characters.' }
$secret = $null
$logs = 'C:\D365Logs\DbSync'
New-Item -ItemType Directory -Path $logs -Force | Out-Null
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$listFile = '" + (listFile ?? string.Empty).Replace("'", "''") + @"'
$batches = @()
if ($listFile) {
    if (-not (Test-Path -LiteralPath $listFile)) { throw ""The sync list $listFile is not visible in the container (is the instance logs folder mounted at C:\D365Logs?)"" }
    $current = New-Object System.Collections.Generic.List[string]
    $length = 0
    foreach ($name in (Get-Content -LiteralPath $listFile | Where-Object { $_ -match '^[A-Za-z0-9_]+$' })) {
        if ($current.Count -gt 0 -and $length + $name.Length + 1 -gt " + batchCharacters + @") { $batches += ,($current.ToArray()); $current.Clear(); $length = 0 }
        $current.Add($name); $length += $name.Length + 1
    }
    if ($current.Count -gt 0) { $batches += ,($current.ToArray()) }
    if ($batches.Count -eq 0) { throw 'The sync list is empty.' }
} else {
    $batches = @(,@())
}
$version = (Get-Item $engine).VersionInfo.FileVersion
$state = @{ Total = 0.0; Ok = $false; Views = @{} }
function Invoke-Sql([string]$query) {
    $connection = New-Object System.Data.SqlClient.SqlConnection $connect
    try {
        $connection.Open()
        $command = $connection.CreateCommand(); $command.CommandText = $query; $command.CommandTimeout = 120
        $reader = $command.ExecuteReader(); $rows = @()
        while ($reader.Read()) { $rows += ,@($reader.GetValue(0), $reader.GetValue(1)) }
        $reader.Close(); return ,$rows
    } finally { $connection.Dispose() }
}
function Get-DbNow { (Invoke-Sql 'SELECT SYSDATETIME(), 0')[0][0] }
# SyncEngine can exit 0 although views failed: a standard view that selects a field an extension adds to a table
# of a later batch ('You need to run a full sync!'). Those are checked in the database at the end.
function Invoke-SyncBatch([string[]]$names, [string]$what, [string]$file) {
    $arguments = @(""-metadatabinaries=`""$packages`"""", ""-connect=`""$connect`"""", '-fallbacktonative=False', '-verbosity=Normal')
    if ($" + (parallel ? "true" : "false") + @") { $arguments += '-enableParallelSync'; $what = ""$what (parallel)"" }
    if ($names.Count -gt 0) {
        $arguments += '-syncmode=partiallist'
        $arguments += ""-synclist=`""$($names -join ',')`""""
        $what = ""$what`: $($names.Count) object(s)""
    } else {
        $arguments += '-syncmode=fullall'
    }
    $out = Join-Path $logs ""syncengine-$stamp-$file.log""
    $err = Join-Path $logs ""syncengine-$stamp-$file.stderr.log""
    $startedDb = Get-DbNow
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $process = Start-Process -FilePath $engine -ArgumentList $arguments -WorkingDirectory (Split-Path $engine) -PassThru -Wait -NoNewWindow -RedirectStandardOutput $out -RedirectStandardError $err
    $state.Total += $clock.Elapsed.TotalSeconds
    ""SyncEngine $version, $what, exit $($process.ExitCode), $([math]::Round($clock.Elapsed.TotalMinutes, 1)) min. Log: $(Split-Path $out -Leaf)""
    $lines = @(Get-Content -LiteralPath $out -ErrorAction SilentlyContinue)
    $views = @(); $other = @()
    for ($l = 0; $l -lt $lines.Count; $l++) {
        if ($lines[$l] -notmatch 'Database execution failed: (.*)') { continue }
        $reason = $Matches[1]
        if ($l + 1 -lt $lines.Count -and $lines[$l + 1] -match '^\s*CREATE VIEW \[DBO\]\.\[(\w+)\]') { $views += $Matches[1] } else { $other += $reason }
    }
    foreach ($view in ($views | Sort-Object -Unique)) { $state.Views[$view] = $startedDb }
    if ($views.Count) { ""  $(@($views | Sort-Object -Unique).Count) view(s) failed, to be checked at the end: $((@($views | Sort-Object -Unique) | Select-Object -First 5) -join ', ')"" }
    if ($process.ExitCode -ne 0 -or $other.Count) {
        $sample = @(Get-Content -LiteralPath $err -ErrorAction SilentlyContinue | Where-Object { $_ -match 'error|exception' } | Select-Object -First 3) + @($other | Select-Object -First 3)
        ""  failed: $($sample -join ' | ')""
    }
    $state.Ok = ($process.ExitCode -eq 0 -and $other.Count -eq 0)
}
function Get-BrokenViews {
    if ($state.Views.Count -eq 0) { return ,@() }
    $names = ($state.Views.Keys | ForEach-Object { ""('$_')"" }) -join ','
    $dates = @{}
    foreach ($row in (Invoke-Sql ""SELECT n.name, v.modify_date FROM (VALUES $names) n(name) LEFT JOIN sys.views v ON v.name = n.name"")) { $dates[[string]$row[0]] = $row[1] }
    # Fixed when a later batch created the view again after it failed.
    return ,@($state.Views.Keys | Where-Object { $dates[$_] -is [DBNull] -or $dates[$_] -le $state.Views[$_] } | Sort-Object)
}
$failed = @()
for ($i = 0; $i -lt $batches.Count; $i++) {
    $what = if ($batches[$i].Count) { ""batch $($i + 1) of $($batches.Count)"" } else { 'full sync' }
    Invoke-SyncBatch $batches[$i] $what ($i + 1)
    if (-not $state.Ok) { $failed += $i }
}
# A batch can fail only because what it uses is in a later batch; those run once more at the end.
if ($failed.Count -gt 0 -and $batches.Count -gt 1) {
    ""Retrying $($failed.Count) failed batch(es) now that the other batches are synced...""
    $still = @()
    foreach ($i in $failed) {
        Invoke-SyncBatch $batches[$i] ""batch $($i + 1) of $($batches.Count) (retry)"" ""$($i + 1)retry""
        if (-not $state.Ok) { $still += $i }
    }
    $failed = $still
}
$broken = Get-BrokenViews
if ($state.Views.Count -gt 0) { ""$($state.Views.Count - $broken.Count) of $($state.Views.Count) failed view(s) were created again by a later batch."" }
if ($broken.Count -gt 0) {
    ""Syncing the $($broken.Count) view(s) still missing or out of date...""
    Invoke-SyncBatch $broken 'failed views' 'views'
    $broken = Get-BrokenViews
}
$connect = $null
if ($failed.Count -gt 0) { ""Batches still failing: $(($failed | ForEach-Object { $_ + 1 }) -join ', ').""; exit 1 }
if ($broken.Count -gt 0) { ""Views still failing: $($broken -join ', '). Run Sync Database: Full.""; exit 1 }
""Synced in $([math]::Round($state.Total / 60, 1)) min.""
";

    private static string List(IEnumerable<string> values) =>
        string.Join(",", values.Select(v => "'" + v.Replace("'", "''") + "'"));
}
