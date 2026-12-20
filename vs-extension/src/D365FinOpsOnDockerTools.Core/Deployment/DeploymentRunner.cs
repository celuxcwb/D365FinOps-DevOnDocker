using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using D365FinOpsOnDockerTools.Environment;
using D365FinOpsOnDockerTools.Infrastructure;

namespace D365FinOpsOnDockerTools.Deployment;

internal enum Outcome { Succeeded, Failed, NothingToDo }

/// <summary>
/// Single entry point for every operation, used by the menu commands, the panel, the post-build hook and
/// the tray app. Runs one operation at a time (across programs too), reports through the host, and queues
/// deploys requested by builds that finish while another operation runs.
/// </summary>
internal static class DeploymentRunner
{
    private static readonly object Gate = new();
    private static int _busy;
    private static HashSet<string>? _pendingAfterBuild;
    private static CancellationTokenSource? _cancellation;
    private static (string Instance, int Objects)? _fullSyncOffer;

    /// <summary>True while an operation that can be cancelled (Create environment) runs.</summary>
    public static bool CanCancel { get { lock (Gate) return _cancellation != null; } }

    /// <summary>Asks the running cancellable operation to stop.</summary>
    public static void Cancel()
    {
        lock (Gate) _cancellation?.Cancel();
    }

    /// <summary>Raised (on any thread) when an operation starts or ends.</summary>
    public static event Action? StateChanged;
    /// <summary>Raised (on any thread) for every line an operation logs.</summary>
    public static event Action<string>? MessageLogged;
    public static bool IsBusy => Volatile.Read(ref _busy) == 1;
    public static string CurrentOperation { get; private set; } = string.Empty;
    /// <summary>Outcome of the last finished operation, for example "Deploy succeeded at 10:42."</summary>
    public static string LastResult { get; private set; } = string.Empty;
    public static bool LastSucceeded { get; private set; } = true;

    /// <summary>Deploys every package whose newest build for the instance's platform is not running yet.</summary>
    public static Task DeployAsync() => DeployCoreAsync(null, automatic: false);

    /// <summary>Deploys what a Visual Studio build just produced; queued when something else is running.</summary>
    public static Task DeployAfterBuildAsync(IReadOnlyCollection<string> builtPackages)
    {
        lock (Gate)
        {
            if (IsBusy)
            {
                _pendingAfterBuild ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _pendingAfterBuild.UnionWith(builtPackages);
                ToolHost.Current.Write("A build finished during another operation; its deploy will follow.");
                return Task.CompletedTask;
            }
        }
        return DeployCoreAsync(builtPackages, automatic: true);
    }

    /// <summary>Starts Docker Desktop when needed, then the instance's container, and waits for the AOS.</summary>
    public static Task StartEnvironmentAsync() => RunAsync("Start environment", async (env, log, ct) =>
        Result(await new ModelDeploymentService().StartContainerAsync(env.Instance!, log, ct, env.Manifest.BatchWanted(env.Instance!.Name)).ConfigureAwait(false)));

    /// <summary>Stops the instance's container; Docker Desktop keeps running for other containers.</summary>
    public static Task StopEnvironmentAsync() => RunAsync("Stop environment", async (env, log, ct) =>
        Result(await new ModelDeploymentService().StopContainerAsync(env.Instance!, log, ct).ConfigureAwait(false)));

    /// <summary>
    /// Creates an instance for the UDE with the helper's New-D365FoInstance.ps1 and makes it the UDE's target.
    /// Long (downloads on the first instance of a version); it can be cancelled.
    /// </summary>
    public static Task CreateEnvironmentAsync(EnvironmentRequest request) => RunAsync("Create environment", async (env, log, ct) =>
    {
        if (!await EnvironmentCreation.RunAsync(request, log, ct).ConfigureAwait(false)) return Outcome.Failed;
        var store = new EnvironmentManifestStore();
        var manifest = store.Load(env.Config);
        manifest.InstanceName = request.Name;
        manifest.SetBatchWanted(request.Name, request.Batch);
        store.Save(env.Config, manifest);
        log($"Builds of this UDE now deploy to '{request.Name}'.");
        return Outcome.Succeeded;
    }, needsInstance: false, cancellable: true);

