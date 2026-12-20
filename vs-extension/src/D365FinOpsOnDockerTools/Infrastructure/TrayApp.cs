using System;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace D365FinOpsOnDockerTools.Infrastructure;

/// <summary>The tray app ships in the extension's folder, which changes with every update of the extension.</summary>
internal static class TrayApp
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "D365FinOpsOnDockerTools.Tray";

    private static string ExecutablePath =>
        Path.Combine(Path.GetDirectoryName(typeof(TrayApp).Assembly.Location)!, "D365FinOpsOnDockerTools.Tray.exe");

    /// <summary>Starts it; a running tray keeps running (it allows one per user session).</summary>
    public static void Show()
    {
        if (!File.Exists(ExecutablePath))
        {
            OutputLog.Write("The tray app was not found next to the extension: " + ExecutablePath);
            return;
        }
        Process.Start(new ProcessStartInfo(ExecutablePath) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(ExecutablePath) });
        OutputLog.Write("Tray icon started. Its menu: start, stop, restart, browser, deploy, database sync, logs; double-click opens the browser.");
    }

    /// <summary>When the developer chose "Start with Windows", points it at this version of the extension.</summary>
    public static void KeepStartupPathCurrent()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key?.GetValue(RunValue) is not string current || !File.Exists(ExecutablePath)) return;
            var wanted = $"\"{ExecutablePath}\"";
            if (!string.Equals(current, wanted, StringComparison.OrdinalIgnoreCase)) key.SetValue(RunValue, wanted);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is System.Security.SecurityException || ex is IOException)
        {
            OutputLog.Write("Could not update the tray's start with Windows path: " + ex.Message);
        }
    }
}
