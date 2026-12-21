using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using D365FinOpsOnDockerTools.Build;
using D365FinOpsOnDockerTools.Docker;
using D365FinOpsOnDockerTools.Environment;
using D365FinOpsOnDockerTools.Infrastructure;

namespace D365FinOpsOnDockerTools.Deployment;

/// <summary>Folders the AOS reads at runtime; official runtime packages carry only these too.</summary>
internal static class PackageLayout
{
    public static readonly string[] RuntimeFolders = { "bin", "Descriptor", "Resources", "XppMetadata", "Reports", "AdditionalFiles" };

    /// <summary>
    /// Web resources (AxResource) of a model: &lt;Package&gt;\&lt;Model&gt;\AxResource\ResourceContent\&lt;Type&gt;\*.
    /// They are not in the runtime folders; the AOS serves them from WebRoot\Resources, where the
    /// container publishes them (see <see cref="ContainerScripts.PublishCustomResources"/>).
    /// </summary>
    public const string ResourceContent = @"AxResource\ResourceContent";

    /// <summary>Model folders of a package that carry web resources.</summary>
    public static IEnumerable<string> ModelsWithResources(string packageFolder) =>
        Directory.Exists(packageFolder)
            ? Directory.GetDirectories(packageFolder)
                .Select(Path.GetFileName)
                .Where(name => !RuntimeFolders.Contains(name, StringComparer.OrdinalIgnoreCase))
                .Where(name => Directory.Exists(Path.Combine(packageFolder, name, ResourceContent)))
            : Enumerable.Empty<string>();
}

/// <summary>
/// The fast development cycle: build on the host (Visual Studio or the verified compiler), then
/// publish the compiled packages into the instance's models\active folder (bind-mounted in the
/// container) while only the AOS app pool and Batch are stopped. The container keeps running, so a
/// deploy takes seconds plus AOS warm-up, instead of a full container restart.
/// </summary>
internal sealed class ModelDeploymentService
{
    private static readonly TimeSpan ExecTimeout = TimeSpan.FromMinutes(3);
    /// <summary>Tools &gt; Options &gt; D365 FinOps on Docker, read at each wait.</summary>
    private static TimeSpan HealthTimeout => ToolHost.Current.AosHealthTimeout;
    private readonly DockerRuntimeService _docker = new();

