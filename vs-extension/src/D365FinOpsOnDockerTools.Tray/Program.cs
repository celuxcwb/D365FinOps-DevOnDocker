using System;
using System.Threading;
using System.Windows.Forms;
using D365FinOpsOnDockerTools.Infrastructure;

namespace D365FinOpsOnDockerTools.Tray;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        // One tray icon per user session.
        using var single = new Mutex(true, @"Local\D365FinOpsOnDockerTools.Tray", out var first);
        if (!first) return;

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        using var context = new TrayContext();
        ToolHost.Current = context.Host;
        context.Start();
        Application.Run(context);
    }
}
