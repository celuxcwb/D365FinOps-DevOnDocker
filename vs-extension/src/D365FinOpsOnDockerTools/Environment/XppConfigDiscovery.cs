using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;

namespace D365FinOpsOnDockerTools.Environment;

internal sealed class XppConfigDiscovery
{
    public XppConfigDiscovery(string? configDirectory = null)
    {
        ConfigDirectory = configDirectory ?? Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "Dynamics365", "XPPConfig");
    }

    public string ConfigDirectory { get; }

    public IReadOnlyList<XppConfigInfo> Discover()
    {
        var result = new List<XppConfigInfo>();
        if (!Directory.Exists(ConfigDirectory)) return result;

        foreach (var file in Directory.GetFiles(ConfigDirectory, "*.json"))
        {
            // File name: <environment>___<application version>.json
            var name = Path.GetFileName(file);
            var separator = name.IndexOf("___", StringComparison.Ordinal);
            if (separator <= 0) continue;

            try
            {
                var json = (XppConfigFile)JsonFile.Read(file, typeof(XppConfigFile));
                result.Add(new XppConfigInfo
                {
                    ConfigFileName = name,
                    EnvironmentName = name.Substring(0, separator),
                    ApplicationVersion = Path.GetFileNameWithoutExtension(name).Substring(separator + 3),
                    BusinessDatabaseName = json.BusinessDatabaseName ?? string.Empty,
                    DatabaseServer = json.DatabaseServer ?? string.Empty,
                    FrameworkDirectory = json.FrameworkDirectory ?? string.Empty,
                    ModelStoreFolder = json.ModelStoreFolder ?? string.Empty
                });
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SerializationException)
            {
                // A malformed config must not prevent other UDE configurations from loading.
            }
        }

        return result;
    }
}

[DataContract]
internal sealed class XppConfigFile
{
    [DataMember(Name = "BusinessDatabaseName")] public string? BusinessDatabaseName { get; set; }
    [DataMember(Name = "DatabaseServer")] public string? DatabaseServer { get; set; }
    [DataMember(Name = "FrameworkDirectory")] public string? FrameworkDirectory { get; set; }
    [DataMember(Name = "ModelStoreFolder")] public string? ModelStoreFolder { get; set; }
}

internal static class JsonFile
{
    /// <summary>Reads JSON with DataContractJsonSerializer, tolerating a UTF-8 BOM (PowerShell writes one).</summary>
    public static object Read(string path, Type type)
    {
        var text = File.ReadAllText(path);
        return Parse(text, type) ?? throw new SerializationException("Empty JSON document: " + path);
    }

    /// <summary>Parses one JSON document (for example a line of a .jsonl file).</summary>
    public static object? Parse(string text, Type type)
    {
        using var stream = new MemoryStream(new System.Text.UTF8Encoding(false).GetBytes(text.TrimStart('\uFEFF')));
        return new DataContractJsonSerializer(type).ReadObject(stream);
    }
}