    public async Task<bool> DeployAsync(
        XppConfigInfo config,
        DockerInstance instance,
        IReadOnlyCollection<PackagePlan> plans,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        log($"Deploy to '{instance.Name}' ({instance.ContainerName}), UDE {config.ConfigFileName}.");

        // 1. Gates that need nothing stopped.
        var check = await Task.Run(() => new EnvironmentValidator().Validate(config, instance), cancellationToken).ConfigureAwait(false);
        check.Warnings.ForEach(w => log("Warning: " + w));
        if (!check.IsValid)
        {
            check.Errors.ForEach(e => log("Error: " + e));
            return false;
        }

        // Only recorded builds of the instance's platform reach this point (see DeployPlanner).
        var packages = new List<(string Name, string SourcePath)>();
        foreach (var plan in plans)
        {
            if (plan.Build == null || !string.Equals(plan.Build.Xppc, instance.PlatformVersion, StringComparison.OrdinalIgnoreCase))
            {
                log($"Error: {plan.Name} has no build for platform {instance.PlatformVersion}.");
                return false;
            }
            packages.Add((plan.Name, plan.SourceFolder));
            log($"  {plan.Name}: {plan.BuildText}, platform {plan.Build.Xppc}");
        }
        if (packages.Count == 0)
        {
            log("Error: nothing to deploy.");
            return false;
        }
        var names = packages.Select(p => p.Name).ToList();

        var status = await _docker.InspectAsync(instance.ContainerName, instance.ActiveModelsPath, ContainerLayout.ModelPackagesRoot).ConfigureAwait(false);
        if (!status.ContainerFound || !status.IsRunning)
        {
            status.Errors.Concat(status.Warnings).ToList().ForEach(e => log("Error: " + e));
            log("Error: start the instance first.");
            return false;
        }
        if (!status.ExpectedMountFound)
        {
            log($"Error: the container does not mount {instance.ActiveModelsPath} at {ContainerLayout.ModelPackagesRoot}.");
            log("Recreate the instance with the helper so it adds: -v \"" + instance.ActiveModelsPath + ":" + ContainerLayout.ModelPackagesRoot + "\"");
            return false;
        }

        var links = await InspectLinksAsync(instance, names, cancellationToken).ConfigureAwait(false);
        if (links == null)
        {
            log("Error: could not inspect PackagesLocalDirectory in the container.");
            return false;
        }
        var conflicts = links.Where(l => l.Value is "directory" or "otherlink").Select(l => l.Key).ToList();
        if (conflicts.Count > 0)
        {
            log("Error: these packages already exist in the instance PackagesLocalDirectory and would shadow the deployed build: " +
                string.Join(", ", conflicts) + ". Remove them from the instance snapshot with the helper.");
            return false;
        }

        // 2. Stage while the AOS keeps serving: only changed files are copied.
        log("Staging runtime folders...");
        var step = Stopwatch.StartNew();
        var stageError = await StageAsync(packages, instance.StagingModelsPath, cancellationToken).ConfigureAwait(false);
        if (stageError != null)
        {
            log("Error: " + stageError);
            return false;
        }

        // The model store is live: a build that ran while copying would leave a mixed package.
        foreach (var plan in plans)
        {
            var staged = BuildWorkspace.AssemblyIn(Path.Combine(instance.StagingModelsPath, plan.Name), plan.Name);
            if (!File.Exists(staged) || !string.Equals(BuildWorkspace.Sha256(staged), plan.Build!.AssemblySha256, StringComparison.OrdinalIgnoreCase))
            {
                log($"Error: {plan.Name} changed while it was being copied (another build?). Nothing was deployed; try again.");
                return false;
            }
        }

        // The swap below only renames folders; make room for it while the AOS still runs.
        foreach (var name in names)
        {
            var previous = Path.Combine(instance.PreviousModelsPath, name);
            if (Directory.Exists(previous)) Directory.Delete(previous, true);
        }
        Directory.CreateDirectory(instance.PreviousModelsPath);
        Directory.CreateDirectory(instance.ActiveModelsPath);
        log($"  staged in {step.Elapsed.TotalSeconds:0} s.");

        // 3. Stop only the AOS pool and Batch.
        log("Stopping the AOS app pool and Batch...");
        step.Restart();
        var stop = await _docker.ExecPowerShellAsync(instance.ContainerName, ContainerScripts.StopAos, ExecTimeout, cancellationToken).ConfigureAwait(false);
        if (!stop.Succeeded)
        {
            log("Error: could not stop the AOS: " + stop.Describe());
            await StartAndWaitAsync(instance, log, cancellationToken).ConfigureAwait(false);
            return false;
        }

        log($"  stopped in {step.Elapsed.TotalSeconds:0} s.");
        var swapped = new List<string>();
        try
        {
            step.Restart();
            // 4. Swap by renaming folders on the same volume: no file is copied while the AOS is
            //    stopped. Writing thousands of files into the bind-mounted folder took over an hour.
            foreach (var name in names)
            {
                var active = Path.Combine(instance.ActiveModelsPath, name);
                if (Directory.Exists(active))
                    Directory.Move(active, Path.Combine(instance.PreviousModelsPath, name));
                swapped.Add(name);
                Directory.Move(Path.Combine(instance.StagingModelsPath, name), active);
            }
            log($"Swapped {swapped.Count} package(s) into {instance.ActiveModelsPath} in {step.Elapsed.TotalSeconds:0} s.");

            // 5. Packages added since the container started need the initializer's link.
            var missing = names.Where(n => links[n] == "missing").ToList();
            if (missing.Count > 0)
            {
                var link = await _docker.ExecPowerShellAsync(instance.ContainerName, ContainerScripts.LinkPackages(missing), ExecTimeout, cancellationToken).ConfigureAwait(false);
                if (!link.Succeeded) throw new InvalidOperationException("could not link new packages: " + link.Describe());
                log("Linked new package(s): " + string.Join(", ", missing) + ". New tables or fields need a database sync.");
            }

            // Web resources are served from WebRoot\Resources, not from the package: publish them
            // again, so new, renamed or removed resources take effect without a container restart.
            await PublishResourcesAsync(instance, log, cancellationToken).ConfigureAwait(false);

            // 6. Start and wait for the AOS to answer.
            if (await StartAndWaitAsync(instance, log, cancellationToken).ConfigureAwait(false))
            {
                log($"Deploy finished in {clock.Elapsed.TotalSeconds:0} s. {instance.Url}");
                return true;
            }
            log("Error: the AOS did not become healthy with the new build.");
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException)
        {
            log("Error: " + ex.Message);
        }
        catch (OperationCanceledException)
        {
            log("Deploy cancelled.");
        }

        await RollbackAsync(instance, swapped, log).ConfigureAwait(false);
        return false;
    }

