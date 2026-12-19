using System;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace D365FinOpsOnDockerTools.Infrastructure;

/// <summary>The "D365 FinOps on Docker" pane in the Output window.</summary>
internal static class OutputLog
{
    private static readonly Guid PaneGuid = new("3f4d1c2a-8b6e-4f0d-9a51-7c2e9b8d4a10");
    private static readonly Guid OutputWindowGuid = new("34e76e81-ee4a-11d0-ae2e-00a0c90fffc3"); // the Output tool window
    private static IVsOutputWindowPane? _pane;

    public static async Task InitializeAsync(AsyncPackage package)
    {
        await package.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (await package.GetServiceAsync(typeof(SVsOutputWindow)) is not IVsOutputWindow window) return;
        var guid = PaneGuid;
        window.CreatePane(ref guid, "D365 FinOps on Docker", 1, 1);
        window.GetPane(ref guid, out _pane);
    }

    public static async Task ActivateAsync()
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        // Activate() only selects our pane; the Output window itself may be closed.
        if (Package.GetGlobalService(typeof(SVsUIShell)) is IVsUIShell shell)
        {
            var outputWindow = OutputWindowGuid;
            if (shell.FindToolWindow((uint)__VSFINDTOOLWIN.FTW_fForceCreate, ref outputWindow, out var frame) == 0)
                frame?.Show();
        }
        _pane?.Activate();
    }

    /// <summary>Thread-safe; can be called from background threads.</summary>
    public static void Write(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}{System.Environment.NewLine}";
        if (_pane != null)
        {
#pragma warning disable VSTHRD010 // OutputStringThreadSafe is documented as callable from any thread.
            _pane.OutputStringThreadSafe(line);
#pragma warning restore VSTHRD010
        }
        else
            ActivityLog.TryLogInformation("D365FinOpsOnDockerTools", message);
    }
}
