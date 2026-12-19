using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace D365FinOpsOnDockerTools.Infrastructure;

/// <summary>
/// Progress in Visual Studio's status bar, where developers already look after a build, so a deploy
/// can be followed without opening any window.
/// </summary>
internal static class StatusBar
{
    private static bool _animating;

    /// <summary>Callable from any thread.</summary>
    public static void Show(string text, bool busy) => SafeFireAndForget.Run(async () =>
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (Package.GetGlobalService(typeof(SVsStatusbar)) is not IVsStatusbar bar) return;

        bar.IsFrozen(out var frozen);
        if (frozen != 0) bar.FreezeOutput(0);
        bar.SetText("D365 Docker: " + text);
        if (busy != _animating)
        {
            object icon = (short)Constants.SBAI_Deploy;
            bar.Animation(busy ? 1 : 0, ref icon);
            _animating = busy;
        }
    }, "Status bar");
}