    /// <summary>Restarts the AOS app pool and Batch without touching any files.</summary>
    public async Task<bool> RefreshAsync(DockerInstance instance, Action<string> log, CancellationToken cancellationToken)
    {
        log($"Restarting the AOS in '{instance.Name}' ({instance.ContainerName})...");
        var stop = await _docker.ExecPowerShellAsync(instance.ContainerName, ContainerScripts.StopAos, ExecTimeout, cancellationToken).ConfigureAwait(false);
        if (!stop.Succeeded)
        {
            log("Error: could not stop the AOS: " + stop.Describe());
            return false;
        }
        return await StartAndWaitAsync(instance, log, cancellationToken).ConfigureAwait(false);
    }

    private async Task RollbackAsync(DockerInstance instance, IReadOnlyList<string> swapped, Action<string> log)
    {
        if (swapped.Count == 0)
        {
            await StartAndWaitAsync(instance, log, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        log("Rolling back to the previous build...");
        await _docker.ExecPowerShellAsync(instance.ContainerName, ContainerScripts.StopAos, ExecTimeout, CancellationToken.None).ConfigureAwait(false);
        foreach (var name in swapped)
        {
            var previous = Path.Combine(instance.PreviousModelsPath, name);
            var active = Path.Combine(instance.ActiveModelsPath, name);
            if (!Directory.Exists(previous))
            {
                log($"  {name}: new package, no previous build; the new build stays in place.");
                continue;
            }
            try
            {
                // The failed build goes back to staging, so a retry only copies what changed.
                var staging = Path.Combine(instance.StagingModelsPath, name);
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
                if (Directory.Exists(active)) Directory.Move(active, staging);
                Directory.Move(previous, active);
                log($"  {name}: restored.");
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                log($"  {name}: could not restore: {ex.Message}");
            }
        }
        await PublishResourcesAsync(instance, log, CancellationToken.None).ConfigureAwait(false);
        log(await StartAndWaitAsync(instance, log, CancellationToken.None).ConfigureAwait(false)
            ? "Rollback finished; the AOS is healthy with the previous build."
            : "Rollback finished, but the AOS is still not healthy. Check the container logs.");
    }

    /// <summary>
    /// Publishes the custom packages' web resources into the container's WebRoot. A failure is reported
    /// but does not fail the deploy: the compiled build works, only its pages, scripts and images are missing.
    /// </summary>
    public async Task<bool> PublishResourcesAsync(DockerInstance instance, Action<string> log, CancellationToken cancellationToken)
    {
        var result = await _docker.ExecPowerShellAsync(instance.ContainerName, ContainerScripts.PublishCustomResources, ExecTimeout, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            log("Warning: could not publish the web resources (AxResource): " + result.Describe());
            return false;
        }
        var published = "0";
        foreach (var line in result.StandardOutput.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split(new[] { '|' }, 2);
            if (parts.Length != 2) continue;
            if (parts[0] == "published") published = parts[1];
            else if (parts[0] == "skipped") log("Warning: web resource not published, a standard file has the same name: " + parts[1]);
        }
        log($"Published {published} web resource(s) (AxResource).");
        return true;
    }

    private async Task<bool> StartAndWaitAsync(DockerInstance instance, Action<string> log, CancellationToken cancellationToken)
    {
        var start = await _docker.ExecPowerShellAsync(instance.ContainerName, ContainerScripts.StartAos, ExecTimeout, cancellationToken).ConfigureAwait(false);
        if (!start.Succeeded)
        {
            log("Error: could not start the AOS: " + start.Describe());
            return false;
        }

        return await WaitForHealthAsync(instance, log, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Turns the Batch service on or off without restarting the AOS. Off: about 1.5 GB less memory and faster
    /// AOS restarts, but batch jobs do not run. The setting stays in the container until it is recreated.
    /// </summary>
    public async Task<bool> SetBatchAsync(DockerInstance instance, bool enabled, Action<string> log, CancellationToken cancellationToken)
    {
        log(enabled ? $"Turning Batch on in '{instance.Name}'..." : $"Turning Batch off in '{instance.Name}'...");
        var result = await _docker.ExecPowerShellAsync(instance.ContainerName, ContainerScripts.SetBatch(enabled), ExecTimeout, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            log("Error: could not change Batch: " + result.Describe());
            return false;
        }
        var state = BatchStateInfo.Parse(result.StandardOutput);
        log(state == null ? "Batch changed." : $"Batch: startup {state.StartType}, {state.Status}.");
        if (enabled) log("Batch loads the application metadata before it reports Running; this takes a few minutes. The AOS keeps running meanwhile.");
        else log("Batch jobs do not run until Batch is turned on again; run jobs interactively meanwhile.");
        return true;
    }

    /// <summary>Reads the Batch service state; null when the container cannot be asked.</summary>
    public async Task<BatchStateInfo?> GetBatchStateAsync(DockerInstance instance, CancellationToken cancellationToken)
    {
        var result = await _docker.ExecPowerShellAsync(instance.ContainerName, ContainerScripts.BatchState, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        return result.Succeeded ? BatchStateInfo.Parse(result.StandardOutput) : null;
    }

    /// <summary>
    /// Brings the environment up: Docker Desktop's Windows engine (started when it does not answer),
    /// then the instance's container (its initializer starts the AOS), then waits until the AOS answers.
    /// </summary>
    public async Task<bool> StartContainerAsync(DockerInstance instance, Action<string> log, CancellationToken cancellationToken, bool? batchWanted = null)
    {
        // The AOS needs the host SQL Server; without it the container starts but never becomes healthy.
        if (HostSetup.SqlServiceStatus() is { } sql && sql != System.ServiceProcess.ServiceControllerStatus.Running &&
            !await HostSetup.StartSqlServiceAsync(log, cancellationToken).ConfigureAwait(false))
        {
            log("Error: the environment was not started because SQL Server is not running.");
            return false;
        }

        if (!await EnsureDockerAsync(log, cancellationToken).ConfigureAwait(false)) return false;

        var state = await _docker.StateAsync(instance.ContainerName).ConfigureAwait(false);
        if (state.Length == 0)
        {
            log($"Error: container {instance.ContainerName} does not exist. Recreate the instance with the helper's New-D365FoInstance.ps1.");
            return false;
        }
        if (state == "running")
        {
            log($"Container {instance.ContainerName} is already running.");
        }
        else
        {
            log($"Starting container {instance.ContainerName}...");
            var start = await _docker.StartAsync(instance.ContainerName).ConfigureAwait(false);
            if (!start.Succeeded)
            {
                log("Error: could not start the container: " + start.Describe());
                return false;
            }
            if (batchWanted is { } wanted) await ApplyBatchPreferenceAsync(instance, wanted, log, cancellationToken).ConfigureAwait(false);
        }
        return await WaitForHealthAsync(instance, log, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Right after a container start, turns Batch off (or back on) when the container's own setting
    /// differs from the developer's: the container's initializer then skips (or starts) it.
    /// </summary>
    private async Task ApplyBatchPreferenceAsync(DockerInstance instance, bool wanted, Action<string> log, CancellationToken cancellationToken)
    {
        BatchStateInfo? state = null;
        for (var attempt = 0; attempt < 12 && state == null; attempt++)
        {
            state = await GetBatchStateAsync(instance, cancellationToken).ConfigureAwait(false);
            if (state == null) await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }
        if (state == null || state.Enabled == wanted) return;
        await SetBatchAsync(instance, wanted, log, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Stops the instance's container (the AOS, Batch and Azurite in it). Docker Desktop keeps running:
    /// other containers may use it. The database stays on the host's SQL Server and is not touched.
    /// </summary>
    public async Task<bool> StopContainerAsync(DockerInstance instance, Action<string> log, CancellationToken cancellationToken)
    {
        if ((await _docker.EngineOsAsync().ConfigureAwait(false)).Length == 0)
        {
            log("Docker is not running, so the container is already stopped.");
            return true;
        }
        var state = await _docker.StateAsync(instance.ContainerName).ConfigureAwait(false);
        if (state != "running")
        {
            log(state.Length == 0 ? $"Container {instance.ContainerName} does not exist." : $"Container {instance.ContainerName} is already stopped ({state}).");
            return state.Length > 0;
        }

        log($"Stopping container {instance.ContainerName} (up to 2 minutes for the AOS to shut down)...");
        var stop = await _docker.StopAsync(instance.ContainerName, 120).ConfigureAwait(false);
        if (!stop.Succeeded)
        {
            log("Error: could not stop the container: " + stop.Describe());
            return false;
        }
        log($"Container {instance.ContainerName} stopped; its memory is free again.");
        return true;
    }

    /// <summary>
    /// True when the Windows container engine answers; starts Docker Desktop when nothing answers. A
    /// Linux engine is reported, not switched: switching stops every Linux container on the machine.
    /// </summary>
    private async Task<bool> EnsureDockerAsync(Action<string> log, CancellationToken cancellationToken)
    {
        var os = await _docker.EngineOsAsync().ConfigureAwait(false);
        if (os == "windows") return true;
        if (os.Length > 0)
        {
            log($"Error: Docker Desktop runs {os} containers. D365 containers need Windows containers: switch with " +
                "'docker desktop engine use windows' (it stops the Linux containers) and start the environment again.");
            return false;
        }

        log("Docker does not answer; starting Docker Desktop...");
        var start = await _docker.StartDesktopAsync().ConfigureAwait(false);
        if (!start.Succeeded) log("  docker desktop start: " + start.Describe());

        var clock = Stopwatch.StartNew();
        var nextReport = TimeSpan.FromSeconds(30);
        while (clock.Elapsed < TimeSpan.FromMinutes(5))
        {
            cancellationToken.ThrowIfCancellationRequested();
            os = await _docker.EngineOsAsync().ConfigureAwait(false);
            if (os == "windows")
            {
                log($"Docker is ready after {clock.Elapsed.TotalSeconds:0} s.");
                return true;
            }
            if (os.Length > 0) return await EnsureDockerAsync(log, cancellationToken).ConfigureAwait(false);
            if (clock.Elapsed >= nextReport)
            {
                log($"  waiting for Docker ({clock.Elapsed.TotalSeconds:0} s)...");
                nextReport += TimeSpan.FromSeconds(30);
            }
            await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }
        log("Error: Docker did not answer within 5 minutes. Open Docker Desktop and check that it runs Windows containers.");
        return false;
    }

    private async Task<bool> WaitForHealthAsync(DockerInstance instance, Action<string> log, CancellationToken cancellationToken)
    {
        log("Waiting for the AOS to answer (first request warms it up)...");
        var clock = Stopwatch.StartNew();
        var nextReport = TimeSpan.FromSeconds(30);
        while (clock.Elapsed < HealthTimeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var health = await _docker.ExecPowerShellAsync(instance.ContainerName, ContainerScripts.Health, TimeSpan.FromSeconds(60), cancellationToken).ConfigureAwait(false);
            if (health.Succeeded)
            {
                log($"AOS healthy after {clock.Elapsed.TotalSeconds:0} s.");
                return true;
            }
            if (clock.Elapsed >= nextReport)
            {
                log($"  still waiting ({clock.Elapsed.TotalSeconds:0} s)...");
                nextReport += TimeSpan.FromSeconds(30);
            }
            await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }
        log($"Timeout: the AOS did not become healthy in {HealthTimeout.TotalMinutes:0} min.");
        return false;
    }

    private async Task<Dictionary<string, string>?> InspectLinksAsync(DockerInstance instance, IReadOnlyList<string> names, CancellationToken cancellationToken)
    {
        var result = await _docker.ExecPowerShellAsync(instance.ContainerName, ContainerScripts.InspectPackageLinks(names), ExecTimeout, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded) return null;

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in result.StandardOutput.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('|');
            if (parts.Length == 2) map[parts[0]] = parts[1];
        }
        return names.All(map.ContainsKey) ? map : null;
    }

    /// <summary>Mirrors only the runtime folders of each package into the staging folder.</summary>
    private static async Task<string?> StageAsync(IReadOnlyList<(string Name, string SourcePath)> packages, string stagingRoot, CancellationToken cancellationToken)
    {
        foreach (var package in packages)
        {
            var target = Path.Combine(stagingRoot, package.Name);
            Directory.CreateDirectory(target);
            foreach (var folder in PackageLayout.RuntimeFolders)
            {
                var source = Path.Combine(package.SourcePath, folder);
                var destination = Path.Combine(target, folder);
                if (Directory.Exists(source))
                {
                    var error = await Robocopy.MirrorAsync(source, destination, cancellationToken).ConfigureAwait(false);
                    if (error != null) return error;
                }
                else if (Directory.Exists(destination))
                {
                    Directory.Delete(destination, true);
                }
            }

            // Web resources live in the model folders, next to the sources; only their content is
            // staged, never the model's XML sources.
            var models = PackageLayout.ModelsWithResources(package.SourcePath).ToList();
            foreach (var model in models)
            {
                var error = await Robocopy.MirrorAsync(
                    Path.Combine(package.SourcePath, model, PackageLayout.ResourceContent),
                    Path.Combine(target, model, PackageLayout.ResourceContent),
                    cancellationToken).ConfigureAwait(false);
                if (error != null) return error;
            }

            // Drop anything else (for example from an older layout, or a model whose resources were removed).
            foreach (var extra in Directory.GetDirectories(target))
            {
                var name = Path.GetFileName(extra);
                if (!PackageLayout.RuntimeFolders.Contains(name, StringComparer.OrdinalIgnoreCase) &&
                    !models.Contains(name, StringComparer.OrdinalIgnoreCase))
                    Directory.Delete(extra, true);
            }
            foreach (var model in models)
                foreach (var extra in Directory.GetDirectories(Path.Combine(target, model)))
                    if (!string.Equals(Path.GetFileName(extra), "AxResource", StringComparison.OrdinalIgnoreCase))
                        Directory.Delete(extra, true);
        }
        return null;
    }

}
