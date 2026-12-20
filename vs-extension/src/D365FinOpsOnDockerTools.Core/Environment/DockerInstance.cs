using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using D365FinOpsOnDockerTools.Infrastructure;

namespace D365FinOpsOnDockerTools.Environment;

/// <summary>
/// A container instance created by the helper: C:\D365Finops\Instances\&lt;name&gt;.
/// The extension reads the instance; it never creates or reconfigures it.
/// </summary>
internal sealed class DockerInstance
{
    public string Name { get; set; } = string.Empty;
    public string RootPath { get; set; } = string.Empty;
    public string ContainerName { get; set; } = string.Empty;
    public string HostName { get; set; } = string.Empty;
    public int HttpsPort { get; set; }
    public string ApplicationVersion { get; set; } = string.Empty;
    public string PlatformVersion { get; set; } = string.Empty;
    public string DatabaseName { get; set; } = string.Empty;
    public string ImageId { get; set; } = string.Empty;
    public string CreatedUtc { get; set; } = string.Empty;
    /// <summary>The developer's display name for the instance (<see cref="InstanceAliases"/>), or empty.</summary>
    public string Alias { get; set; } = string.Empty;

    /// <summary>The alias with the instance name, or just the name.</summary>
    public string DisplayName => Alias.Length > 0 ? $"{Alias} ({Name})" : Name;

    public string Url => HttpsPort is 0 or 443 ? $"https://{HostName}/" : $"https://{HostName}:{HttpsPort}/";

    /// <summary>Compiled custom packages for this instance: models\{staging,active,previous}\&lt;package&gt;.</summary>
    public string ModelsRoot => Path.Combine(RootPath, "models");
    public string StagingModelsPath => Path.Combine(ModelsRoot, "staging");
    /// <summary>Bind-mounted read-write at <see cref="ContainerLayout.ModelPackagesRoot"/>.</summary>
    public string ActiveModelsPath => Path.Combine(ModelsRoot, "active");
    public string PreviousModelsPath => Path.Combine(ModelsRoot, "previous");

    public override string ToString() => Alias.Length > 0
        ? $"{Alias}  ({Name}, {ApplicationVersion} / {PlatformVersion})"
        : $"{Name}  ({ContainerName}, {ApplicationVersion} / {PlatformVersion})";
}

internal sealed class DockerInstanceDiscovery
{
    public DockerInstanceDiscovery(string? instancesRoot = null)
    {
        InstancesRoot = instancesRoot ?? ToolPaths.InstancesRoot;
    }

    public string InstancesRoot { get; }

    public IReadOnlyList<DockerInstance> Discover()
    {
        var result = new List<DockerInstance>();
        if (!Directory.Exists(InstancesRoot)) return result;
        var aliases = InstanceAliases.Load();

        foreach (var directory in Directory.GetDirectories(InstancesRoot))
        {
            var file = Path.Combine(directory, "instance", "deployment.json");
            if (!File.Exists(file)) continue;
            try
            {
                var json = (InstanceDeploymentFile)JsonFile.Read(file, typeof(InstanceDeploymentFile));
                if (string.IsNullOrWhiteSpace(json.Container)) continue;
                result.Add(new DockerInstance
                {
                    Name = Path.GetFileName(directory),
                    RootPath = directory,
                    ContainerName = json.Container!,
                    HostName = json.HostName ?? string.Empty,
                    HttpsPort = json.HttpsPort ?? 0,
                    ApplicationVersion = json.Application ?? string.Empty,
                    PlatformVersion = json.Platform ?? string.Empty,
                    DatabaseName = json.Database ?? string.Empty,
                    ImageId = json.ImageId ?? string.Empty,
                    CreatedUtc = json.CreatedUtc ?? string.Empty,
                    Alias = aliases.TryGetValue(Path.GetFileName(directory), out var alias) ? alias : string.Empty
                });
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SerializationException)
            {
                // Skip instances whose descriptor cannot be read.
            }
        }

        return result;
    }

    public DockerInstance? Find(string name)
    {
        foreach (var instance in Discover())
            if (string.Equals(instance.Name, name, StringComparison.OrdinalIgnoreCase))
                return instance;
        return null;
    }
}

/// <summary>The fields of instance\deployment.json the extension needs. Secrets and tenant data are not read.</summary>
[DataContract]
internal sealed class InstanceDeploymentFile
{
    [DataMember(Name = "container")] public string? Container { get; set; }
    [DataMember(Name = "hostname")] public string? HostName { get; set; }
    [DataMember(Name = "httpsPort")] public int? HttpsPort { get; set; }
    [DataMember(Name = "application")] public string? Application { get; set; }
    [DataMember(Name = "platform")] public string? Platform { get; set; }
    [DataMember(Name = "database")] public string? Database { get; set; }
    [DataMember(Name = "imageId")] public string? ImageId { get; set; }
    [DataMember(Name = "createdUtc")] public string? CreatedUtc { get; set; }
}
