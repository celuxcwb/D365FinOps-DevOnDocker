using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using D365FinOpsOnDockerTools.Deployment;
using D365FinOpsOnDockerTools.Docker;
using D365FinOpsOnDockerTools.Infrastructure;

namespace D365FinOpsOnDockerTools.Environment;

internal enum CheckState { Ok, Warning, Error }

internal sealed class ReadinessCheck
{
    public ReadinessCheck(CheckState state, string text, string? actionText = null, Func<Task>? action = null,
        string? secondActionText = null, Func<Task>? secondAction = null)
    {
        State = state;
        Text = text;
        ActionText = actionText;
        Action = action;
        SecondActionText = secondActionText;
        SecondAction = secondAction;
    }

    public CheckState State { get; }
    public string Text { get; }
    /// <summary>A one-click fix offered next to the line, such as starting the container.</summary>
    public string? ActionText { get; }
    public Func<Task>? Action { get; }
    /// <summary>A second action on the same line, such as stopping a running container.</summary>
    public string? SecondActionText { get; }
    public Func<Task>? SecondAction { get; }
}

/// <summary>
/// Everything the panel shows, read in the background: the UDE Visual Studio uses, the container
/// picked for it and its state, only the problems that exist, and what each package would deploy.
/// </summary>
internal sealed class EnvironmentSnapshot
{
    public ActiveEnvironment? Environment { get; private set; }
    public ReadinessCheck? Container { get; private set; }
    public List<ReadinessCheck> Problems { get; } = new();
    public List<PackagePlan> Packages { get; private set; } = new();
    public int ReadyCount => Packages.Count(p => p.State == PackageState.ReadyToDeploy);
    /// <summary>Null when deploy is possible; otherwise why not, shown under the disabled button.</summary>
    public string? DeployBlocker { get; private set; }
    /// <summary>The instance's Batch service; null when the container is not running or could not be asked.</summary>
    public BatchStateInfo? Batch { get; private set; }
    /// <summary>True when the container runs, false when it (or Docker) is stopped, null when unknown or missing.</summary>
    public bool? Running { get; private set; }

    /// <summary>The instance's SQL, certificate and creation details; null without an instance.</summary>
    public InstanceDetails? Details { get; private set; }
    /// <summary>The host SQL Server service: null when it is not installed or could not be read.</summary>
    public System.ServiceProcess.ServiceControllerStatus? SqlService { get; private set; }