    /// <summary>Starts the host SQL Server service (Windows asks for administrator rights).</summary>
    public static Task StartSqlServerAsync() => RunAsync("Start SQL Server", async (_, log, ct) =>
        Result(await HostSetup.StartSqlServiceAsync(log, ct).ConfigureAwait(false)), needsInstance: false);

    /// <summary>Trusts the instance's certificate for the current user (Windows asks to confirm).</summary>
    public static Task TrustCertificateAsync(string certificateFile) => RunAsync("Trust certificate", async (env, log, _) =>
    {
        log($"Trusting the certificate of {env.Instance!.HostName} for the current user. Windows asks to confirm...");
        var error = await HostSetup.TrustCertificateAsync(certificateFile).ConfigureAwait(false);
        log(error ?? "Trusted: the browser opens the AOS without a certificate warning (restart the browser if it was open).");
        return Result(error == null);
    });

    /// <summary>Adds the instance's host name to the hosts file (Windows asks for administrator rights).</summary>
    public static Task AddHostsEntryAsync() => RunAsync("Add host name", async (env, log, _) =>
        Result(await HostSetup.AddHostsEntryAsync(env.Instance!.HostName, log).ConfigureAwait(false)));

    public static Task RefreshAsync() => RunAsync("Restart AOS", async (env, log, ct) =>
        Result(await new ModelDeploymentService().RefreshAsync(env.Instance!, log, ct).ConfigureAwait(false)));

    /// <summary>
    /// Keeps the developer's Batch choice for the instance and applies it: at once when the container
    /// runs (no AOS restart), otherwise at the next Start.
    /// </summary>
    public static Task SetBatchAsync(bool enabled) => RunAsync(enabled ? "Turn Batch on" : "Turn Batch off", async (env, log, ct) =>
    {
        var instance = env.Instance!;
        var store = new EnvironmentManifestStore();
        var manifest = store.Load(env.Config);
        manifest.SetBatchWanted(instance.Name, enabled);
        store.Save(env.Config, manifest);

        var docker = new Docker.DockerRuntimeService();
        if ((await docker.EngineOsAsync().ConfigureAwait(false)).Length == 0 || await docker.StateAsync(instance.ContainerName).ConfigureAwait(false) != "running")
        {
            log($"Saved: Batch {(enabled ? "on" : "off")} for '{instance.Name}'. It applies when the container starts.");
            return Outcome.Succeeded;
        }
        return Result(await new ModelDeploymentService().SetBatchAsync(instance, enabled, log, ct).ConfigureAwait(false));
    });

    /// <summary>
    /// A clean full build without Visual Studio, with the UDE's verified compiler: nothing from an
    /// earlier (incremental) compile survives. Then deploys it, unless no instance fits.
    /// </summary>
    public static Task CleanBuildAndDeployAsync(IReadOnlyCollection<string> packages) => RunAsync("Clean full build", async (env, log, ct) =>
    {
        if (!await new Build.VerifiedModelCompiler().CompileAsync(env.Config, packages, log, ct, force: true).ConfigureAwait(false))
            return Outcome.Failed;
        if (env.Instance == null) return Outcome.Succeeded;
        var plans = DeployPlanner.Plan(env.Config, env.Instance, packages).Where(p => p.State == PackageState.ReadyToDeploy).ToList();
        if (plans.Count == 0) return Outcome.Succeeded;
        log($"Deploying the clean build of {string.Join(", ", plans.Select(p => p.Name))} to '{env.Instance.Name}'...");
        return await SyncAfterDeployAsync(Result(await new ModelDeploymentService().DeployAsync(env.Config, env.Instance, plans, log, ct).ConfigureAwait(false)), env, log, ct).ConfigureAwait(false);
    }, recordDeployment: true, needsInstance: false);

