using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EnvDTE;
using EnvDTE80;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using D365FinOpsOnDockerTools.Deployment;
using D365FinOpsOnDockerTools.Environment;
using D365FinOpsOnDockerTools.Infrastructure;

namespace D365FinOpsOnDockerTools.Build;

/// <summary>
/// The everyday loop: after every successful Visual Studio build, record what was compiled and with
/// which UDE, then (unless turned off) deploy it to the matching container.
/// </summary>
internal sealed class VisualStudioBuildEventCoordinator
{
    private readonly AsyncPackage _package;
    private BuildEvents? _buildEvents; // keep a reference, or the COM event source is collected
    private DateTime _buildStartedUtc;
    private string _udeAtStart = string.Empty;

    /// <summary>Raised (on any thread) after a build was recorded, so open views can refresh.</summary>
    public static event Action? BuildRecorded;

    private static int _solutionBuilds;
    private static long _lastSolutionBuildTicks;

    /// <summary>
    /// True while a solution build runs, or ran since <paramref name="sinceUtc"/>: its compiler runs are
    /// recorded here, so <see cref="BuildModelsWatcher"/> leaves them alone.
    /// </summary>
    public static bool SolutionBuildSince(DateTime sinceUtc) =>
        Volatile.Read(ref _solutionBuilds) > 0 || new DateTime(Interlocked.Read(ref _lastSolutionBuildTicks), DateTimeKind.Utc) >= sinceUtc;

    public VisualStudioBuildEventCoordinator(AsyncPackage package)
    {
        _package = package;
    }

    public async Task AttachAsync()
    {
        await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
        var dte = await _package.GetServiceAsync(typeof(DTE)) as DTE2;
        _buildEvents = dte?.Events?.BuildEvents;
        if (_buildEvents == null) return;
        _buildEvents.OnBuildBegin += OnBuildBegin;
        _buildEvents.OnBuildDone += OnBuildDone;
    }

    private void OnBuildBegin(vsBuildScope scope, vsBuildAction action)
    {
        // A little slack: file times and the clock are not read at the same instant.
        _buildStartedUtc = DateTime.UtcNow.AddSeconds(-2);
        _udeAtStart = VisualStudioUde.CurrentConfigPath();
        Interlocked.Exchange(ref _solutionBuilds, 1);
        Interlocked.Exchange(ref _lastSolutionBuildTicks, DateTime.UtcNow.Ticks);
    }

    private void OnBuildDone(vsBuildScope scope, vsBuildAction action)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        Interlocked.Exchange(ref _lastSolutionBuildTicks, DateTime.UtcNow.Ticks);
        Interlocked.Exchange(ref _solutionBuilds, 0);
        if (action != vsBuildAction.vsBuildActionBuild && action != vsBuildAction.vsBuildActionRebuildAll) return;

        var dte = Package.GetGlobalService(typeof(DTE)) as DTE2;
        if (dte?.Solution?.SolutionBuild == null || dte.Solution.SolutionBuild.LastBuildInfo != 0) return;

        var started = _buildStartedUtc;
        var udeAtStart = _udeAtStart;
        var rebuildAll = action == vsBuildAction.vsBuildActionRebuildAll;
        SafeFireAndForget.Run(() => Task.Run(() => AfterBuild(started, udeAtStart, rebuildAll)), "Record build");
    }

    private static void AfterBuild(DateTime started, string udeAtStart, bool rebuildAll)
    {
        if (started == default) return;
        if (!string.Equals(udeAtStart, VisualStudioUde.CurrentConfigPath(), StringComparison.OrdinalIgnoreCase))
        {
            DeploymentRunner.Notify("The D365 configuration changed during the build; it was not recorded. Build again.");
            return;
        }
        var config = VisualStudioUde.Current(out _);
        if (config == null) return; // not a D365 setup

        var notes = new List<string>();
        var built = VisualStudioBuildRecorder.Record(config, started, rebuildAll, notes);
        notes.ForEach(DeploymentRunner.Notify);
        Recorded(config, built, string.Empty);
    }

    /// <summary>After a recorded build (solution build or Build models): refresh views and deploy it.</summary>
    public static void Recorded(XppConfigInfo config, List<string> built, string how)
    {
        if (built.Count == 0) return;
        DeploymentRunner.Notify($"Built {string.Join(", ", built)}{how} with {config.EnvironmentName} {config.ApplicationVersion} (platform {config.PlatformVersion}).");
        BuildRecorded?.Invoke();

        var environment = ActiveEnvironment.Resolve(needsInstance: false, out _);
        if (environment?.Instance == null || !Settings.DeployAfterBuild) return;
        SafeFireAndForget.Run(() => DeploymentRunner.DeployAfterBuildAsync(built), "Deploy after build");
    }

    /// <summary>The custom packages whose models have a project in the open solution.</summary>
    public static async Task<List<string>> SolutionPackagesAsync(XppConfigInfo config)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        var models = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Package.GetGlobalService(typeof(DTE)) is DTE2 { Solution: { } solution })
            foreach (Project project in solution.Projects)
                CollectModels(project, models);

        await TaskScheduler.Default;
        return SourcePackageCatalog.Find(config.ModelStoreFolder)
            .Where(p => p.Models.Any(models.Contains))
            .Select(p => p.Name)
            .ToList();
    }

    private static void CollectModels(Project project, HashSet<string> models)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            if (project.Kind == ProjectKinds.vsProjectKindSolutionFolder)
            {
                foreach (ProjectItem item in project.ProjectItems)
                    if (item.SubProject != null) CollectModels(item.SubProject, models);
                return;
            }

            var file = project.FullName;
            if (!file.EndsWith(".rnrproj", StringComparison.OrdinalIgnoreCase) || !System.IO.File.Exists(file)) return;
            var model = System.Xml.Linq.XDocument.Load(file).Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "Model")?.Value.Trim();
            if (!string.IsNullOrEmpty(model)) models.Add(model!);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException || ex is System.IO.IOException || ex is System.Xml.XmlException)
        {
            // A project that cannot be read is simply not counted.
        }
    }
}
