using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using D365FinOpsOnDockerTools.Deployment;
using D365FinOpsOnDockerTools.Environment;
using D365FinOpsOnDockerTools.Infrastructure;

namespace D365FinOpsOnDockerTools.Build;

/// <summary>
/// Extensions &gt; Dynamics 365 &gt; Build models compiles outside the solution build, so Visual Studio raises no
/// build event for it, and it compiles in a long-lived xppcAgent process, so no process ends either. What it
/// does leave is a BuildModelResult.log in each package folder, written when the package is done. This watches
/// those logs: once no new one has appeared for a short while, every package whose log is new, reports
/// "Errors: 0", and whose assembly was written since its previous log, is recorded and deployed exactly like a
/// solution build. A solution build records its own packages, so logs written during one are left to it.
/// </summary>
internal sealed class BuildModelsWatcher : IDisposable
{
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(3);
    /// <summary>Build models compiles one package after another; wait this long after the last log.</summary>
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(20);
    /// <summary>While the UDE's own compiler keeps working the next package is still compiling; wait at most this long.</summary>
    private static readonly TimeSpan MaxWaitForCompiler = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan CatalogAge = TimeSpan.FromMinutes(1);

    private Timer? _timer;
    private int _ticking;
    private string _ude = string.Empty;
    private List<SourcePackage> _packages = new();
    private DateTime _catalogReadUtc;
    /// <summary>Last BuildModelResult.log time seen per package.</summary>
    private readonly Dictionary<string, DateTime> _seen = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Packages with a new log in the open session, with their previous log time.</summary>
    private readonly Dictionary<string, DateTime> _pending = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _firstChangeUtc;
    private DateTime _lastChangeUtc;
    private readonly Dictionary<int, TimeSpan> _cpu = new();
    private bool _otherCompilerBusy;

    public void Start() => _timer = new Timer(_ => Tick(), null, Poll, Poll);

    public void Dispose()
    {
        _timer?.Dispose();
        _timer = null;
    }

    private void Tick()
    {
        if (Interlocked.Exchange(ref _ticking, 1) == 1) return;
        try
        {
            var config = VisualStudioUde.Current(out _);
            if (config == null || config.PlatformVersion.Length == 0) return;
            var now = DateTime.UtcNow;

            if (!string.Equals(_ude, config.ConfigFileName, StringComparison.OrdinalIgnoreCase))
            {
                if (_pending.Count > 0)
                    DeploymentRunner.Notify("The D365 configuration changed during Build models; it was not recorded. Build again.");
                _ude = config.ConfigFileName;
                _packages = SourcePackageCatalog.Find(config.ModelStoreFolder).ToList();
                _catalogReadUtc = now;
                _seen.Clear();
                _pending.Clear();
                foreach (var package in _packages) _seen[package.Name] = LogTime(package); // what exists now is history
                return;
            }
            if (now - _catalogReadUtc > CatalogAge)
            {
                _packages = SourcePackageCatalog.Find(config.ModelStoreFolder).ToList();
                _catalogReadUtc = now;
                foreach (var package in _packages.Where(p => !_seen.ContainsKey(p.Name))) _seen[package.Name] = DateTime.MinValue;
            }

            foreach (var package in _packages)
            {
                var written = LogTime(package);
                if (written == DateTime.MinValue || written <= _seen[package.Name]) continue;
                if (_pending.Count == 0)
                {
                    _firstChangeUtc = now;
                    _otherCompilerBusy = false;
                }
                if (!_pending.ContainsKey(package.Name)) _pending[package.Name] = _seen[package.Name];
                _seen[package.Name] = written;
                _lastChangeUtc = now;
            }

            var (otherBusy, ownBusy) = WatchCompilers(config);
            if (otherBusy && _pending.Count > 0) _otherCompilerBusy = true;
            if (_pending.Count == 0 || now - _lastChangeUtc < Quiet) return;
            // Build models of several packages: one deploy (one AOS restart) once the last one is done.
            if (ownBusy && now - _lastChangeUtc < MaxWaitForCompiler) return;
            var pending = new Dictionary<string, DateTime>(_pending, StringComparer.OrdinalIgnoreCase);
            _pending.Clear();
            Finish(config, pending);
        }
        catch (Exception ex)
        {
            OutputLog.Write("Watching Build models: " + ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _ticking, 0);
        }
    }

