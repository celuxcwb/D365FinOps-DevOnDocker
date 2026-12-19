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

    private static string List(IEnumerable<string> values) =>
        string.Join(",", values.Select(v => "'" + v.Replace("'", "''") + "'"));
}
