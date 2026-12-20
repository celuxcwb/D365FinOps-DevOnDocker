using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.Serialization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using D365FinOpsOnDockerTools.Infrastructure;

namespace D365FinOpsOnDockerTools.Environment;

/// <summary>What the developer chose in the Create environment dialog: the parameters of New-D365FoInstance.ps1.</summary>
internal sealed class EnvironmentRequest
{
    public string ScriptsFolder { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    /// <summary>Empty: Microsoft's official empty database (the helper downloads it once from LCS).</summary>
    public string SourceDatabase { get; set; } = string.Empty;
    public string Database { get; set; } = string.Empty;
    public string HostName { get; set; } = string.Empty;
    public int HttpsPort { get; set; }
    public string Sync { get; set; } = "Auto";
    public bool Batch { get; set; } = true;
}

/// <summary>
/// Creates an instance with the helper's New-D365FoInstance.ps1: the extension only proposes defaults and runs the
/// script, so the instance is exactly what the helper would create from the command line. Nothing secret is passed
/// or read: the script takes the tenant settings and secrets from the helper's own config.json and Secrets folder.
/// </summary>
internal static class EnvironmentCreation
{
    public const string ScriptName = "New-D365FoInstance.ps1";
    private static readonly Regex NamePattern = new("^[a-z0-9][a-z0-9-]{1,40}$");

