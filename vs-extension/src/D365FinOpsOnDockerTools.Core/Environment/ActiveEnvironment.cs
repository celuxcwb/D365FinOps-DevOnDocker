using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace D365FinOpsOnDockerTools.Environment;

/// <summary>
/// What a deploy targets, worked out with no setup: the UDE Visual Studio builds with, and an
/// instance created by the helper for exactly that application and platform.
/// </summary>
internal sealed class ActiveEnvironment
{
    public XppConfigInfo Config { get; private set; } = new();
    public DockerEnvironmentManifest Manifest { get; private set; } = new();
    public DockerInstance? Instance { get; private set; }
    /// <summary>Instances created for this UDE's application and platform, the chosen one first.</summary>
    public IReadOnlyList<DockerInstance> Candidates { get; private set; } = Array.Empty<DockerInstance>();

    public static ActiveEnvironment? Resolve(out string error) => Resolve(true, out error);

    public static ActiveEnvironment? Resolve(bool needsInstance, out string error)
    {
        var config = VisualStudioUde.Current(out error);
        if (config == null) return null;

        var manifest = new EnvironmentManifestStore().Load(config);
        var platform = config.PlatformVersion;
        var candidates = new DockerInstanceDiscovery().Discover()
            .Where(i => Matches(i, config, platform))
            // Instances that can receive deploys (a models folder) before older ones without it.
            .OrderByDescending(i => Directory.Exists(i.ModelsRoot))
            .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Never a guess that could land on someone else's instance: the developer's choice while it still
        // fits this UDE, else the only candidate, else the one instance that already runs their packages.
        // With several candidates and none of those, the developer chooses in the panel.
        var instance = candidates.FirstOrDefault(i => string.Equals(i.Name, manifest.InstanceName, StringComparison.OrdinalIgnoreCase));
        if (instance == null && candidates.Count == 1) instance = candidates[0];
        if (instance == null && candidates.Count > 1)
        {
            var yours = YourPackages(config);
            var withYourPackages = candidates.Where(i => yours.Any(p => Directory.Exists(Path.Combine(i.ActiveModelsPath, p)))).ToList();
            if (withYourPackages.Count == 1) instance = withYourPackages[0];
        }
        if (instance != null)
        {
            candidates.Remove(instance);
            candidates.Insert(0, instance);
        }

        var needsChoice = instance == null && candidates.Count > 1;
        if (instance == null && needsInstance)
        {
            error = needsChoice
                ? $"Several containers run {config.ApplicationVersion} ({string.Join(", ", candidates.Select(c => c.Name))}). Choose yours in the D365 Docker panel (Extensions > Dynamics 365 > Docker > D365 Docker Panel)."
                : $"No container instance runs {config.ApplicationVersion} (platform {Show(platform)}), the versions of the UDE Visual Studio uses " +
                  $"({config.EnvironmentName}). Create one with the helper's New-D365FoInstance.ps1, or switch the UDE in Extensions > Dynamics 365 > Configure metadata.";
            return null;
        }

        error = string.Empty;
        return new ActiveEnvironment { Config = config, Manifest = manifest, Instance = instance, Candidates = candidates, NeedsChoice = needsChoice };
    }

    /// <summary>True when several containers fit and none was chosen yet: the panel asks which one.</summary>
    public bool NeedsChoice { get; private set; }

    /// <summary>Packages this developer built: Visual Studio builds and clean full builds for this UDE.</summary>
    private static HashSet<string> YourPackages(XppConfigInfo config)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var record in Build.BuildWorkspace.LoadVisualStudioManifest().Packages) names.Add(record.Name);
            foreach (var record in new Build.BuildWorkspace(config).LoadManifest().Packages) names.Add(record.Name);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Runtime.Serialization.SerializationException)
        {
            // No build history yet: nothing to match on.
        }
        return names;
    }

    public static bool Matches(DockerInstance instance, XppConfigInfo config, string platform) =>
        string.Equals(instance.ApplicationVersion, config.ApplicationVersion, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(instance.PlatformVersion, platform, StringComparison.OrdinalIgnoreCase);

    private static string Show(string text) => text.Length == 0 ? "unknown" : text;
}