    /// <summary>Synchronizes the instance database: changed customizations, all customizations, or everything.</summary>
    public static Task SyncDatabaseAsync(SyncScope scope) => RunAsync($"Database sync ({DatabaseSync.Describe(scope)})", async (env, log, ct) =>
        Result(await new DatabaseSync().SyncAsync(env.Config, env.Instance!, scope, log, ct, ToolHost.Current.AskLargeSyncAsync).ConfigureAwait(false)));

    /// <summary>After a deploy that succeeded, when Tools &gt; Options asks for it: a partial sync of what changed.</summary>
    private static async Task<Outcome> SyncAfterDeployAsync(Outcome deployed, ActiveEnvironment env, Action<string> log, CancellationToken ct)
    {
        if (deployed != Outcome.Succeeded || !ToolHost.Current.SyncAfterDeploy || env.Instance == null) return deployed;
        log("Synchronizing the database with the changed customizations (Sync the database after each deploy is on)...");
        return Result(await new DatabaseSync().SyncAsync(env.Config, env.Instance, SyncScope.Changed, log, ct).ConfigureAwait(false));
    }

    public static Task ShowLogsAsync() => ShowLogsAsync(openOutputWindow: true);

    /// <summary>Logs the container's last 200 lines; the panel's Logs tab shows them without the Output window.</summary>
    public static Task ShowLogsAsync(bool openOutputWindow) => RunAsync("Container logs", async (env, log, _) =>
    {
        var logs = await new Docker.DockerRuntimeService().LogsAsync(env.Instance!.ContainerName, 200).ConfigureAwait(false);
        log(logs.Succeeded ? "docker logs --tail 200:\n" + logs.StandardOutput + "\n" + logs.StandardError : "Error: " + logs.Describe());
        if (openOutputWindow) await ToolHost.Current.ShowLogAsync().ConfigureAwait(false);
        return Result(logs.Succeeded);
    });

    /// <summary>
    /// Called by an automatic sync that skipped a large list: when the operation ends, the host offers to run
    /// a full sync of that instance with one click.
    /// </summary>
    public static void OfferFullSyncAfterwards(string instance, int objects)
    {
        lock (Gate) _fullSyncOffer = (instance, objects);
    }

    private static async Task OfferFullSyncAsync(string instance, int objects)
    {
        ToolHost.Current.Write($"The database of '{instance}' was not synced after the deploy: {objects} objects changed.");
        if (!await ToolHost.Current.OfferFullSyncAsync(instance, objects).ConfigureAwait(false))
        {
            Notify("Run Sync Database: Full when convenient: the deployed customizations are not in the database yet.");
            return;
        }
        var target = ActiveEnvironment.Resolve(needsInstance: true, out _)?.Instance?.Name;
        if (!string.Equals(target, instance, StringComparison.OrdinalIgnoreCase))
        {
            Notify($"The full sync was not started: this UDE now targets '{target}', not '{instance}'. Run Sync Database: Full there.");
            return;
        }
        await SyncDatabaseAsync(SyncScope.Full).ConfigureAwait(false);
    }

    /// <summary>A message outside any operation, for example what a build recorded.</summary>
    public static void Notify(string message)
    {
        ToolHost.Current.Write(message);
        if (!IsBusy) ToolHost.Current.Status(message, busy: false);
    }

    private static Task DeployCoreAsync(IReadOnlyCollection<string>? only, bool automatic) =>
        RunAsync(automatic ? "Deploy after build" : "Deploy", async (env, log, ct) =>
        {
            var instance = env.Instance!;
            var plans = DeployPlanner.Plan(env.Config, instance, only);
            foreach (var plan in plans.Where(p => p.State == PackageState.NeedsBuild))
                log("Not deployed: " + plan.Advice);

            var ready = plans.Where(p => p.State == PackageState.ReadyToDeploy).ToList();
            if (ready.Count == 0)
            {
                log(plans.Any(p => p.State == PackageState.Deployed)
                    ? $"Nothing new to deploy: '{instance.Name}' already runs the latest build."
                    : "Nothing to deploy yet: build your packages in Visual Studio first.");
                return Outcome.NothingToDo;
            }

            log($"Deploying {string.Join(", ", ready.Select(p => p.Name))} to '{instance.Name}'. The AOS restarts; this takes a few minutes.");
            return await SyncAfterDeployAsync(Result(await new ModelDeploymentService().DeployAsync(env.Config, instance, ready, log, ct).ConfigureAwait(false)), env, log, ct).ConfigureAwait(false);
        }, recordDeployment: true);