    private void Finish(XppConfigInfo config, Dictionary<string, DateTime> pending)
    {
        // A solution build writes these logs too, and records its packages itself.
        if (VisualStudioBuildEventCoordinator.SolutionBuildSince(_firstChangeUtc - Quiet)) return;
        if (_otherCompilerBusy)
        {
            DeploymentRunner.Notify($"Build models of {string.Join(", ", pending.Keys)} ran while a compiler of another platform was working; " +
                                    "it was not recorded, because nothing proves which platform built what. Build again.");
            return;
        }

        var notes = new List<string>();
        var built = new List<string>();
        foreach (var entry in pending.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            // Each package on its own: this build of it started after its previous result log.
            var name = entry.Key;
            var previousLog = entry.Value;
            var recorded = VisualStudioBuildRecorder.Record(config, previousLog, rebuildAll: false, notes,
                p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) && Succeeded(p, previousLog, notes));
            built.AddRange(recorded);
            if (recorded.Count == 0 && !notes.Any(n => n.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase) || n.StartsWith("The UDE's compiler", StringComparison.Ordinal)))
                notes.Add($"{name}: Build models finished, but its assembly was not written by it; it was not recorded.");
        }
        notes.Distinct().ToList().ForEach(DeploymentRunner.Notify);
        VisualStudioBuildEventCoordinator.Recorded(config, built, " (Build models)");
    }

    /// <summary>The package's new result log reports no errors, and its assembly was written after the previous log.</summary>
    private static bool Succeeded(SourcePackage package, DateTime previousLogUtc, List<string> notes)
    {
        var log = LogPath(package);
        var assembly = BuildWorkspace.AssemblyIn(package.SourcePath, package.Name);
        var assemblyUtc = File.Exists(assembly) ? File.GetLastWriteTimeUtc(assembly) : DateTime.MinValue;
        if (assemblyUtc <= previousLogUtc || assemblyUtc > File.GetLastWriteTimeUtc(log))
        {
            notes.Add($"{package.Name}: Build models finished, but its assembly was not written by it; it was not recorded.");
            return false;
        }

        var errors = ReadTail(log, 20).Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("Errors:", StringComparison.OrdinalIgnoreCase));
        if (errors != null && errors.Substring("Errors:".Length).Trim() == "0") return true;
        notes.Add($"{package.Name}: Build models reported {(errors ?? "no result line").ToLowerInvariant()}; it was not deployed.");
        return false;
    }

    private static string LogPath(SourcePackage package) => Path.Combine(package.SourcePath, "BuildModelResult.log");

    private static DateTime LogTime(SourcePackage package)
    {
        var log = LogPath(package);
        return File.Exists(log) ? File.GetLastWriteTimeUtc(log) : DateTime.MinValue;
    }

    private static List<string> ReadTail(string file, int lines)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        var tail = new Queue<string>(lines);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            if (tail.Count == lines) tail.Dequeue();
            tail.Enqueue(line);
        }
        return tail.ToList();
    }

    /// <summary>
    /// Whether compiler processes (xppc, xppcAgent) of another platform, and of the UDE's platform, used CPU
    /// since the previous poll. Agents stay alive between builds, so being there proves nothing; working does.
    /// One whose version cannot be read counts as another platform's.
    /// </summary>
    private (bool Other, bool Own) WatchCompilers(XppConfigInfo config)
    {
        var busy = false;
        var own = false;
        var alive = new HashSet<int>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (!process.ProcessName.StartsWith("xppc", StringComparison.OrdinalIgnoreCase) || process.HasExited) continue;
                    alive.Add(process.Id);
                    var cpu = process.TotalProcessorTime;
                    var worked = !_cpu.TryGetValue(process.Id, out var before) || cpu - before > TimeSpan.FromMilliseconds(200);
                    _cpu[process.Id] = cpu;
                    if (!worked) continue;
                    string version;
                    try { version = process.MainModule?.FileVersionInfo.FileVersion ?? string.Empty; }
                    catch (System.ComponentModel.Win32Exception) { version = string.Empty; }
                    if (string.Equals(version, config.PlatformVersion, StringComparison.OrdinalIgnoreCase)) own = true;
                    else busy = true;
                }
                catch (Exception ex) when (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception)
                {
                    // exited meanwhile, or not ours to read
                }
            }
        }
        foreach (var id in _cpu.Keys.Where(id => !alive.Contains(id)).ToList()) _cpu.Remove(id);
        return (busy, own);
    }
}
