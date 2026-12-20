using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using D365FinOpsOnDockerTools.Environment;
using D365FinOpsOnDockerTools.Infrastructure;

namespace D365FinOpsOnDockerTools.Build;

internal static class BuildSources
{
    /// <summary>Compiled by Visual Studio into the UDE model store, recorded right after the build.</summary>
    public const string VisualStudio = "VisualStudio";
    /// <summary>Compiled by <see cref="VerifiedModelCompiler"/> in a build workspace.</summary>
    public const string VerifiedCompiler = "VerifiedCompiler";
}

/// <summary>
/// Where compiled packages come from, and which compiler produced each one.
/// <list type="bullet">
/// <item>C:\D365Finops\Build\&lt;version&gt;: the verified compiler's workspace. pld\ holds junctions to
/// the UDE's standard packages plus real folders for custom packages; logs\ holds compiler logs;
/// build-manifest.json records each build.</item>
/// <item>C:\D365Finops\Build\visual-studio-builds.json: one record per package Visual Studio built in
/// the shared model store, with the platform of the UDE active during that build.</item>
/// </list>
/// A package is deployable only while its assembly is still the one recorded, so a later build with
/// another UDE (every UDE shares the model store) invalidates the record instead of being deployed.
/// </summary>
internal sealed class BuildWorkspace
{
    public BuildWorkspace(XppConfigInfo config)
    {
        var version = config.ApplicationVersion.StartsWith("10.0.", StringComparison.Ordinal)
            ? config.ApplicationVersion.Substring(5)
            : config.ApplicationVersion;
        RootPath = Path.Combine(BuildRoot, version);
    }

    /// <summary>D365FINOPS_BUILD_ROOT moves the build folders (for example to another drive).</summary>
    public static string BuildRoot
    {
        get
        {
            var root = System.Environment.GetEnvironmentVariable("D365FINOPS_BUILD_ROOT");
            return string.IsNullOrWhiteSpace(root) ? ToolPaths.BuildRoot : root!;
        }
    }

    public static string VisualStudioManifestPath => Path.Combine(BuildRoot, "visual-studio-builds.json");

    public string RootPath { get; }
    public string PackagesPath => Path.Combine(RootPath, "pld");
    public string LogsPath => Path.Combine(RootPath, "logs");
    public string ManifestPath => Path.Combine(RootPath, "build-manifest.json");

    public BuildManifest LoadManifest() => Load(ManifestPath);
    public void SaveManifest(BuildManifest manifest) => Save(ManifestPath, manifest);

    public static BuildManifest LoadVisualStudioManifest() => Load(VisualStudioManifestPath);
    public static void SaveVisualStudioManifest(BuildManifest manifest) => Save(VisualStudioManifestPath, manifest);

    /// <summary>The folder holding the record's runtime folders (bin, XppMetadata, ...).</summary>
    public string PackageFolder(PackageBuildRecord record) =>
        record.OutputPath.Length > 0 ? record.OutputPath : Path.Combine(PackagesPath, record.Name);

    public string AssemblyPath(PackageBuildRecord record) => AssemblyIn(PackageFolder(record), record.Name);

    public string AssemblyPath(string package) => AssemblyIn(Path.Combine(PackagesPath, package), package);

    public static string AssemblyIn(string packageFolder, string package) =>
        Path.Combine(packageFolder, "bin", "Dynamics.AX." + package + ".dll");

