using System.IO;
using System.Runtime.Serialization.Json;
using D365FinOpsOnDockerTools.Infrastructure;

namespace D365FinOpsOnDockerTools.Environment;

internal sealed class EnvironmentManifestStore
{
    public EnvironmentManifestStore(string? rootPath = null)
    {
        RootPath = rootPath ?? ToolPaths.EnvironmentsRoot;
    }

    public string RootPath { get; }

    public string GetManifestPath(XppConfigInfo config) =>
        Path.Combine(RootPath, Path.GetFileNameWithoutExtension(config.ConfigFileName) + ".environment.json");

    public DockerEnvironmentManifest Load(XppConfigInfo config)
    {
        var path = GetManifestPath(config);
        if (File.Exists(path))
            return (DockerEnvironmentManifest)JsonFile.Read(path, typeof(DockerEnvironmentManifest));
        return new DockerEnvironmentManifest { XppConfigFile = config.ConfigFileName };
    }

    public void Save(XppConfigInfo config, DockerEnvironmentManifest manifest)
    {
        Directory.CreateDirectory(RootPath);
        manifest.XppConfigFile = config.ConfigFileName;
        using var output = File.Create(GetManifestPath(config));
        new DataContractJsonSerializer(typeof(DockerEnvironmentManifest)).WriteObject(output, manifest);
    }
}
