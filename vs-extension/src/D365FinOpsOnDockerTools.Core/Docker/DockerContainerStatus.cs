using System;
using System.Collections.Generic;

namespace D365FinOpsOnDockerTools.Docker;

internal sealed class DockerContainerStatus
{
    public bool DockerAvailable { get; set; }
    public bool ContainerFound { get; set; }
    public string ContainerName { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    /// <summary>HEALTHCHECK status (starting, healthy, unhealthy) or empty when the image has none.</summary>
    public string Health { get; set; } = string.Empty;
    public string Image { get; set; } = string.Empty;
    public bool ExpectedMountFound { get; set; }
    public string MountSource { get; set; } = string.Empty;
    public string MountDestination { get; set; } = string.Empty;
    public List<string> Mounts { get; } = new();
    public List<string> Errors { get; } = new();
    public List<string> Warnings { get; } = new();
    public bool IsRunning => string.Equals(State, "running", StringComparison.OrdinalIgnoreCase);
}
