using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using D365FinOpsOnDockerTools.Environment;
using D365FinOpsOnDockerTools.Infrastructure;

namespace D365FinOpsOnDockerTools.Docker;

/// <summary>One line of the memory window: what, how much it uses now, and how much it holds (committed).</summary>
internal sealed class MemoryLine
{
    public string Name { get; set; } = string.Empty;
    public string Where { get; set; } = string.Empty;
    /// <summary>Working set: physical memory in use now; -1 when unknown.</summary>
    public long InUseBytes { get; set; } = -1;
    /// <summary>Private bytes: memory committed to the process; -1 when unknown.</summary>
    public long CommittedBytes { get; set; } = -1;
    public string Note { get; set; } = string.Empty;
}

internal sealed class ResourceSnapshot
{
    public DateTime TakenAt { get; set; } = DateTime.Now;
    public string Instance { get; set; } = string.Empty;
    public List<MemoryLine> Lines { get; } = new();
    public long HostTotalBytes { get; set; } = -1;
    public long HostAvailableBytes { get; set; } = -1;
    public List<string> Notes { get; } = new();
}

/// <summary>
/// Memory of the container (whole, AOS, Batch) and of the host SQL Server. Read only when asked: nothing runs
/// in the background, and only process memory is read (no SQL login, no data).
/// </summary>
internal static class ResourceUsage
{
    private static readonly TimeSpan ExecTimeout = TimeSpan.FromSeconds(60);

    // In the container: the AOS is the w3wp of the AOSService app pool; Batch is Batch.exe.
    private const string ContainerScript = @"
$ErrorActionPreference = 'SilentlyContinue'
$aos = @(Get-CimInstance Win32_Process -Filter ""Name='w3wp.exe'"" | Where-Object { $_.CommandLine -match '-ap ""AOSService""' } | ForEach-Object { $_.ProcessId })
foreach ($p in Get-Process) {
    $kind = if ($aos -contains $p.Id) { 'AOS' } elseif ($p.Name -eq 'Batch') { 'Batch' } else { 'Other' }
    '{0}|{1}|{2}|{3}' -f $kind, $p.Name, $p.WorkingSet64, $p.PrivateMemorySize64
}";

