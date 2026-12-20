using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using D365FinOpsOnDockerTools.Build;
using D365FinOpsOnDockerTools.Docker;
using D365FinOpsOnDockerTools.Environment;
using D365FinOpsOnDockerTools.Infrastructure;

namespace D365FinOpsOnDockerTools.Deployment;

/// <summary>The answer to "this partial sync is large; run a full one instead?".</summary>
internal enum LargeSyncChoice { Full, Partial, Cancel }

/// <summary>What a database sync covers.</summary>
internal enum SyncScope
{
    /// <summary>Tables and views of the deployed custom packages that changed since this database's last sync.</summary>
    Changed,
    /// <summary>Every table and view of the deployed custom packages (partial sync, in batches).</summary>
    AllCustom,
    /// <summary>The whole application: needed after a platform change or when objects were removed.</summary>
    Full
}

/// <summary>
/// Synchronizes the instance database with the SyncEngine.exe inside the container, the engine Visual Studio
/// uses. A partial sync lists only the tables and views of the custom packages the container runs (an
/// extension lists its base object), so it takes a fraction of a full sync. The list is read from the
/// packages' source in the UDE model store; what was synced is kept per instance, so "changed" lists only
/// what differs since then. The SQL login stays inside the container: the extension never reads it.
/// </summary>
internal sealed class DatabaseSync
{
    /// <summary>SyncEngine takes the list on its command line (32767 characters at most).</summary>
    private const int BatchCharacters = 24000;
    /// <summary>
    /// Above this many objects a partial sync is usually slower than a full one: measured, about 25 minutes per
    /// batch of 900 tables plus a few fixed minutes per batch (2,047 objects: 65 minutes), against 21 to 25 minutes
    /// for a full sync of the whole application with those customizations (measured with SyncEngine 7.0.30779).
    /// That is about 1.7 seconds per object plus ~4 fixed minutes, so the two meet near 550-600 objects; 500 keeps
    /// a margin.
    /// </summary>
    public const int LargeList = 500;
    private static readonly TimeSpan ExecTimeout = TimeSpan.FromMinutes(3);
    private readonly DockerRuntimeService _docker = new();

    public static string Describe(SyncScope scope) => scope switch
    {
        SyncScope.Changed => "changed customizations",
        SyncScope.AllCustom => "all customizations",
        _ => "full"
    };

