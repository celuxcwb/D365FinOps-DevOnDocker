using System;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Shell;

namespace D365FinOpsOnDockerTools.Infrastructure;

internal static class SafeFireAndForget
{
    /// <summary>
    /// Runs UI-triggered async work on the JoinableTaskFactory and logs failures,
    /// so an exception never escapes into an async void handler and crashes Visual Studio.
    /// </summary>
    public static void Run(Func<Task> work, string operation)
    {
#pragma warning disable VSSDK007 // FileAndForget observes the task and reports faults to telemetry.
        ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
        {
            try
            {
                await work();
            }
            catch (Exception ex)
            {
                ActivityLog.LogError("D365FinOpsOnDockerTools", operation + " failed: " + ex);
            }
        }).FileAndForget("D365FinOpsOnDockerTools/" + operation);
#pragma warning restore VSSDK007
    }
}
