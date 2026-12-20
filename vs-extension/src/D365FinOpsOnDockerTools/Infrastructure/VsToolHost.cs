using System;
using System.Threading.Tasks;
using D365FinOpsOnDockerTools.Deployment;

namespace D365FinOpsOnDockerTools.Infrastructure;

/// <summary>The shared code's host inside Visual Studio: Output window, status bar, Tools &gt; Options.</summary>
internal sealed class VsToolHost : IToolHost
{
    public void Write(string message) => OutputLog.Write(message);
    public void Status(string text, bool busy) => StatusBar.Show(text, busy);
    public Task ShowLogAsync() => OutputLog.ActivateAsync();
    public void RunInBackground(Func<Task> work, string operation) => SafeFireAndForget.Run(work, operation);
    public Task<LargeSyncChoice> AskLargeSyncAsync(int objects) => DockerCommands.AskLargeSyncAsync(objects);
    public Task<bool> OfferFullSyncAsync(string instance, int objects) => DockerCommands.OfferFullSyncAsync(instance, objects);
    public bool SyncAfterDeploy => Settings.SyncAfterDeploy;
    public bool ParallelFullSync => Settings.ParallelFullSync;
    public bool OpenLogOnFailure => Settings.OpenOutputOnFailure;
    public TimeSpan AosHealthTimeout => Settings.AosHealthTimeout;
    public string HelperRoot => Settings.HelperRoot;
    public string HelperScriptsFolder => Settings.HelperScriptsFolder;
}
