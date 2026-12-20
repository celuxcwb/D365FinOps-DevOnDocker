using System;
using System.Threading.Tasks;
using D365FinOpsOnDockerTools.Deployment;

namespace D365FinOpsOnDockerTools.Infrastructure;

/// <summary>
/// What the shared code needs from the program it runs in: Visual Studio (Output window, status bar,
/// Tools &gt; Options) or the tray app (its own log window, balloon tips, settings file).
/// </summary>
internal interface IToolHost
{
    /// <summary>Thread-safe; one line of an operation's log.</summary>
    void Write(string message);
    /// <summary>Thread-safe; a short progress or result text.</summary>
    void Status(string text, bool busy);
    Task ShowLogAsync();
    /// <summary>Runs work started outside any caller that could observe it, logging failures.</summary>
    void RunInBackground(Func<Task> work, string operation);
    /// <summary>A partial sync of this many objects is usually slower than a full one: full, partial anyway, or nothing.</summary>
    Task<LargeSyncChoice> AskLargeSyncAsync(int objects);
    /// <summary>
    /// After an automatic sync skipped a large list (the operation has ended): true to run a full sync now.
    /// </summary>
    Task<bool> OfferFullSyncAsync(string instance, int objects);

    bool SyncAfterDeploy { get; }
    /// <summary>A full sync passes -enableParallelSync to SyncEngine.</summary>
    bool ParallelFullSync { get; }
    bool OpenLogOnFailure { get; }
    TimeSpan AosHealthTimeout { get; }
    /// <summary>The helper's root folder (instances, builds, caches).</summary>
    string HelperRoot { get; }
    /// <summary>The folder of the helper's scripts, or empty to look in the usual places.</summary>
    string HelperScriptsFolder { get; }
}

internal static class ToolHost
{
    /// <summary>Set once at start by the program; until then a host that only keeps defaults.</summary>
    public static IToolHost Current { get; set; } = new DefaultHost();

    /// <summary>The helper's root as the helper reads it: D365FO_ROOT, else C:\D365Finops.</summary>
    public static string DefaultHelperRoot()
    {
        var fromHelper = System.Environment.GetEnvironmentVariable("D365FO_ROOT");
        return string.IsNullOrWhiteSpace(fromHelper) ? @"C:\D365Finops" : fromHelper!.Trim();
    }

    private sealed class DefaultHost : IToolHost
    {
        public void Write(string message) => System.Diagnostics.Trace.WriteLine(message);
        public void Status(string text, bool busy) { }
        public Task ShowLogAsync() => Task.CompletedTask;
        public void RunInBackground(Func<Task> work, string operation) => _ = Task.Run(async () =>
        {
            try { await work().ConfigureAwait(false); }
            catch (Exception ex) { Write(operation + " failed: " + ex.Message); }
        });
        public Task<LargeSyncChoice> AskLargeSyncAsync(int objects) => Task.FromResult(LargeSyncChoice.Cancel);
        public Task<bool> OfferFullSyncAsync(string instance, int objects) => Task.FromResult(false);
        public bool SyncAfterDeploy => false;
        public bool ParallelFullSync => true;
        public bool OpenLogOnFailure => false;
        public TimeSpan AosHealthTimeout => TimeSpan.FromMinutes(10);
        public string HelperRoot => DefaultHelperRoot();
        public string HelperScriptsFolder => string.Empty;
    }
}
