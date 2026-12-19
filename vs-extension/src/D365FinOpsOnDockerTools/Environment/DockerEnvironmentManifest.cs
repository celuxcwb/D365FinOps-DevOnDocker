using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;

namespace D365FinOpsOnDockerTools.Environment;

/// <summary>
/// The few per-UDE choices a developer can change. Everything about the container itself (name,
/// URL, versions, database) comes from the helper's instance descriptor, and what to deploy comes
/// from the recorded builds, so there is nothing else to configure.
/// </summary>
[DataContract]
internal sealed class DockerEnvironmentManifest
{
    public const int CurrentSchema = 3;

    [DataMember(Order = 1)] public int SchemaVersion { get; set; } = CurrentSchema;
    [DataMember(Order = 2)] public string XppConfigFile { get; set; } = string.Empty;
    /// <summary>Only needed when several instances run the UDE's versions.</summary>
    [DataMember(Order = 3)] public string InstanceName { get; set; } = string.Empty;
    /// <summary>
    /// No longer read since 0.2.1: deploy after build is one setting in Tools &gt; Options &gt; D365 FinOps on Docker.
    /// Kept so older files still load.
    /// </summary>
    [DataMember(Order = 4)] public bool DeployAfterBuild { get; set; } = true;
    [DataMember(Order = 5)] public string LastDeploymentUtc { get; set; } = string.Empty;
    [DataMember(Order = 6)] public string LastDeploymentStatus { get; set; } = string.Empty;
    /// <summary>
    /// Instances whose Batch the developer wants off. Applied when the container is running (at once) or
    /// at its next Start; Batch is on for every other instance.
    /// </summary>
    [DataMember(Order = 7)] public List<string> BatchOffInstances { get; set; } = new();

    public bool BatchWanted(string instance) => !BatchOffInstances.Any(i => string.Equals(i, instance, StringComparison.OrdinalIgnoreCase));

    public void SetBatchWanted(string instance, bool on)
    {
        BatchOffInstances.RemoveAll(i => string.Equals(i, instance, StringComparison.OrdinalIgnoreCase));
        if (!on) BatchOffInstances.Add(instance);
    }

    // DataContractJsonSerializer does not run constructors or field initializers.
    [OnDeserializing]
    private void OnDeserializing(StreamingContext context)
    {
        SchemaVersion = CurrentSchema;
        XppConfigFile = InstanceName = LastDeploymentUtc = LastDeploymentStatus = string.Empty;
        DeployAfterBuild = true;
        BatchOffInstances = new List<string>();
    }

    [OnDeserialized]
    private void OnDeserialized(StreamingContext context)
    {
        // Schema 2 kept an explicit package list and wrote DeployAfterBuild=false by default.
        if (SchemaVersion < CurrentSchema)
        {
            DeployAfterBuild = true;
            SchemaVersion = CurrentSchema;
        }
        BatchOffInstances ??= new List<string>();
    }
}
