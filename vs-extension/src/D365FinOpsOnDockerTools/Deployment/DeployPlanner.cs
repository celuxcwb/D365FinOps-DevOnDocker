using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using D365FinOpsOnDockerTools.Build;
using D365FinOpsOnDockerTools.Environment;

namespace D365FinOpsOnDockerTools.Deployment;

internal enum PackageState
{
    /// <summary>A build for the instance's platform exists and the instance runs something else.</summary>
    ReadyToDeploy,
    /// <summary>The instance already runs this exact build.</summary>
    Deployed,
    /// <summary>No usable build for the instance's platform.</summary>
    NeedsBuild
}

internal sealed class PackagePlan
{
    public string Name { get; set; } = string.Empty;
    public PackageState State { get; set; }
    /// <summary>The build that would be or is deployed; null when <see cref="PackageState.NeedsBuild"/>.</summary>
    public PackageBuildRecord? Build { get; set; }
    public string SourceFolder { get; set; } = string.Empty;
    /// <summary>One line for the developer: what was built, and what is in the container.</summary>
    public string BuildText { get; set; } = string.Empty;
    public string ContainerText { get; set; } = string.Empty;
    /// <summary>What to do about a package that cannot be deployed, for example switching the UDE.</summary>
    public string Advice { get; set; } = string.Empty;
}

/// <summary>
/// Decides what a deploy publishes: for every custom package, the newest build compiled by the
/// instance's platform, unless the instance already runs it. No package list to maintain.
/// </summary>
internal static class DeployPlanner
{
    /// <param name="only">Limit the plan to these packages (for example the ones a build just produced).</param>
    public static List<PackagePlan> Plan(XppConfigInfo config, DockerInstance instance, IReadOnlyCollection<string>? only = null)
    {
        var workspace = new BuildWorkspace(config);
        var plans = new List<PackagePlan>();
        foreach (var package in SourcePackageCatalog.Find(config.ModelStoreFolder))
        {
            if (only != null && !only.Contains(package.Name, StringComparer.OrdinalIgnoreCase)) continue;

            var deployedAssembly = BuildWorkspace.AssemblyIn(Path.Combine(instance.ActiveModelsPath, package.Name), package.Name);
            var deployedSha = File.Exists(deployedAssembly) ? BuildWorkspace.Sha256(deployedAssembly) : string.Empty;
            var records = workspace.Records(package.Name);
            var build = workspace.FindVerifiedBuild(package.Name, instance.PlatformVersion, out var reason);

            // Nothing was ever built or deployed for this package: it is not part of the developer's work.
            if (build == null && records.Count == 0 && deployedSha.Length == 0) continue;

            var plan = new PackagePlan { Name = package.Name, Build = build };
            if (build != null)
            {
                plan.SourceFolder = workspace.PackageFolder(build);
                plan.BuildText = $"{(build.Source == BuildSources.VisualStudio ? "Visual Studio" : "verified compiler")}, {BuildWorkspace.BuiltLocal(build):dd/MM HH:mm}";
                if (build.Source == BuildSources.VisualStudio && build.SourceStamp != VerifiedModelCompiler.SourceStamp(package))
                    plan.BuildText += " (sources edited since)";
                plan.State = string.Equals(deployedSha, build.AssemblySha256, StringComparison.OrdinalIgnoreCase) ? PackageState.Deployed : PackageState.ReadyToDeploy;
            }
            else
            {
                plan.State = PackageState.NeedsBuild;
                plan.BuildText = reason;
                var newest = records.FirstOrDefault();
                plan.Advice = newest != null && !string.Equals(newest.Xppc, instance.PlatformVersion, StringComparison.OrdinalIgnoreCase)
                    ? $"{package.Name} was last built with {BuildWorkspace.Describe(newest)}, but '{instance.Name}' runs platform {instance.PlatformVersion}. " +
                      "Build it again with a UDE of that platform (Extensions > Dynamics 365 > Configure metadata)."
                    : $"Build {package.Name} in Visual Studio to deploy it.";
            }

            plan.ContainerText = deployedSha.Length == 0
                ? "not deployed"
                : plan.State == PackageState.Deployed
                    ? "running this build"
                    : workspace.Records(package.Name).Any(r => string.Equals(r.AssemblySha256, deployedSha, StringComparison.OrdinalIgnoreCase))
                        ? "running an older build"
                        : "running another build";
            plans.Add(plan);
        }
        return plans;
    }
}