    /// <param name="whenLarge">Asks whether a large partial sync should run as a full one. Without it (automatic
    /// syncs), a large partial sync is not run.</param>
    public async Task<bool> SyncAsync(XppConfigInfo config, DockerInstance instance, SyncScope scope, Action<string> log, CancellationToken cancellationToken,
        Func<int, Task<LargeSyncChoice>>? whenLarge = null)
    {
        var clock = Stopwatch.StartNew();
        var status = await _docker.InspectAsync(instance.ContainerName, instance.ActiveModelsPath, ContainerLayout.ModelPackagesRoot).ConfigureAwait(false);
        if (!status.ContainerFound || !status.IsRunning)
        {
            log($"Error: '{instance.Name}' is not running; start it first.");
            return false;
        }

        var current = SyncCatalog.Read(config, instance, log, out var ranks);
        var state = SyncStateStore.Load(instance);
        if (!string.Equals(state.Database, instance.DatabaseName, StringComparison.OrdinalIgnoreCase))
            state = new SyncState { Database = instance.DatabaseName };
        var synced = state.Objects.ToDictionary(o => o.Name, o => o.Hash, StringComparer.OrdinalIgnoreCase);

        List<string>? list = null;
        if (scope != SyncScope.Full)
        {
            var removed = synced.Keys.Where(n => !current.ContainsKey(n)).OrderBy(n => n).ToList();
            if (removed.Count > 0)
                log($"Warning: {removed.Count} table(s) or view(s) synced before are no longer in the deployed packages ({Sample(removed)}). " +
                    "A partial sync leaves them in the database; a full sync removes them.");

            if (scope == SyncScope.Changed && state.Objects.Count == 0)
                log($"No sync of '{instance.Name}' was recorded yet, so every customization is synced this time.");
            list = (scope == SyncScope.AllCustom
                    ? current.Keys
                    : current.Where(o => !synced.TryGetValue(o.Key, out var hash) || hash != o.Value).Select(o => o.Key))
                // Tables first, then views, then entities: SyncEngine runs in batches, and a view must find what it selects from.
                .OrderBy(n => ranks.TryGetValue(n, out var rank) ? rank : 0).ThenBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            if (list.Count == 0)
            {
                log($"The database of '{instance.Name}' already has every deployed table and view; nothing to sync.");
                return true;
            }
            if (list.Count > LargeList)
            {
                var choice = whenLarge == null ? LargeSyncChoice.Cancel : await whenLarge(list.Count).ConfigureAwait(false);
                if (choice == LargeSyncChoice.Cancel)
                {
                    log($"{list.Count} tables and views would be synced; a full sync is usually faster at that size. Nothing was synced: " +
                        "run Sync Database: Full (it also records every customization as synced), or Sync Database: All Customizations.");
                    // Automatic sync: offer the full sync once this operation has ended (it needs the operation lock).
                    if (whenLarge == null) DeploymentRunner.OfferFullSyncAfterwards(instance.Name, list.Count);
                    return true;
                }
                if (choice == LargeSyncChoice.Full)
                {
                    scope = SyncScope.Full;
                    list = null;
                }
            }
            if (list != null) log($"Syncing {list.Count} table(s) and view(s): {Sample(list)}");
        }
        // Measured only for the full sync (21 instead of 25 minutes); partial syncs keep SyncEngine's default.
        var parallel = scope == SyncScope.Full && ToolHost.Current.ParallelFullSync;
        if (scope == SyncScope.Full)
            log("Full database sync: every table and view of the application. This takes about 25 minutes; afterwards every deployed customization counts as synced." +
                (parallel ? " SyncEngine runs with -enableParallelSync (Tools > Options can turn it off)." : string.Empty));

        string? listInContainer = null;
        if (list != null)
        {
            // The list is too long for docker exec's command line; the instance's logs folder is mounted at C:\D365Logs.
            var folder = Path.Combine(instance.RootPath, "instance", "logs", "DbSync");
            Directory.CreateDirectory(folder);
            var name = $"synclist-{DateTime.Now:yyyyMMdd-HHmmss}.txt";
            File.WriteAllLines(Path.Combine(folder, name), list);
            listInContainer = @"C:\D365Logs\DbSync\" + name;
        }

        log("Stopping the AOS app pool and Batch for the sync...");
        var stop = await _docker.ExecPowerShellAsync(instance.ContainerName, ContainerScripts.StopAos, ExecTimeout, cancellationToken).ConfigureAwait(false);
        if (!stop.Succeeded)
        {
            log("Error: could not stop the AOS: " + stop.Describe());
            return false;
        }

        var succeeded = false;
        try
        {
            var timeout = scope == SyncScope.Full ? TimeSpan.FromHours(4) : TimeSpan.FromHours(2);
            var sync = await _docker.ExecPowerShellAsync(instance.ContainerName, ContainerScripts.SyncDatabase(listInContainer, BatchCharacters, parallel), timeout, CancellationToken.None).ConfigureAwait(false);
            foreach (var line in (sync.StandardOutput + "\n" + sync.StandardError).Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0))
                log("  " + line);
            succeeded = sync.Succeeded;
            if (!succeeded) log("Error: the database sync failed. The SyncEngine log is in " + Path.Combine(instance.RootPath, "instance", "logs", "DbSync") + ".");
        }
        finally
        {
            log("Starting the AOS...");
            var start = await _docker.ExecPowerShellAsync(instance.ContainerName, ContainerScripts.StartAos, ExecTimeout, CancellationToken.None).ConfigureAwait(false);
            if (!start.Succeeded) log("Error: could not start the AOS: " + start.Describe());
        }
        if (!succeeded) return false;

        // Only what this sync covered is recorded as synced.
        var covered = scope == SyncScope.Full ? current.Keys : (IEnumerable<string>)list!;
        if (scope == SyncScope.Full) synced.Clear();
        foreach (var name in covered) synced[name] = current[name];
        state.Objects = synced.Select(o => new SyncedObject { Name = o.Key, Hash = o.Value }).OrderBy(o => o.Name).ToList();
        state.LastSyncUtc = DateTime.UtcNow.ToString("o");
        state.LastScope = scope.ToString();
        SyncStateStore.Save(instance, state);
        log($"Database sync ({Describe(scope)}) finished in {clock.Elapsed.TotalMinutes:0.0} min. The AOS warms up on the first request.");
        return true;
    }

    private static string Sample(IReadOnlyList<string> names) =>
        names.Count <= 8 ? string.Join(", ", names) : string.Join(", ", names.Take(8)) + $" and {names.Count - 8} more";
}

/// <summary>The tables and views the deployed custom packages define or extend, with a hash of their source.</summary>
internal static class SyncCatalog
{
    private static readonly string[] Objects = { "AxTable", "AxView", "AxDataEntityView" };
    private static readonly string[] Extensions = { "AxTableExtension", "AxViewExtension", "AxDataEntityViewExtension" };

