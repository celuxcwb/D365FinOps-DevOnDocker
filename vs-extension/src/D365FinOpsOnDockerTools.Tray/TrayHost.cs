using System;
using System.Threading.Tasks;
using System.Windows.Forms;
using D365FinOpsOnDockerTools.Deployment;
using D365FinOpsOnDockerTools.Infrastructure;

namespace D365FinOpsOnDockerTools.Tray;

/// <summary>The shared code's host in the tray: the log window, balloon tips, and the defaults the helper uses.</summary>
internal sealed class TrayHost : IToolHost
{
    private readonly TrayContext _tray;

    public TrayHost(TrayContext tray) => _tray = tray;

    public void Write(string message) => _tray.Log.Append(message);
    public void Status(string text, bool busy) => _tray.ShowStatus(text, busy);
    public Task ShowLogAsync() { _tray.OnUi(() => _tray.Log.ShowWindow()); return Task.CompletedTask; }

    public void RunInBackground(Func<Task> work, string operation) => _ = Task.Run(async () =>
    {
        try { await work().ConfigureAwait(false); }
        catch (Exception ex) { Write($"{operation} failed: {ex.Message}"); }
    });

    public Task<LargeSyncChoice> AskLargeSyncAsync(int objects)
    {
        var answer = _tray.Ask(
            $"This sync would cover {objects} tables and views. A partial sync takes about 25 minutes per 900 objects, " +
            "so at this size a full sync (about 25 minutes) is usually faster, and it also records every customization as synced.\n\n" +
            "Yes: run the full sync.\nNo: sync only these objects anyway.\nCancel: do nothing.", MessageBoxButtons.YesNoCancel);
        return Task.FromResult(answer switch { DialogResult.Yes => LargeSyncChoice.Full, DialogResult.No => LargeSyncChoice.Partial, _ => LargeSyncChoice.Cancel });
    }

    public Task<bool> OfferFullSyncAsync(string instance, int objects) => Task.FromResult(_tray.Ask(
        $"The deploy to '{instance}' succeeded, but its database was not synced: {objects} tables and views changed, " +
        "and at that size a full sync (about 25 minutes, the AOS stays down) is usually faster than a partial one.\n\n" +
        "Run the full sync now?", MessageBoxButtons.YesNo) == DialogResult.Yes);

    // The tray never deploys on its own, so a sync after deploy only follows an explicit Deploy.
    public bool SyncAfterDeploy => false;
    public bool ParallelFullSync => true;
    public bool OpenLogOnFailure => true;
    public TimeSpan AosHealthTimeout => TimeSpan.FromMinutes(10);
    public string HelperRoot => ToolHost.DefaultHelperRoot();
    public string HelperScriptsFolder => string.Empty;
}