    private static Outcome Result(bool succeeded) => succeeded ? Outcome.Succeeded : Outcome.Failed;

    private static async Task RunAsync(
        string operation,
        Func<ActiveEnvironment, Action<string>, CancellationToken, Task<Outcome>> work,
        bool recordDeployment = false,
        bool needsInstance = true,
        bool cancellable = false)
    {
        lock (Gate)
        {
            if (Interlocked.Exchange(ref _busy, 1) == 1)
            {
                ToolHost.Current.Write(operation + ": another operation is still running.");
                return;
            }
        }

        // Visual Studio and the tray app share the AOS: one operation at a time across programs too.
        var crossProcess = OperationLock.TryTake(operation, out var heldBy);
        if (crossProcess == null)
        {
            Interlocked.Exchange(ref _busy, 0);
            ToolHost.Current.Write($"{operation}: another operation is running ({heldBy}). Try again when it ends.");
            ToolHost.Current.Status($"{operation}: waiting for another program ({heldBy}).", busy: false);
            return;
        }

        var outcome = Outcome.Failed;
        using var cancellation = new CancellationTokenSource();
        lock (Gate) _cancellation = cancellable ? cancellation : null;
        CurrentOperation = operation;
        StateChanged?.Invoke();
        ToolHost.Current.Status(operation + "...", busy: true);
        void Log(string message)
        {
            ToolHost.Current.Write(message);
            MessageLogged?.Invoke(message);
            var line = message.Trim();
            if (line.Length > 0) ToolHost.Current.Status($"{operation}: {line}", busy: true);
        }

        try
        {
            var environment = ActiveEnvironment.Resolve(needsInstance, out var error);
            if (environment == null)
            {
                Log(error);
                return;
            }

            outcome = await Task.Run(() => work(environment, Log, cancellation.Token)).ConfigureAwait(false);
            if (recordDeployment && outcome != Outcome.NothingToDo)
            {
                environment.Manifest.LastDeploymentUtc = DateTime.UtcNow.ToString("o");
                environment.Manifest.LastDeploymentStatus = outcome.ToString();
                new EnvironmentManifestStore().Save(environment.Config, environment.Manifest);
            }
        }
        catch (Exception ex)
        {
            Log($"{operation} failed: {ex.Message}");
            throw;
        }
        finally
        {
            LastSucceeded = outcome != Outcome.Failed;
            LastResult = outcome switch
            {
                Outcome.Succeeded => $"{operation} succeeded at {DateTime.Now:HH:mm}.",
                Outcome.NothingToDo => $"Nothing new to deploy ({DateTime.Now:HH:mm}).",
                _ => $"{operation} failed at {DateTime.Now:HH:mm}. Details in the log."
            };
            ToolHost.Current.Write(LastResult);
            ToolHost.Current.Status(LastResult, busy: false);
            if (!LastSucceeded && ToolHost.Current.OpenLogOnFailure) await ToolHost.Current.ShowLogAsync().ConfigureAwait(false);

            crossProcess.Dispose();
            HashSet<string>? pending;
            (string Instance, int Objects)? offer;
            lock (Gate)
            {
                CurrentOperation = string.Empty;
                _cancellation = null;
                Interlocked.Exchange(ref _busy, 0);
                pending = _pendingAfterBuild;
                _pendingAfterBuild = null;
                offer = _fullSyncOffer;
                _fullSyncOffer = null;
            }
            StateChanged?.Invoke();
            // A queued deploy goes first; its own sync may offer the full sync again.
            if (pending != null) ToolHost.Current.RunInBackground(() => DeployCoreAsync(pending, automatic: true), "Deploy after build");
            else if (offer is { } o) ToolHost.Current.RunInBackground(() => OfferFullSyncAsync(o.Instance, o.Objects), "Full database sync");
        }
    }
}
