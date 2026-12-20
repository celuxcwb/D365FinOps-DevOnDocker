using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using D365FinOpsOnDockerTools.Environment;

namespace D365FinOpsOnDockerTools.Build;

/// <summary>
/// Records what a successful Visual Studio build produced in the model store, and with which UDE.
/// Every UDE shares the model store, so the compiled files alone do not tell which platform built
/// them; the record taken right after the build does. Deploy then accepts the package only while its
/// assembly is still the recorded one.
/// </summary>
internal static class VisualStudioBuildRecorder
{
    /// <summary>
    /// Records every package whose assembly this build wrote. Returns the recorded package names;
    /// <paramref name="notes"/> explains packages that were built but cannot be trusted.
    /// </summary>
    public static List<string> Record(XppConfigInfo config, DateTime buildStartedUtc, bool rebuildAll, List<string> notes,
        Func<SourcePackage, bool>? accept = null)
    {
        var recorded = new List<string>();
        var platform = config.PlatformVersion;
        var xppcVersion = File.Exists(config.XppcPath) ? FileVersionInfo.GetVersionInfo(config.XppcPath).FileVersion ?? string.Empty : string.Empty;
        if (platform.Length == 0 || !string.Equals(xppcVersion, platform, StringComparison.OrdinalIgnoreCase))
        {
            notes.Add($"The UDE's compiler ({Show(xppcVersion)}) is not its platform build ({Show(platform)}); nothing from this build can be deployed.");
            return recorded;
        }

        var manifest = BuildWorkspace.LoadVisualStudioManifest();
        foreach (var package in SourcePackageCatalog.Find(config.ModelStoreFolder))
        {
            var assembly = BuildWorkspace.AssemblyIn(package.SourcePath, package.Name);
            if (!File.Exists(assembly) || File.GetLastWriteTimeUtc(assembly) < buildStartedUtc) continue; // not built now
            if (accept != null && !accept(package)) continue;

            var previous = manifest.Packages.FirstOrDefault(p => string.Equals(p.Name, package.Name, StringComparison.OrdinalIgnoreCase));
            if (!rebuildAll && !ModulesFromOnePlatform(package, buildStartedUtc, previous, platform))
            {
                notes.Add($"{package.Name}: this incremental build kept modules compiled before by another or an unknown platform. Rebuild it once so all of it comes from {platform}.");
                continue;
            }

            manifest.Upsert(new PackageBuildRecord
            {
                Name = package.Name,
                Xppc = xppcVersion,
                Application = config.ApplicationVersion,
                SourceStamp = VerifiedModelCompiler.SourceStamp(package),
                AssemblySha256 = BuildWorkspace.Sha256(assembly),
                BuiltUtc = File.GetLastWriteTimeUtc(assembly).ToString("o"),
                Source = BuildSources.VisualStudio,
                OutputPath = package.SourcePath,
                UdeConfig = config.ConfigFileName
            });
            recorded.Add(package.Name);
        }

        if (recorded.Count > 0) BuildWorkspace.SaveVisualStudioManifest(manifest);
        return recorded;
    }

    /// <summary>
    /// An incremental build rewrites only the changed modules. The others are safe only if they were
    /// already there at the previous recorded build of the same platform: any module written after
    /// that came from a build this extension did not see.
    /// </summary>
    private static bool ModulesFromOnePlatform(SourcePackage package, DateTime buildStartedUtc, PackageBuildRecord? previous, string platform)
    {
        var bin = Path.Combine(package.SourcePath, "bin");
        var modules = Directory.GetFiles(bin, "Dynamics.AX." + package.Name + ".*netmodule");
        var untouched = modules.Where(m => File.GetLastWriteTimeUtc(m) < buildStartedUtc).ToList();
        if (untouched.Count == 0) return true; // everything was compiled now

        if (previous == null || !string.Equals(previous.Xppc, platform, StringComparison.OrdinalIgnoreCase)) return false;
        var previousBuild = DateTime.Parse(previous.BuiltUtc, null, System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime();
        return untouched.All(m => File.GetLastWriteTimeUtc(m) <= previousBuild);
    }

    private static string Show(string text) => text.Length == 0 ? "unknown" : text;
}
