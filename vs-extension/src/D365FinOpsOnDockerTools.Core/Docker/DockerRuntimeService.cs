using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using D365FinOpsOnDockerTools.Infrastructure;

namespace D365FinOpsOnDockerTools.Docker;

internal sealed class DockerRuntimeService
{
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromMinutes(2);

    /// <summary>Reads state, HEALTHCHECK status, image and mounts, and checks one expected bind mount.</summary>
    public async Task<DockerContainerStatus> InspectAsync(string containerName, string mountSource, string mountDestination)
    {
        var status = new DockerContainerStatus
        {
            ContainerName = containerName,
            MountSource = mountSource,
            MountDestination = mountDestination
        };

        if (string.IsNullOrWhiteSpace(containerName))
        {
            status.Errors.Add("No container name.");
            return status;
        }

        var version = await DockerAsync("version --format \"{{.Server.Version}}\"").ConfigureAwait(false);
        if (!version.Succeeded)
        {
            status.Errors.Add("Docker is not available: " + (version.StandardError.Length == 0 ? "daemon unreachable" : version.StandardError));
            return status;
        }

        status.DockerAvailable = true;
        // First line: state|health|image. Then one line per mount: source=>destination.
        var inspect = await DockerAsync(
            "inspect --format " + ProcessRunner.Quote(
                "{{.State.Status}}|{{if .State.Health}}{{.State.Health.Status}}{{end}}|{{.Config.Image}}{{println}}" +
                "{{range .Mounts}}{{.Source}}=>{{.Destination}}{{println}}{{end}}") +
            " " + ProcessRunner.Quote(containerName)).ConfigureAwait(false);

        if (!inspect.Succeeded)
        {
            status.Errors.Add($"Container '{containerName}' was not found or could not be inspected: {inspect.StandardError}");
            return status;
        }

        status.ContainerFound = true;
        var lines = inspect.StandardOutput.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        var header = lines.FirstOrDefault()?.Split('|') ?? Array.Empty<string>();
        status.State = header.ElementAtOrDefault(0) ?? string.Empty;
        status.Health = header.ElementAtOrDefault(1) ?? string.Empty;
        status.Image = header.ElementAtOrDefault(2) ?? string.Empty;
        status.Mounts.AddRange(lines.Skip(1));

        status.ExpectedMountFound = status.Mounts.Any(line => MountMatches(line, mountSource, mountDestination));
        if (!status.ExpectedMountFound)
            status.Errors.Add($"Expected bind mount not found: {mountSource} => {mountDestination}");

        if (!status.IsRunning)
            status.Warnings.Add("The container is not running; state: " + status.State);
        else if (string.Equals(status.Health, "unhealthy", StringComparison.OrdinalIgnoreCase))
            status.Warnings.Add("The container is running but its health check reports unhealthy.");

        return status;
    }

    /// <summary>Runs a PowerShell script inside the container. The script is passed encoded, so no quoting issues.</summary>
    public Task<ProcessResult> ExecPowerShellAsync(string containerName, string script, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes("$ProgressPreference='SilentlyContinue'\n" + script));
        return ProcessRunner.RunAsync(
            "docker",
            $"exec {ProcessRunner.Quote(containerName)} powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            timeout,
            cancellationToken);
    }

    public Task<ProcessResult> StartAsync(string containerName) =>
        DockerAsync("start " + ProcessRunner.Quote(containerName));

    /// <summary>Stops a container, giving its processes <paramref name="graceSeconds"/> to shut down.</summary>
    public Task<ProcessResult> StopAsync(string containerName, int graceSeconds) =>
        ProcessRunner.RunAsync("docker", $"stop -t {graceSeconds} {ProcessRunner.Quote(containerName)}", TimeSpan.FromSeconds(graceSeconds + 90));

    /// <summary>The engine's operating system ("windows" or "linux"); empty when no engine answers.</summary>
    public async Task<string> EngineOsAsync()
    {
        var version = await DockerAsync("version --format \"{{.Server.Os}}\"").ConfigureAwait(false);
        return version.Succeeded ? version.StandardOutput.Trim().ToLowerInvariant() : string.Empty;
    }

    /// <summary>Starts Docker Desktop (no-op when it already runs) through its own CLI.</summary>
    public Task<ProcessResult> StartDesktopAsync() =>
        ProcessRunner.RunAsync("docker", "desktop start --timeout 300", TimeSpan.FromMinutes(6));

    /// <summary>The container's state (running, exited, ...); empty when it does not exist or Docker does not answer.</summary>
    public async Task<string> StateAsync(string containerName)
    {
        var inspect = await DockerAsync("inspect --format \"{{.State.Status}}\" " + ProcessRunner.Quote(containerName)).ConfigureAwait(false);
        return inspect.Succeeded ? inspect.StandardOutput.Trim() : string.Empty;
    }

    public Task<ProcessResult> LogsAsync(string containerName, int tail) =>
        DockerAsync($"logs --tail {tail} {ProcessRunner.Quote(containerName)}");

    private static Task<ProcessResult> DockerAsync(string arguments) =>
        ProcessRunner.RunAsync("docker", arguments, ShortTimeout);

    private static bool MountMatches(string line, string source, string destination)
    {
        var parts = line.Split(new[] { "=>" }, 2, StringSplitOptions.None);
        if (parts.Length != 2 || source.Length == 0 || destination.Length == 0) return false;
        return PathEquals(parts[0], source) && PathEquals(parts[1], destination);
    }

    private static bool PathEquals(string left, string right)
    {
        static string Normalize(string path) => path.Trim().Replace('/', '\\').TrimEnd('\\');
        return string.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase);
    }
}