    /// <summary>The helper's scripts folder: the option, else D365FO_HELPER, else the usual clone locations.</summary>
    public static string FindScriptsFolder()
    {
        var candidates = new List<string?>
        {
            ToolHost.Current.HelperScriptsFolder,
            System.Environment.GetEnvironmentVariable("D365FO_HELPER"),
            Path.Combine(ToolPaths.Root, "d365fo-containerhelper"),
            Path.Combine(ToolPaths.Root, "containerhelper"),
            Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), "source", "repos", "d365fo-containerhelper")
        };
        return candidates.FirstOrDefault(IsScriptsFolder) ?? string.Empty;
    }

    public static bool IsScriptsFolder(string? folder) =>
        !string.IsNullOrWhiteSpace(folder) && File.Exists(Path.Combine(folder!.Trim(), ScriptName));

    /// <summary>Defaults for the active UDE: a free name, its database, the helper's host name and a free port.</summary>
    public static EnvironmentRequest Propose(XppConfigInfo config, IReadOnlyList<DockerInstance> instances)
    {
        var helper = ReadConfig();
        var baseName = "v" + config.ApplicationVersion.Replace('.', '-');
        var name = baseName;
        for (var i = 2; instances.Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)) || Directory.Exists(Path.Combine(ToolPaths.InstancesRoot, name)); i++)
            name = baseName + "-" + i;

        return new EnvironmentRequest
        {
            ScriptsFolder = FindScriptsFolder(),
            Name = name,
            Version = config.ApplicationVersion,
            Database = DatabaseFor(name),
            HostName = string.IsNullOrWhiteSpace(helper?.HostName) ? "d365finance.ondocker.local" : helper!.HostName!,
            HttpsPort = FreePort(helper?.HttpsPort ?? 18443, instances),
            Batch = !string.Equals(helper?.Batch, "Disabled", StringComparison.OrdinalIgnoreCase)
        };
    }

    public static string DatabaseFor(string name) => "D365Exp_" + name.Replace('-', '_');

    /// <summary>Why the request cannot run, or null.</summary>
    public static string? Validate(EnvironmentRequest request, IReadOnlyList<DockerInstance> instances)
    {
        if (!IsScriptsFolder(request.ScriptsFolder)) return $"Choose the helper's folder: the one that holds {ScriptName}.";
        if (!NamePattern.IsMatch(request.Name)) return "The name takes lower-case letters, digits and '-' (2 to 41 characters), starting with a letter or digit.";
        if (instances.Any(x => string.Equals(x.Name, request.Name, StringComparison.OrdinalIgnoreCase)) || Directory.Exists(Path.Combine(ToolPaths.InstancesRoot, request.Name)))
            return $"An instance named '{request.Name}' exists already.";
        if (!Regex.IsMatch(request.Database, "^[A-Za-z0-9_]{1,100}$")) return "The database name takes letters, digits and '_'.";
        if (string.IsNullOrWhiteSpace(request.HostName) || request.HostName.Any(char.IsWhiteSpace)) return "Enter the host name.";
        if (request.HttpsPort is < 1024 or > 65535) return "The port must be between 1024 and 65535.";
        if (PortsInUse(instances).Contains(request.HttpsPort)) return $"Port {request.HttpsPort} is used by another instance or program.";
        return null;
    }

    /// <summary>Databases on the host SQL Server that can be copied (system databases and instance databases left out first).</summary>
    public static IReadOnlyList<string> SourceDatabases()
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = ToolPaths.HostSqlServer, InitialCatalog = "master", IntegratedSecurity = true, ConnectTimeout = 5,
            ApplicationName = "D365FinOpsOnDockerTools"
        };
        var result = new List<string>();
        try
        {
            using var connection = new SqlConnection(builder.ConnectionString);
            connection.Open();
            using var command = new SqlCommand("SELECT name FROM sys.databases WHERE database_id > 4 AND state = 0 ORDER BY name", connection) { CommandTimeout = 10 };
            using var reader = command.ExecuteReader();
            while (reader.Read()) result.Add(reader.GetString(0));
        }
        catch (Exception ex) when (ex is SqlException || ex is InvalidOperationException)
        {
            // SQL Server stopped or unreachable: only the official empty database is offered.
        }
        return result;
    }

    /// <summary>
    /// Runs New-D365FoInstance.ps1 in a hidden PowerShell, logging each line it prints. Cancelling stops the script
    /// and the processes it started; a later run reuses the downloads.
    /// </summary>
    public static async Task<bool> RunAsync(EnvironmentRequest request, Action<string> log, CancellationToken cancellationToken)
    {
        var script = Path.Combine(request.ScriptsFolder, ScriptName);
        var arguments = new StringBuilder("-NoProfile -NonInteractive -ExecutionPolicy Bypass -File ").Append(ProcessRunner.Quote(script));
        void Add(string name, string value) => arguments.Append(" -").Append(name).Append(' ').Append(ProcessRunner.Quote(value));
        Add("Name", request.Name);
        Add("Version", request.Version);
        if (request.SourceDatabase.Length > 0) Add("SourceDatabase", request.SourceDatabase);
        Add("Database", request.Database);
        Add("Hostname", request.HostName);
        Add("HttpsPort", request.HttpsPort.ToString());
        Add("Sync", request.Sync);
        Add("Batch", request.Batch ? "Enabled" : "Disabled");

        log($"Creating '{request.Name}' for {request.Version} with the helper ({script}).");
        log("The first instance of a version downloads its packages and, without a source database, Microsoft's empty database: " +
            "that can take an hour or more. Later instances of the same version reuse them.");

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("powershell.exe", arguments.ToString())
            {
                WorkingDirectory = request.ScriptsFolder,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            },
            EnableRaisingEvents = true
        };
        var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        process.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) log("  " + e.Data); };
        process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) log("  " + e.Data); };
        process.Exited += (_, _) => exited.TrySetResult(true);
        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            log("Error: PowerShell could not be started: " + ex.Message);
            return false;
        }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using (cancellationToken.Register(() => exited.TrySetCanceled()))
        {
            try
            {
                await exited.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                log("Cancelling: stopping the helper and the processes it started...");
                KillTree(process.Id);
                log($"Cancelled. '{request.Name}' may be half created (its folder, database or container). " +
                    "What was downloaded is kept: creating it again reuses it. To start over with the same name, the helper's -ReplaceContainer recreates the container.");
                return false;
            }
        }
        process.WaitForExit();
        if (process.ExitCode == 0)
        {
            log($"'{request.Name}' is ready.");
            return true;
        }
        log($"Error: the helper ended with exit code {process.ExitCode}. The lines above say which step failed and how to fix it.");
        return false;
    }

    private static void KillTree(int processId)
    {
        try
        {
            using var kill = Process.Start(new ProcessStartInfo("taskkill.exe", $"/PID {processId} /T /F") { CreateNoWindow = true, UseShellExecute = false });
            kill?.WaitForExit(30000);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Already gone.
        }
    }

    private static int FreePort(int start, IReadOnlyList<DockerInstance> instances)
    {
        var used = PortsInUse(instances);
        var port = start;
        while (used.Contains(port) && port < 65535) port++;
        return port;
    }

    private static HashSet<int> PortsInUse(IReadOnlyList<DockerInstance> instances)
    {
        var used = new HashSet<int>(instances.Select(i => i.HttpsPort));
        try
        {
            foreach (var listener in IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()) used.Add(listener.Port);
        }
        catch (NetworkInformationException)
        {
            // Instances' ports only.
        }
        return used;
    }

    private static HelperConfig? ReadConfig()
    {
        var file = Path.Combine(ToolPaths.Root, "config.json");
        try
        {
            return File.Exists(file) ? JsonFile.Read(file, typeof(HelperConfig)) as HelperConfig : null;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SerializationException)
        {
            return null;
        }
    }

    /// <summary>The defaults of the helper's config.json that the dialog proposes (no tenant settings are read).</summary>
    [DataContract]
    private sealed class HelperConfig
    {
        [DataMember(Name = "hostname")] public string? HostName { get; set; }
        [DataMember(Name = "httpsPort")] public int? HttpsPort { get; set; }
        [DataMember(Name = "batch")] public string? Batch { get; set; }
    }
}
