namespace D365FinOpsOnDockerTools.Infrastructure;

/// <summary>
/// Host-side folders shared with the D365FO container helper. The root comes from Tools &gt; Options &gt;
/// D365 FinOps on Docker (empty: D365FO_ROOT, as the helper reads it, else C:\D365Finops).
/// </summary>
internal static class ToolPaths
{
    public static string Root => ToolHost.Current.HelperRoot;

    /// <summary>The helper's root; it keeps history.jsonl (every run, with its parameters) here.</summary>
    public static string D365Root => Root;

    /// <summary>Per-UDE sidecar manifests and the active-environment marker.</summary>
    public static string EnvironmentsRoot => System.IO.Path.Combine(Root, "Environments");

    /// <summary>
    /// Verified build workspaces, one per application version (for example Build\2645.136), shared
    /// with the helper: pld holds junctions to the UDE packages plus the custom packages being compiled.
    /// </summary>
    public static string BuildRoot => System.IO.Path.Combine(Root, "Build");

    /// <summary>One folder per container instance, created by the helper. Each holds instance\deployment.json.</summary>
    public static string InstancesRoot => System.IO.Path.Combine(Root, "Instances");

    /// <summary>SQL Server on the host that serves the instance databases.</summary>
    public const string HostSqlServer = "localhost";

    /// <summary>The Windows service of that SQL Server: the helper uses the default instance.</summary>
    public const string HostSqlService = "MSSQLSERVER";
}

/// <summary>Paths and names inside the container, fixed by the helper's image and initializer.</summary>
internal static class ContainerLayout
{
    public const string PackagesRoot = @"C:\AOSService\PackagesLocalDirectory";

    /// <summary>
    /// Bind-mount target for the instance's models\active folder. At start the initializer links
    /// every folder found here into PackagesLocalDirectory.
    /// </summary>
    public const string ModelPackagesRoot = @"C:\AOSService\LocalModelPackages";

    public const string AppPool = "AOSService";
    public const string BatchService = "DynamicsAxBatch";
    public const string HealthScript = @"C:\D365Container\Test-AosHealth.ps1";
}
