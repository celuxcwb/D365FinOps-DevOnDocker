using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using D365FinOpsOnDockerTools.Build;
using D365FinOpsOnDockerTools.Infrastructure;

namespace D365FinOpsOnDockerTools;

[PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
[InstalledProductRegistration("D365 FinOps on Docker Tools", "Deploys Visual Studio builds to a FinOps AOS in Docker", "0.8.0")]
[ProvideMenuResource("Menus.ctmenu", 1)]
// Docked as a tab next to the Output window, like Visual Studio's own build and deploy windows.
[ProvideToolWindow(typeof(EnvironmentManagerToolWindow), Style = VsDockStyle.Tabbed, Window = "34e76e81-ee4a-11d0-ae2e-00a0c90fffc3")]
[ProvideOptionPage(typeof(ExtensionOptions), "D365 FinOps on Docker", "General", 0, 0, true)]
[ProvideAutoLoad(VSConstants.UICONTEXT.SolutionExists_string, PackageAutoLoadFlags.BackgroundLoad)]
// Also with no solution open: Extensions > Dynamics 365 > Build models needs none, and its builds deploy too.
[ProvideAutoLoad(VSConstants.UICONTEXT.NoSolution_string, PackageAutoLoadFlags.BackgroundLoad)]
[Guid(PackageGuids.PackageString)]
public sealed class D365FinOpsOnDockerToolsPackage : AsyncPackage
{
    private VisualStudioBuildEventCoordinator? _buildEvents;
    private BuildModelsWatcher? _buildModels;

    protected override void Dispose(bool disposing)
    {
        if (disposing) _buildModels?.Dispose();
        base.Dispose(disposing);
    }

    protected override async Task InitializeAsync(
        CancellationToken cancellationToken,
        IProgress<ServiceProgressData> progress)
    {
        await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
        Settings.Attach((ExtensionOptions)GetDialogPage(typeof(ExtensionOptions)));
        Infrastructure.ToolHost.Current = new Infrastructure.VsToolHost();
        await OutputLog.InitializeAsync(this);
        await DockerCommands.InitializeAsync(this);
        _buildEvents = new VisualStudioBuildEventCoordinator(this);
        await _buildEvents.AttachAsync();
        TrayApp.KeepStartupPathCurrent();
        _buildModels = new BuildModelsWatcher();
        _buildModels.Start();
    }
}
