using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using D365FinOpsOnDockerTools.Environment;
using D365FinOpsOnDockerTools.Infrastructure;

namespace D365FinOpsOnDockerTools.Build;

/// <summary>
/// Compiles custom packages with the UDE's own xppc without Visual Studio (for example for a
/// package that is not in the open solution, or from the tray). It copies the sources into the
/// version's build workspace, refuses any xppc that is not the UDE's platform build, and records
/// the result. The everyday path is a Visual Studio build, recorded by <see cref="VisualStudioBuildRecorder"/>.
/// </summary>
internal sealed class VerifiedModelCompiler
{
    private static readonly TimeSpan CompileTimeout = TimeSpan.FromMinutes(45);

    /// <param name="force">Compile even packages whose sources did not change since their last verified build.</param>
    public async Task<bool> CompileAsync(XppConfigInfo config, IReadOnlyCollection<string> selected, Action<string> log, CancellationToken cancellationToken, bool force = false)
    {
        var platform = config.PlatformVersion;
        var xppc = config.XppcPath;
        var labelc = Path.Combine(config.PackagesBinPath, "LabelC.exe");
        if (!File.Exists(xppc) || !File.Exists(labelc))
        {
            log($"Error: xppc.exe or LabelC.exe was not found in {config.PackagesBinPath}.");
            return false;
        }
        var xppcVersion = FileVersionInfo.GetVersionInfo(xppc).FileVersion ?? string.Empty;
        if (platform.Length == 0 || !string.Equals(xppcVersion, platform, StringComparison.OrdinalIgnoreCase))
        {
            log($"Error: xppc {xppcVersion} does not match the UDE platform {Value(platform)}. Refusing to compile.");
            return false;
        }

        var sources = SourcePackageCatalog.Find(config.ModelStoreFolder);
        var order = OrderForBuild(sources, selected, out var orderError);
        if (order == null)
        {
            log("Error: " + orderError);
            return false;
        }

        var workspace = new BuildWorkspace(config);
        log($"Compiling {string.Join(", ", order.Select(p => p.Name))} with xppc {xppcVersion} in {workspace.RootPath}");
        var linkError = await LinkStandardPackagesAsync(config, workspace, sources, log, cancellationToken).ConfigureAwait(false);
        if (linkError != null)
        {
            log("Error: " + linkError);
            return false;
        }
        Directory.CreateDirectory(workspace.LogsPath);
        var rebuilt = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var package in order)
        {
            var clock = Stopwatch.StartNew();
            var existing = workspace.FindVerifiedBuild(package.Name, xppcVersion, out _, BuildSources.VerifiedCompiler);
            if (!force && existing != null && existing.SourceStamp == SourceStamp(package) && !AnyReferenceRebuilt(package, order, rebuilt))
            {
                log($"{package.Name}: up to date (verified build {existing.BuiltUtc}), skipped.");
                continue;
            }
            rebuilt.Add(package.Name);
            var target = Path.Combine(workspace.PackagesPath, package.Name);

            // A true full build: no module, metadata or label left from an earlier compile can
            // shadow or outlive the current sources (incremental builds leave per-object modules).
            foreach (var output in new[] { "bin", "XppMetadata", "Resources" })
            {
                var folder = Path.Combine(target, output);
                if (Directory.Exists(folder)) Directory.Delete(folder, true);
            }
            log($"{package.Name}: copying sources...");
            foreach (var folder in new[] { "Descriptor" }.Concat(package.Models))
            {
                var source = Path.Combine(package.SourcePath, folder);
                if (!Directory.Exists(source)) continue;
                var error = await Robocopy.MirrorAsync(source, Path.Combine(target, folder), cancellationToken).ConfigureAwait(false);
                if (error != null) { log("Error: " + error); return false; }
            }

            var bin = Path.Combine(target, "bin");
            Directory.CreateDirectory(bin);
            var thirdParty = ThirdPartyAssemblies.Resolve(package, config.PackagesBinPath);
            foreach (var file in thirdParty)
                CopyIfChanged(Path.Combine(package.SourcePath, "bin", file), Path.Combine(bin, file));
            if (thirdParty.Count > 0)
                log($"{package.Name}: third-party assemblies: {string.Join(", ", thirdParty)}");

            log($"{package.Name}: running xppc...");
            var xppcLog = Path.Combine(workspace.LogsPath, package.Name + ".xppc.log");
            var xppcXml = Path.Combine(workspace.LogsPath, package.Name + ".xppc.xml");
            File.Delete(xppcXml);
            var compile = await ProcessRunner.RunAsync(xppc, string.Join(" ",
                Arg("-metadata=", workspace.PackagesPath),
                Arg("-compilermetadata=", workspace.PackagesPath),
                Arg("-modelmodule=", package.Name),
                Arg("-output=", bin),
                Arg("-referenceFolder=", workspace.PackagesPath),
                Arg("-refPath=", bin),
                Arg("-appBase=", config.PackagesBinPath),
                Arg("-log=", xppcLog),
                Arg("-xmlLog=", xppcXml),
                "-verbose"), CompileTimeout, cancellationToken).ConfigureAwait(false);
            File.WriteAllText(Path.Combine(workspace.LogsPath, package.Name + ".xppc.stdout.txt"), compile.StandardOutput + System.Environment.NewLine + compile.StandardError);

            var (errors, warnings) = CountDiagnostics(xppcXml);
            var assembly = workspace.AssemblyPath(package.Name);
            if (!compile.Succeeded || errors > 0 || !File.Exists(assembly))
            {
                log($"Error: {package.Name} failed to compile (exit {compile.ExitCode}, {errors} error(s)). Log: {xppcLog}");
                return false;
            }

            log($"{package.Name}: running LabelC...");
            var labels = await ProcessRunner.RunAsync(labelc, string.Join(" ",
                Arg("-metadata=", workspace.PackagesPath),
                Arg("-modelmodule=", package.Name),
                Arg("-output=", Path.Combine(target, "Resources")),
                Arg("-outlog=", Path.Combine(workspace.LogsPath, package.Name + ".labelc.log")),
                Arg("-errlog=", Path.Combine(workspace.LogsPath, package.Name + ".labelc.err"))), CompileTimeout, cancellationToken).ConfigureAwait(false);
            if (!labels.Succeeded)
            {
                log($"Error: LabelC failed for {package.Name} ({labels.Describe()}).");
                return false;
            }

            var manifest = workspace.LoadManifest();
            manifest.Upsert(new PackageBuildRecord
            {
                Name = package.Name,
                Xppc = xppcVersion,
                Application = config.ApplicationVersion,
                SourceStamp = SourceStamp(package),
                AssemblySha256 = BuildWorkspace.Sha256(assembly),
                Errors = errors,
                Warnings = warnings,
                BuiltUtc = DateTime.UtcNow.ToString("o"),
                ThirdPartyAssemblies = thirdParty.ToList(),
                Source = BuildSources.VerifiedCompiler,
                UdeConfig = config.ConfigFileName
            });
            workspace.SaveManifest(manifest);
            log($"{package.Name}: compiled in {clock.Elapsed.TotalSeconds:0} s, {warnings} warning(s).");
        }
        return true;
    }

    /// <summary>A package must be rebuilt when a custom package it references was rebuilt in this run.</summary>
    private static bool AnyReferenceRebuilt(SourcePackage package, IReadOnlyList<SourcePackage> order, HashSet<string> rebuilt) =>
        package.References.Any(rebuilt.Contains);

    /// <summary>
    /// Orders the selected packages so references compile first. A reference to another custom
    /// package must be selected too, unless the workspace already has a verified build of it.
    /// </summary>
    private static List<SourcePackage>? OrderForBuild(IReadOnlyList<SourcePackage> sources, IReadOnlyCollection<string> selected, out string error)
    {
        var byName = sources.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        var missing = selected.Where(s => !byName.ContainsKey(s)).ToList();
        if (selected.Count == 0) { error = "no packages are selected."; return null; }
        if (missing.Count > 0) { error = "no sources found for: " + string.Join(", ", missing); return null; }

        var chosen = new HashSet<string>(selected, StringComparer.OrdinalIgnoreCase);
        foreach (var name in chosen)
        {
            var customReferences = byName[name].References.Where(r => byName.ContainsKey(r) && !chosen.Contains(r)).ToList();
            if (customReferences.Count > 0)
            {
                error = $"{name} references custom package(s) {string.Join(", ", customReferences)}; select them too.";
                return null;
            }
        }

        var ordered = new List<SourcePackage>();
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? cycle = null;
        void Visit(string name)
        {
            if (done.Contains(name) || cycle != null) return;
            if (!visiting.Add(name)) { cycle = name; return; }
            foreach (var reference in byName[name].References.Where(chosen.Contains)) Visit(reference);
            visiting.Remove(name);
            done.Add(name);
            ordered.Add(byName[name]);
        }
        foreach (var name in chosen.OrderBy(n => n, StringComparer.OrdinalIgnoreCase)) Visit(name);

        error = cycle == null ? string.Empty : "circular package references involving " + cycle;
        return cycle == null ? ordered : null;
    }

    /// <summary>
    /// Makes pld\ a PackagesLocalDirectory view: a junction per standard UDE package (junctions need
    /// no administrator rights). UDE entries that are themselves junctions, and custom packages, are skipped.
    /// </summary>
    private static async Task<string?> LinkStandardPackagesAsync(XppConfigInfo config, BuildWorkspace workspace, IReadOnlyList<SourcePackage> sources, Action<string> log, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(workspace.PackagesPath);
        var custom = new HashSet<string>(sources.Select(s => s.Name), StringComparer.OrdinalIgnoreCase);
        var script = new StringBuilder("@echo off\r\n");
        var count = 0;
        foreach (var directory in Directory.GetDirectories(config.FrameworkDirectory))
        {
            var name = Path.GetFileName(directory);
            if (custom.Contains(name)) continue;
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
            var link = Path.Combine(workspace.PackagesPath, name);
            if (Directory.Exists(link)) continue;
            script.Append($"mklink /J \"{link}\" \"{directory}\" >nul || exit /b 1\r\n");
            count++;
        }
        if (count == 0) return null;

        var file = Path.Combine(workspace.RootPath, "link-packages.cmd");
        File.WriteAllText(file, script.ToString(), Encoding.Default);
        var result = await ProcessRunner.RunAsync("cmd.exe", "/c \"" + file + "\"", TimeSpan.FromMinutes(5), cancellationToken).ConfigureAwait(false);
        File.Delete(file);
        if (!result.Succeeded) return "could not link the UDE packages into the build workspace: " + result.Describe();
        log($"Linked {count} UDE package(s) into {workspace.PackagesPath}.");
        return null;
    }

    private static (int Errors, int Warnings) CountDiagnostics(string xmlLog)
    {
        if (!File.Exists(xmlLog)) return (0, 0);
        var text = File.ReadAllText(xmlLog);
        return (Count(text, "<Severity>Error</Severity>"), Count(text, "<Severity>Warning</Severity>"));
    }

    private static int Count(string text, string token)
    {
        var count = 0;
        for (var i = text.IndexOf(token, StringComparison.Ordinal); i >= 0; i = text.IndexOf(token, i + token.Length, StringComparison.Ordinal)) count++;
        return count;
    }

    /// <summary>Hash of every source file's relative path, size and write time: cheap change detection.</summary>
    public static string SourceStamp(SourcePackage package)
    {
        var lines = new List<string>();
        foreach (var folder in new[] { "Descriptor" }.Concat(package.Models))
        {
            var root = Path.Combine(package.SourcePath, folder);
            if (!Directory.Exists(root)) continue;
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                var info = new FileInfo(file);
                lines.Add($"{file.Substring(package.SourcePath.Length)}|{info.Length}|{info.LastWriteTimeUtc.Ticks}");
            }
        }
        lines.Sort(StringComparer.OrdinalIgnoreCase);
        using var sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(string.Join("\n", lines)))).Replace("-", string.Empty);
    }

    private static void CopyIfChanged(string source, string destination)
    {
        var from = new FileInfo(source);
        var to = new FileInfo(destination);
        if (to.Exists && to.Length == from.Length && to.LastWriteTimeUtc == from.LastWriteTimeUtc) return;
        File.Copy(source, destination, true);
    }

    private static string Arg(string name, string value) => "\"" + name + value.TrimEnd('\\') + "\"";

    private static string Value(string text) => text.Length == 0 ? "(unknown)" : text;
}
