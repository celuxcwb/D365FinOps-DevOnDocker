namespace D365FinOpsOnDockerTools.Environment;

/// <summary>A UDE configuration from %LOCALAPPDATA%\Microsoft\Dynamics365\XPPConfig.</summary>
internal sealed class XppConfigInfo
{
    public string ConfigFileName { get; set; } = string.Empty;
    public string EnvironmentName { get; set; } = string.Empty;
    public string ApplicationVersion { get; set; } = string.Empty;
    public string BusinessDatabaseName { get; set; } = string.Empty;
    public string DatabaseServer { get; set; } = string.Empty;
    public string FrameworkDirectory { get; set; } = string.Empty;
    public string ModelStoreFolder { get; set; } = string.Empty;

    public string PackagesBinPath =>
        string.IsNullOrWhiteSpace(FrameworkDirectory)
            ? string.Empty
            : System.IO.Path.Combine(FrameworkDirectory, "bin");

    public string XppcPath =>
        string.IsNullOrWhiteSpace(PackagesBinPath)
            ? string.Empty
            : System.IO.Path.Combine(PackagesBinPath, "xppc.exe");

    /// <summary>
    /// Platform build of the UDE (for example 7.0.7996.119), read from AOSKernel.dll in the
    /// PackagesLocalDirectory bin folder. The AOS runtime in the container must match it exactly.
    /// </summary>
    public string PlatformVersion
    {
        get
        {
            var kernel = string.IsNullOrWhiteSpace(PackagesBinPath)
                ? string.Empty
                : System.IO.Path.Combine(PackagesBinPath, "AOSKernel.dll");
            if (kernel.Length == 0 || !System.IO.File.Exists(kernel)) return string.Empty;
            return System.Diagnostics.FileVersionInfo.GetVersionInfo(kernel).FileVersion ?? string.Empty;
        }
    }

    public override string ToString() => ConfigFileName;
}
