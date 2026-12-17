[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Source,
    [Parameter(Mandatory)][string]$Destination,
    # Top-level module folders to include; 'bin' is always included.
    [Parameter(Mandatory)][string[]]$AllowModules
)
# Hard-link snapshot of a PackagesLocalDirectory (no data copied, same volume required).
# Junctions/symlinks are skipped: they do not resolve inside a container.
$ErrorActionPreference = 'Stop'
if (-not ('D365Fo.Snapshot.HardLinker' -as [type])) {
Add-Type -TypeDefinition @'
using System; using System.IO; using System.Linq; using System.Threading; using System.Threading.Tasks;
using System.Runtime.InteropServices; using System.Collections.Generic;
namespace D365Fo.Snapshot {
public static class HardLinker {
  [DllImport("kernel32.dll", SetLastError=true, CharSet=CharSet.Unicode)]
  static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr sa);
  [DllImport("kernel32.dll", SetLastError=true, CharSet=CharSet.Unicode, EntryPoint="CreateDirectoryW")] static extern bool CreateDirectoryW(string p, IntPtr sa);
  static bool IsReparse(string p) { return (File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0; }
  public static long[] Run(string src, string dst, string[] modules) {
    long dirs = 0, files = 0, skipped = 0; var errors = new List<string>();
    var roots = new List<string>();
    foreach (var m in modules.Concat(new[]{"bin"}).Distinct(StringComparer.OrdinalIgnoreCase)) {
      var p = Path.Combine(src, m);
      if (!Directory.Exists(p)) { continue; }
      if (IsReparse(p)) { skipped++; continue; }
      roots.Add(p);
    }
    var allDirs = new List<string>();
    foreach (var r in roots) {
      var stack = new Stack<string>(); stack.Push(r);
      while (stack.Count > 0) {
        var d = stack.Pop(); allDirs.Add(d);
        foreach (var c in Directory.EnumerateDirectories(d)) { if (IsReparse(c)) { skipped++; continue; } stack.Push(c); }
      }
    }
    CreateDirectoryW(@"\\?\" + dst, IntPtr.Zero);
    foreach (var d in allDirs) { var t = dst + d.Substring(src.Length); if (!CreateDirectoryW(@"\\?\" + t, IntPtr.Zero) && Marshal.GetLastWin32Error() != 183) { throw new Exception("mkdir " + Marshal.GetLastWin32Error() + " " + t); } dirs++; }
    Parallel.ForEach(allDirs, new ParallelOptions { MaxDegreeOfParallelism = 16 }, d => {
      foreach (var f in Directory.EnumerateFiles(d)) {
        if (!CreateHardLink(@"\\?\" + dst + f.Substring(src.Length), @"\\?\" + f, IntPtr.Zero)) {
          lock (errors) { errors.Add(Marshal.GetLastWin32Error() + " " + f); }
        } else { Interlocked.Increment(ref files); }
      }
    });
    if (errors.Count > 0) { throw new Exception(errors.Count + " failures; first: " + errors[0]); }
    return new long[] { dirs, files, skipped };
  }
}}
'@
}
if (Test-Path -LiteralPath $Destination) { throw "Destination exists: $Destination" }
$src = (Resolve-Path -LiteralPath $Source).Path.TrimEnd('\')
$sw = [Diagnostics.Stopwatch]::StartNew()
$r = [D365Fo.Snapshot.HardLinker]::Run($src, $Destination.TrimEnd('\'), $AllowModules)
[pscustomobject]@{ Directories = $r[0]; HardLinks = $r[1]; SkippedReparsePoints = $r[2]; Seconds = [int]$sw.Elapsed.TotalSeconds }