    public static async Task<ResourceSnapshot> ReadAsync(DockerInstance? instance, CancellationToken cancellationToken)
    {
        var snapshot = new ResourceSnapshot { Instance = instance?.DisplayName ?? string.Empty };
        var docker = new DockerRuntimeService();

        if (instance == null) snapshot.Notes.Add("No container is set for this UDE.");
        else if (await docker.StateAsync(instance.ContainerName).ConfigureAwait(false) != "running")
            snapshot.Notes.Add($"'{instance.DisplayName}' is not running: start it to see its memory.");
        else
        {
            var stats = await ProcessRunner.RunAsync("docker", "stats --no-stream --format \"{{.MemUsage}}\" " + ProcessRunner.Quote(instance.ContainerName),
                ExecTimeout).ConfigureAwait(false);
            var total = new MemoryLine { Name = "Container (total)", Where = instance.ContainerName, Note = "as Docker counts it" };
            if (stats.Succeeded && ParseSize(stats.StandardOutput.Split('/')[0]) is { } used) total.InUseBytes = used;
            else snapshot.Notes.Add("docker stats did not answer: " + stats.Describe());

            var exec = await docker.ExecPowerShellAsync(instance.ContainerName, ContainerScript, ExecTimeout, cancellationToken).ConfigureAwait(false);
            if (!exec.Succeeded) snapshot.Notes.Add("Could not read the container's processes: " + exec.Describe());
            var processes = exec.StandardOutput.Split('\n').Select(l => l.Trim().Split('|')).Where(p => p.Length == 4)
                .Select(p => (Kind: p[0], Name: p[1], InUse: ToLong(p[2]), Committed: ToLong(p[3]))).ToList();

            snapshot.Lines.Add(total);
            snapshot.Lines.Add(Sum("AOS", "w3wp (AOSService)", processes.Where(p => p.Kind == "AOS").ToList(), "not running: the AOS starts on the first request"));
            snapshot.Lines.Add(Sum("Batch", "Batch.exe", processes.Where(p => p.Kind == "Batch").ToList(), "not running (Batch is off, or still starting)"));
            var other = processes.Where(p => p.Kind == "Other").ToList();
            if (other.Count > 0)
            {
                var line = Sum("Other processes", $"{other.Count} processes", other, string.Empty);
                var biggest = other.OrderByDescending(p => p.InUse).Take(3).Select(p => p.Name);
                line.Note = "largest: " + string.Join(", ", biggest);
                snapshot.Lines.Add(line);
            }
        }

        // SQL Server on this machine (the container's database lives there).
        var sql = Process.GetProcessesByName("sqlservr");
        if (sql.Length == 0) snapshot.Notes.Add("SQL Server is not running on this machine.");
        var services = sql.Length > 0 ? SqlServices() : new Dictionary<int, string>();
        foreach (var process in sql)
        {
            using (process)
            {
                var where = services.TryGetValue(process.Id, out var service) ? $"{service} (pid {process.Id})" : $"sqlservr (pid {process.Id})";
                var line = new MemoryLine { Name = "SQL Server (this PC)", Where = where, Note = "grows up to its 'max server memory'" };
                try { line.InUseBytes = process.WorkingSet64; line.CommittedBytes = process.PrivateMemorySize64; }
                catch (Exception ex) when (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception) { line.Note = "not readable: " + ex.Message; }
                snapshot.Lines.Add(line);
            }
        }

        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf(typeof(MemoryStatus)) };
        if (GlobalMemoryStatusEx(ref status))
        {
            snapshot.HostTotalBytes = (long)status.TotalPhysical;
            snapshot.HostAvailableBytes = (long)status.AvailablePhysical;
        }
        snapshot.TakenAt = DateTime.Now;
        return snapshot;
    }

    /// <summary>Process id to SQL Server service name (MSSQLSERVER, MSSQL$NAME), so several instances can be told apart.</summary>
    private static Dictionary<int, string> SqlServices()
    {
        var services = new Dictionary<int, string>();
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher("SELECT Name, ProcessId FROM Win32_Service WHERE Name LIKE 'MSSQL%' AND State = 'Running'");
            foreach (var service in searcher.Get())
                using (service)
                    services[Convert.ToInt32(service["ProcessId"])] = (string)service["Name"];
        }
        catch (Exception ex) when (ex is System.Management.ManagementException || ex is UnauthorizedAccessException || ex is System.Runtime.InteropServices.COMException)
        {
            // Names are a nicety; the process id still identifies the instance.
        }
        return services;
    }

    private static MemoryLine Sum(string name, string where, IReadOnlyCollection<(string Kind, string Name, long InUse, long Committed)> processes, string whenNone) =>
        processes.Count == 0
            ? new MemoryLine { Name = name, Where = where, Note = whenNone }
            : new MemoryLine { Name = name, Where = where, InUseBytes = processes.Sum(p => p.InUse), CommittedBytes = processes.Sum(p => p.Committed) };

    private static long ToLong(string text) => long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;

    /// <summary>Parses docker's sizes: 1.645GiB, 820MiB, 12.5kB.</summary>
    internal static long? ParseSize(string text)
    {
        var value = text.Trim();
        var units = new (string Suffix, double Factor)[]
        {
            ("TiB", 1L << 40), ("GiB", 1L << 30), ("MiB", 1L << 20), ("KiB", 1L << 10),
            ("TB", 1e12), ("GB", 1e9), ("MB", 1e6), ("kB", 1e3), ("B", 1)
        };
        foreach (var (suffix, factor) in units)
            if (value.EndsWith(suffix, StringComparison.Ordinal) &&
                double.TryParse(value.Substring(0, value.Length - suffix.Length), NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                return (long)(number * factor);
        return null;
    }

    public static string Format(long bytes) =>
        bytes < 0 ? "-" : bytes >= 1L << 30 ? (bytes / (double)(1L << 30)).ToString("0.0", CultureInfo.CurrentCulture) + " GB"
            : (bytes / (double)(1L << 20)).ToString("0", CultureInfo.CurrentCulture) + " MB";

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
}