    public static async Task<EnvironmentSnapshot> ReadAsync(Func<Task> startContainer, Func<Task> restartAos, Func<Task> stopContainer, Func<Task>? startSql = null, Func<Task>? createEnvironment = null)
    {
        var snapshot = new EnvironmentSnapshot();
        var (environment, resolveError) = await Task.Run(() => (ActiveEnvironment.Resolve(needsInstance: false, out var e), e)).ConfigureAwait(false);
        if (environment == null)
        {
            snapshot.Problems.Add(new ReadinessCheck(CheckState.Error, resolveError));
            snapshot.DeployBlocker = "Visual Studio has no usable D365 configuration";
            return snapshot;
        }

        snapshot.Environment = environment;
        var config = environment.Config;
        var instance = environment.Instance;
        // The AOS needs the host SQL Server: when its service is stopped, say so plainly (and skip the database check, which could only time out).
        snapshot.SqlService = await Task.Run(HostSetup.SqlServiceStatus).ConfigureAwait(false);
        var sqlStopped = snapshot.SqlService is { } sql && sql != System.ServiceProcess.ServiceControllerStatus.Running;
        if (sqlStopped)
        {
            snapshot.Problems.Add(new ReadinessCheck(CheckState.Error,
                $"SQL Server ({ToolPaths.HostSqlService}) is not running, so the AOS cannot reach its database. Start also starts it.",
                "Start SQL Server", startSql));
            snapshot.DeployBlocker = "SQL Server is not running";
        }
        if (instance != null) snapshot.Details = await Task.Run(() => InstanceDetails.Read(instance)).ConfigureAwait(false);

        var validation = await Task.Run(() => new EnvironmentValidator().Validate(config, instance, checkDatabase: !sqlStopped)).ConfigureAwait(false);
        foreach (var error in validation.Errors.Where(e => !e.StartsWith("No Docker", StringComparison.Ordinal)))
            snapshot.Problems.Add(new ReadinessCheck(CheckState.Error, error));
        foreach (var warning in validation.Warnings)
            snapshot.Problems.Add(new ReadinessCheck(CheckState.Warning, warning));
        if (snapshot.Problems.Any(p => p.State == CheckState.Error)) snapshot.DeployBlocker ??= "fix the problems above";

        if (instance == null && environment.NeedsChoice)
        {
            snapshot.Problems.Add(new ReadinessCheck(CheckState.Warning,
                $"Several containers run {config.ApplicationVersion}. Choose yours in 'Deploys to'; the choice is kept for this UDE."));
            snapshot.DeployBlocker ??= "choose the container first";
            return snapshot;
        }

        if (instance == null)
        {
            snapshot.Problems.Add(new ReadinessCheck(CheckState.Error,
                $"No container runs {config.ApplicationVersion} (platform {config.PlatformVersion}). Create one for this UDE, " +
                "or switch the UDE in Extensions > Dynamics 365 > Configure metadata.", "Create environment...", createEnvironment));
            snapshot.DeployBlocker ??= "there is no container for this UDE";
            return snapshot;
        }

        var status = await new DockerRuntimeService().InspectAsync(instance.ContainerName, instance.ActiveModelsPath, ContainerLayout.ModelPackagesRoot).ConfigureAwait(false);
        if (!status.DockerAvailable)
        {
            snapshot.Container = new ReadinessCheck(CheckState.Error, "Docker is not running", "Start Docker and the container", startContainer);
            snapshot.Running = false;
            snapshot.DeployBlocker ??= "Docker is not running";
        }
        else if (!status.ContainerFound)
        {
            snapshot.Container = new ReadinessCheck(CheckState.Error, $"Container {instance.ContainerName} does not exist; recreate the instance with the helper");
            snapshot.DeployBlocker ??= "the container does not exist";
        }
        else
        {
            snapshot.Running = status.IsRunning;
            snapshot.Container = !status.IsRunning
                ? new ReadinessCheck(CheckState.Warning, "Stopped", "Start", startContainer)
                : status.Health switch
                {
                    "unhealthy" => new ReadinessCheck(CheckState.Warning, "Running, but the AOS does not answer", "Restart AOS", restartAos, "Stop", stopContainer),
                    "starting" => new ReadinessCheck(CheckState.Warning, "Starting...", "Stop", stopContainer),
                    _ => new ReadinessCheck(CheckState.Ok, "Running", "Stop", stopContainer)
                };
            if (!status.ExpectedMountFound)
            {
                snapshot.Problems.Add(new ReadinessCheck(CheckState.Error,
                    $"'{instance.Name}' was created without the models folder, so it cannot receive deploys. Create a new instance with the helper's New-D365FoInstance.ps1."));
                snapshot.DeployBlocker ??= "this container cannot receive deploys";
            }
            if (!status.IsRunning) snapshot.DeployBlocker ??= "start the container first";
            else snapshot.Batch = await new ModelDeploymentService().GetBatchStateAsync(instance, System.Threading.CancellationToken.None).ConfigureAwait(false);
        }

        snapshot.Packages = await Task.Run(() => DeployPlanner.Plan(config, instance)).ConfigureAwait(false);
        if (snapshot.ReadyCount == 0)
            snapshot.DeployBlocker ??= snapshot.Packages.Any(p => p.State == PackageState.Deployed)
                ? $"'{instance.Name}' already runs your latest builds; build in Visual Studio to deploy a change"
                : "build your packages in Visual Studio first";
        return snapshot;
    }
}
