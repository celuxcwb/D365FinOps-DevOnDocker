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
        Add(commandService, PackageIds.RefreshAosCommand, DeploymentRunner.RefreshAsync, "Restart Docker AOS");
        Add(commandService, PackageIds.ViewAosLogsCommand, DeploymentRunner.ShowLogsAsync, "Docker AOS logs");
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
