using System;
using System.ComponentModel.Design;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Shell;
using D365FinOpsOnDockerTools.Build;
using D365FinOpsOnDockerTools.Deployment;
using D365FinOpsOnDockerTools.Environment;
using D365FinOpsOnDockerTools.Infrastructure;

namespace D365FinOpsOnDockerTools;

/// <summary>
/// Extensions &gt; Dynamics 365 &gt; Docker, next to the Microsoft tools' own Deploy and Build Models,
/// plus "Deploy to Docker" on the project and solution right-click menus.
/// </summary>
internal static class DockerCommands
{
    public static async Task InitializeAsync(AsyncPackage package)
    {
        await package.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (await package.GetServiceAsync(typeof(IMenuCommandService)) is not OleMenuCommandService commandService)
            return;

        var start = Add(commandService, PackageIds.StartEnvironmentCommand, DeploymentRunner.StartEnvironmentAsync, "Start environment");
        start.BeforeQueryStatus += (_, _) => UpdateTargetText(start, "Start Environment");
        var stop = Add(commandService, PackageIds.StopEnvironmentCommand, DeploymentRunner.StopEnvironmentAsync, "Stop environment");
        stop.BeforeQueryStatus += (_, _) => UpdateTargetText(stop, "Stop Environment");
        Add(commandService, PackageIds.CreateEnvironmentCommand, async () =>
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            CreateEnvironmentDialog.ShowAndRun();
        }, "Create environment");
        var deploy = Add(commandService, PackageIds.DeployToDockerCommand, DeploymentRunner.DeployAsync, "Deploy to Docker");
        deploy.BeforeQueryStatus += (_, _) => UpdateTargetText(deploy, "Deploy to Docker");
        var cleanBuild = Add(commandService, PackageIds.CleanBuildCommand, CleanBuildSolutionAsync, "Clean full build");
        cleanBuild.BeforeQueryStatus += (_, _) => UpdateTargetText(cleanBuild, "Clean Full Build and Deploy");
        var deployAfterBuild = Add(commandService, PackageIds.DeployAfterBuildCommand, ToggleDeployAfterBuildAsync, "Deploy after build setting");
        deployAfterBuild.BeforeQueryStatus += (_, _) => UpdateDeployAfterBuild(deployAfterBuild);
        var browser = Add(commandService, PackageIds.OpenInBrowserCommand, OpenInBrowserAsync, "Open environment in browser");
        browser.BeforeQueryStatus += (_, _) => UpdateBrowser(browser);
        var syncChanged = Add(commandService, PackageIds.SyncChangedCommand, () => DeploymentRunner.SyncDatabaseAsync(SyncScope.Changed), "Database sync");
        syncChanged.BeforeQueryStatus += (_, _) => UpdateTargetText(syncChanged, "Sync Database: Changed Customizations");
        var syncAll = Add(commandService, PackageIds.SyncAllCustomCommand, () => DeploymentRunner.SyncDatabaseAsync(SyncScope.AllCustom), "Database sync");
        syncAll.BeforeQueryStatus += (_, _) => UpdateTargetText(syncAll, "Sync Database: All Customizations");
        var syncFull = Add(commandService, PackageIds.SyncFullCommand, FullSyncAsync, "Database sync");
        syncFull.BeforeQueryStatus += (_, _) => UpdateTargetText(syncFull, "Sync Database: Full");
        Add(commandService, PackageIds.RefreshAosCommand, DeploymentRunner.RefreshAsync, "Restart Docker AOS");
        Add(commandService, PackageIds.ViewAosLogsCommand, DeploymentRunner.ShowLogsAsync, "Docker AOS logs");
        Add(commandService, PackageIds.ShowTrayCommand, () => { TrayApp.Show(); return Task.CompletedTask; }, "Show tray icon");
        Add(commandService, PackageIds.ResourceUsageCommand, async () =>
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            ResourceUsageDialog.ShowWindow();
        }, "Resource usage");
        Add(commandService, PackageIds.AboutCommand, async () =>
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            AboutDialog.ShowWindow();
        }, "About");
        Add(commandService, PackageIds.ShowEnvironmentManagerCommand,
            () => package.ShowToolWindowAsync(typeof(EnvironmentManagerToolWindow), 0, true, package.DisposalToken),
            "Open D365 Docker panel");
    }

    /// <summary>Names the target in the menu ("Deploy to Docker (r7)") so a click never surprises.</summary>
    private static void UpdateTargetText(OleMenuCommand command, string text)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        command.Visible = true;
        command.Enabled = !DeploymentRunner.IsBusy;
        var instance = TryResolve()?.Instance;
        command.Text = instance == null ? text : $"{text} ({instance.Name})";
    }

    /// <summary>Shows the address it opens ("Open https://host:port/ in Browser"), or why it cannot.</summary>
    private static void UpdateBrowser(OleMenuCommand command)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        command.Visible = true;
        var instance = TryResolve()?.Instance;
        command.Enabled = instance is { HostName.Length: > 0 };
        command.Text = command.Enabled ? $"Open {instance!.Url} in Browser" : "Open Environment in Browser";
    }

    /// <summary>The same address as the panel's browser button: the instance of the active UDE.</summary>
    private static async Task OpenInBrowserAsync()
    {
        var environment = await Task.Run(TryResolve).ConfigureAwait(false);
        if (environment?.Instance is not { HostName.Length: > 0 } instance)
        {
            DeploymentRunner.Notify("No container is set for this UDE yet: choose one in the D365 Docker panel, or Create Environment.");
            return;
        }
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(instance.Url) { UseShellExecute = true });
    }

    /// <summary>A full sync keeps the AOS down for about 25 minutes, so it asks first (menu and panel).</summary>
    internal static async Task FullSyncAsync()
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        var answer = VsShellUtilities.ShowMessageBox(ServiceProvider.GlobalProvider,
            "A full database sync goes through every table and view of the application and takes about 25 minutes; the AOS is stopped meanwhile.\n\n" +
            "For your own changes, Sync Database: Changed Customizations is usually enough. Run the full sync?",
            "D365 FinOps on Docker", Microsoft.VisualStudio.Shell.Interop.OLEMSGICON.OLEMSGICON_QUERY,
            Microsoft.VisualStudio.Shell.Interop.OLEMSGBUTTON.OLEMSGBUTTON_OKCANCEL,
            Microsoft.VisualStudio.Shell.Interop.OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_SECOND);
        if (answer == 1) await DeploymentRunner.SyncDatabaseAsync(SyncScope.Full); // IDOK
    }

    /// <summary>A partial sync of many objects is usually slower than a full one; offer the full one.</summary>
    internal static async Task<LargeSyncChoice> AskLargeSyncAsync(int objects)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        var answer = VsShellUtilities.ShowMessageBox(ServiceProvider.GlobalProvider,
            $"This sync would cover {objects} tables and views. A partial sync takes about 25 minutes per 900 objects, " +
            "so at this size a full sync (about 25 minutes) is usually faster, and it also records every customization as synced.\n\n" +
            "Yes: run the full sync.\nNo: sync only these objects anyway.\nCancel: do nothing.",
            "D365 FinOps on Docker", Microsoft.VisualStudio.Shell.Interop.OLEMSGICON.OLEMSGICON_QUERY,
            Microsoft.VisualStudio.Shell.Interop.OLEMSGBUTTON.OLEMSGBUTTON_YESNOCANCEL,
            Microsoft.VisualStudio.Shell.Interop.OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
        return answer switch { 6 => LargeSyncChoice.Full, 7 => LargeSyncChoice.Partial, _ => LargeSyncChoice.Cancel }; // IDYES, IDNO
    }

    internal static async Task<bool> OfferFullSyncAsync(string instance, int objects)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        var answer = VsShellUtilities.ShowMessageBox(ServiceProvider.GlobalProvider,
            $"The deploy to '{instance}' succeeded, but its database was not synced: {objects} tables and views changed, " +
            "and at that size a full sync (about 25 minutes, the AOS stays down) is usually faster than a partial one.\n\n" +
            "Run the full sync now?",
            "D365 FinOps on Docker", Microsoft.VisualStudio.Shell.Interop.OLEMSGICON.OLEMSGICON_QUERY,
            Microsoft.VisualStudio.Shell.Interop.OLEMSGBUTTON.OLEMSGBUTTON_YESNO,
            Microsoft.VisualStudio.Shell.Interop.OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
        return answer == 6; // IDYES
    }

    private static void UpdateDeployAfterBuild(OleMenuCommand command)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        command.Enabled = true;
        command.Checked = Settings.DeployAfterBuild;
    }

    /// <summary>The same switch as Tools &gt; Options &gt; D365 FinOps on Docker and the panel's check box.</summary>
    private static async Task ToggleDeployAfterBuildAsync()
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        Settings.SetDeployAfterBuild(!Settings.DeployAfterBuild);
        DeploymentRunner.Notify(Settings.DeployAfterBuild
            ? "A successful build in Visual Studio now deploys its packages to Docker."
            : "Builds no longer deploy by themselves; use Deploy to Docker.");
    }

    /// <summary>A clean full build of the open solution's packages, then a deploy.</summary>
    private static async Task CleanBuildSolutionAsync()
    {
        var environment = await Task.Run(TryResolve).ConfigureAwait(false);
        if (environment == null)
        {
            DeploymentRunner.Notify("No Visual Studio UDE is configured: Extensions > Dynamics 365 > Configure Metadata.");
            return;
        }
        var packages = await VisualStudioBuildEventCoordinator.SolutionPackagesAsync(environment.Config);
        if (packages.Count == 0)
        {
            DeploymentRunner.Notify("Open a solution with D365 projects first: its packages are the ones compiled.");
            return;
        }
        await DeploymentRunner.CleanBuildAndDeployAsync(packages);
    }

    private static ActiveEnvironment? TryResolve()
    {
        try { return ActiveEnvironment.Resolve(needsInstance: false, out _); }
        catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
        {
            return null;
        }
    }

    private static OleMenuCommand Add(OleMenuCommandService service, int commandId, Func<Task> work, string operation)
    {
        var command = new OleMenuCommand(
            (_, _) => SafeFireAndForget.Run(work, operation),
            new CommandID(PackageGuids.CommandSet, commandId));
        service.AddCommand(command);
        return command;
    }
}