    /// <param name="ranks">Sync order per name: 0 table (also a staging table or an extended table), 1 view, 2 data entity.</param>
    public static Dictionary<string, string> Read(XppConfigInfo config, DockerInstance instance, Action<string> log, out Dictionary<string, int> ranks)
    {
        var order = ranks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        void Rank(string name, string kind)
        {
            var rank = kind.StartsWith("AxTable", StringComparison.Ordinal) ? 0 : kind.StartsWith("AxView", StringComparison.Ordinal) ? 1 : 2;
            order[name] = order.TryGetValue(name, out var before) ? Math.Min(before, rank) : rank;
        }
        var deployed = Directory.Exists(instance.ActiveModelsPath)
            ? new HashSet<string>(Directory.GetDirectories(instance.ActiveModelsPath).Select(Path.GetFileName), StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        void Add(string name, string file)
        {
            if (!files.TryGetValue(name, out var list)) files[name] = list = new List<string>();
            list.Add(file);
        }

        foreach (var package in SourcePackageCatalog.Find(config.ModelStoreFolder).Where(p => deployed.Contains(p.Name)))
        {
            foreach (var model in Directory.GetDirectories(package.SourcePath))
            {
                foreach (var kind in Objects)
                {
                    var folder = Path.Combine(model, kind);
                    if (!Directory.Exists(folder)) continue;
                    foreach (var file in Directory.GetFiles(folder, "*.xml"))
                    {
                        Add(Path.GetFileNameWithoutExtension(file), file);
                        Rank(Path.GetFileNameWithoutExtension(file), kind);
                        if (kind == "AxDataEntityView" && StagingTable(file) is { Length: > 0 } staging)
                        {
                            Add(staging, file);
                            Rank(staging, "AxTable");
                        }
                    }
                }
                foreach (var kind in Extensions)
                {
                    var folder = Path.Combine(model, kind);
                    if (!Directory.Exists(folder)) continue;
                    // Base.Extension.xml: the sync list names the base object, which then carries the extension's fields.
                    foreach (var file in Directory.GetFiles(folder, "*.xml"))
                    {
                        var baseName = Path.GetFileNameWithoutExtension(file).Split('.')[0];
                        Add(baseName, file);
                        Rank(baseName, kind);
                    }
                }
            }
        }
        if (deployed.Count == 0) log("Warning: no custom package is deployed to this instance.");

        using var sha = SHA256.Create();
        return files.ToDictionary(f => f.Key, f =>
        {
            var text = new StringBuilder();
            foreach (var file in f.Value.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                text.Append(file).Append('|').Append(BuildWorkspace.Sha256(file)).Append('\n');
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text.ToString()))).Replace("-", string.Empty);
        }, StringComparer.OrdinalIgnoreCase);
    }

    private static string StagingTable(string entityFile)
    {
        try
        {
            using var reader = XmlReader.Create(entityFile, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            while (reader.Read())
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "DataManagementStagingTable")
                    return reader.ReadElementContentAsString().Trim();
        }
        catch (XmlException)
        {
        }
        return string.Empty;
    }
}

[DataContract]
internal sealed class SyncState
{
    [DataMember(Order = 1)] public string Database { get; set; } = string.Empty;
    [DataMember(Order = 2)] public string LastSyncUtc { get; set; } = string.Empty;
    [DataMember(Order = 3)] public string LastScope { get; set; } = string.Empty;
    [DataMember(Order = 4)] public List<SyncedObject> Objects { get; set; } = new();
}

[DataContract]
internal sealed class SyncedObject
{
    [DataMember(Order = 1)] public string Name { get; set; } = string.Empty;
    [DataMember(Order = 2)] public string Hash { get; set; } = string.Empty;
}

/// <summary>What was synced into each instance's database: Environments\dbsync\&lt;instance&gt;.json.</summary>
internal static class SyncStateStore
{
    private static string PathOf(DockerInstance instance) => Path.Combine(ToolPaths.EnvironmentsRoot, "dbsync", instance.Name + ".json");

    public static SyncState Load(DockerInstance instance)
    {
        var path = PathOf(instance);
        try
        {
            if (File.Exists(path)) return (SyncState)JsonFile.Read(path, typeof(SyncState));
        }
        catch (Exception ex) when (ex is IOException || ex is SerializationException)
        {
        }
        return new SyncState { Database = instance.DatabaseName };
    }

    public static void Save(DockerInstance instance, SyncState state)
    {
        var path = PathOf(instance);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        using (var output = File.Create(temp))
            new DataContractJsonSerializer(typeof(SyncState)).WriteObject(output, state);
        // An antivirus or indexer may still hold the file just written: retry, then copy over it.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
                return;
            }
            catch (IOException) when (attempt < 10)
            {
                System.Threading.Thread.Sleep(500);
            }
            catch (IOException)
            {
                File.Copy(temp, path, overwrite: true);
                File.Delete(temp);
                return;
            }
        }
    }

    /// <summary>A new or recreated database starts with nothing synced.</summary>
    public static string LastSyncText(DockerInstance instance)
    {
        var state = Load(instance);
        if (state.LastSyncUtc.Length == 0 || !string.Equals(state.Database, instance.DatabaseName, StringComparison.OrdinalIgnoreCase)) return "never";
        return DateTime.TryParse(state.LastSyncUtc, null, System.Globalization.DateTimeStyles.RoundtripKind, out var utc)
            ? $"{utc.ToLocalTime():dd/MM HH:mm} ({state.LastScope})"
            : state.LastScope;
    }
}
