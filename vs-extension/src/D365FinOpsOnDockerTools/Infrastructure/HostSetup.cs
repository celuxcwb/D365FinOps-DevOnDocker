using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.ServiceProcess;
using System.Threading;
using System.Threading.Tasks;

namespace D365FinOpsOnDockerTools.Infrastructure;

/// <summary>
/// The few things on the host that an instance needs and the developer may have to fix: the SQL Server
/// service, trust in the AOS certificate and the host name in the hosts file. Each fix runs only when the
/// developer asks for it, and Windows asks for confirmation (administrator rights, or its certificate prompt).
/// </summary>
internal static class HostSetup
{
    /// <summary>The host SQL Server service status, or null when it is not installed or cannot be read.</summary>
    public static ServiceControllerStatus? SqlServiceStatus()
    {
        try
        {
            using var service = new ServiceController(ToolPaths.HostSqlService);
            return service.Status;
        }
        catch (Exception ex) when (ex is InvalidOperationException || ex is Win32Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Starts the host SQL Server service. Starting a service needs administrator rights, so Windows shows its
    /// prompt; declining it is reported, not retried.
    /// </summary>
    public static async Task<bool> StartSqlServiceAsync(Action<string> log, CancellationToken cancellationToken)
    {
        if (SqlServiceStatus() == ServiceControllerStatus.Running) return true;
        log($"Starting SQL Server ({ToolPaths.HostSqlService}). Windows asks for administrator rights...");
        if (!await RunElevatedAsync("net.exe", "start " + ToolPaths.HostSqlService, log).ConfigureAwait(false))
            return false;

        for (var i = 0; i < 60; i++)
        {
            if (SqlServiceStatus() == ServiceControllerStatus.Running)
            {
                log("SQL Server is running.");
                return true;
            }
            await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
        }
        log($"Error: SQL Server ({ToolPaths.HostSqlService}) did not start. See the Windows event log (Application, source {ToolPaths.HostSqlService}).");
        return false;
    }

    /// <summary>
    /// Trusts the instance's self-signed certificate for the current user (CurrentUser\Root), as the helper's
    /// Register-D365FoTls.ps1 does: no administrator rights, but Windows asks to confirm.
    /// </summary>
    public static Task<string?> TrustCertificateAsync(string certificateFile) => Task.Run(() =>
    {
        if (!File.Exists(certificateFile)) return "The certificate file was not found: " + certificateFile;
        var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        try
        {
            store.Open(OpenFlags.ReadWrite);
            store.Add(new X509Certificate2(certificateFile));
            return (string?)null;
        }
        catch (CryptographicException ex)
        {
            return "The certificate was not trusted: " + ex.Message;
        }
        finally
        {
            store.Close();
        }
    });

    /// <summary>Adds "127.0.0.1 &lt;host&gt;" to the hosts file, which needs administrator rights.</summary>
    public static Task<bool> AddHostsEntryAsync(string host, Action<string> log)
    {
        var hosts = System.Environment.ExpandEnvironmentVariables(@"%SystemRoot%\System32\drivers\etc\hosts");
        log($"Adding '127.0.0.1 {host}' to {hosts}. Windows asks for administrator rights...");
        var command = $"Add-Content -LiteralPath '{hosts}' -Value \"`r`n127.0.0.1 {host}\" -Encoding ASCII";
        return RunElevatedAsync("powershell.exe", "-NoProfile -NonInteractive -Command " + ProcessRunner.Quote(command), log);
    }

    private static Task<bool> RunElevatedAsync(string file, string arguments, Action<string> log) => Task.Run(() =>
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(file, arguments)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            });
            if (process == null) return false;
            process.WaitForExit();
            if (process.ExitCode == 0) return true;
            log($"Error: {Path.GetFileName(file)} ended with exit code {process.ExitCode}.");
            return false;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            log("Cancelled: administrator rights were not given.");
            return false;
        }
        catch (Win32Exception ex)
        {
            log("Error: " + ex.Message);
            return false;
        }
    });
}