    /// <summary>Every record of a package, newest first: the Visual Studio one and this workspace's.</summary>
    public List<PackageBuildRecord> Records(string package, string? source = null)
    {
        var records = new List<PackageBuildRecord>();
        if (source is null or BuildSources.VerifiedCompiler) records.AddRange(LoadManifest().Packages);
        if (source is null or BuildSources.VisualStudio) records.AddRange(LoadVisualStudioManifest().Packages);
        return records
            .Where(r => string.Equals(r.Name, package, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => r.BuiltUtc, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// The newest build of a package that was compiled by the given platform's xppc and whose assembly
    /// is still the one recorded. Null when there is none; <paramref name="reason"/> then explains the
    /// newest record, or that there is none.
    /// </summary>
    public PackageBuildRecord? FindVerifiedBuild(string package, string platformVersion, out string reason, string? source = null)
    {
        var records = Records(package, source);
        reason = records.Count == 0 ? "not built yet" : string.Empty;
        foreach (var record in records)
        {
            string problem;
            if (!string.Equals(record.Xppc, platformVersion, StringComparison.OrdinalIgnoreCase))
                problem = $"built with {Describe(record)}";
            else if (!IsCurrent(record))
                problem = "changed since it was built (built again outside this extension?)";
            else
            {
                reason = string.Empty;
                return record;
            }
            if (reason.Length == 0) reason = problem;
        }
        return null;
    }

    /// <summary>True while the record's assembly on disk is the one that was recorded.</summary>
    public bool IsCurrent(PackageBuildRecord record)
    {
        var assembly = AssemblyPath(record);
        return File.Exists(assembly) && string.Equals(Sha256(assembly), record.AssemblySha256, StringComparison.OrdinalIgnoreCase);
    }

    public static string Describe(PackageBuildRecord record) =>
        $"{(record.UdeConfig.Length > 0 ? record.UdeConfig.Replace(".json", string.Empty).Replace("___", " ") : "application " + record.Application)} (platform {record.Xppc})";

    public static DateTime BuiltLocal(PackageBuildRecord record) =>
        DateTime.Parse(record.BuiltUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToLocalTime();

    public static string Sha256(string path)
    {
        using var sha = SHA256.Create();
        using var stream = File.OpenRead(path);
        return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", string.Empty);
    }

    private static BuildManifest Load(string path) =>
        File.Exists(path) ? (BuildManifest)JsonFile.Read(path, typeof(BuildManifest)) : new BuildManifest();

    private static void Save(string path, BuildManifest manifest)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        using (var output = File.Create(temp))
            new DataContractJsonSerializer(typeof(BuildManifest)).WriteObject(output, manifest);
        if (File.Exists(path)) File.Replace(temp, path, null);
        else File.Move(temp, path);
    }
}

[DataContract]
internal sealed class BuildManifest
{
    [DataMember(Order = 1)] public int SchemaVersion { get; set; } = 2;
    [DataMember(Order = 2)] public List<PackageBuildRecord> Packages { get; set; } = new();

    [OnDeserializing]
    private void OnDeserializing(StreamingContext context)
    {
        SchemaVersion = 2;
        Packages = new List<PackageBuildRecord>();
    }

    public void Upsert(PackageBuildRecord record)
    {
        Packages.RemoveAll(p => string.Equals(p.Name, record.Name, StringComparison.OrdinalIgnoreCase));
        Packages.Add(record);
        Packages.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
    }
}

[DataContract]
internal sealed class PackageBuildRecord
{
    [DataMember(Order = 1)] public string Name { get; set; } = string.Empty;
    [DataMember(Order = 2)] public string Xppc { get; set; } = string.Empty;
    [DataMember(Order = 3)] public string Application { get; set; } = string.Empty;
    [DataMember(Order = 4)] public string SourceStamp { get; set; } = string.Empty;
    [DataMember(Order = 5)] public string AssemblySha256 { get; set; } = string.Empty;
    [DataMember(Order = 6)] public int Errors { get; set; }
    [DataMember(Order = 7)] public int Warnings { get; set; }
    [DataMember(Order = 8)] public string BuiltUtc { get; set; } = string.Empty;
    [DataMember(Order = 9)] public List<string> ThirdPartyAssemblies { get; set; } = new();
    /// <summary><see cref="BuildSources"/>; empty in schema 1 manifests, which only the verified compiler wrote.</summary>
    [DataMember(Order = 10)] public string Source { get; set; } = BuildSources.VerifiedCompiler;
    /// <summary>Folder with the runtime folders; empty means the workspace's pld\&lt;package&gt;.</summary>
    [DataMember(Order = 11)] public string OutputPath { get; set; } = string.Empty;
    /// <summary>The XPPConfig file active during the build.</summary>
    [DataMember(Order = 12)] public string UdeConfig { get; set; } = string.Empty;

    [OnDeserializing]
    private void OnDeserializing(StreamingContext context)
    {
        Name = Xppc = Application = SourceStamp = AssemblySha256 = BuiltUtc = OutputPath = UdeConfig = string.Empty;
        Source = BuildSources.VerifiedCompiler;
        ThirdPartyAssemblies = new List<string>();
    }
}
