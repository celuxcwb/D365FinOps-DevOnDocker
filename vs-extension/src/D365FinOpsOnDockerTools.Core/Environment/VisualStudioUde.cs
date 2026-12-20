using System;
using System.IO;
using System.Linq;
using Microsoft.Win32;

namespace D365FinOpsOnDockerTools.Environment;

/// <summary>
/// The UDE configuration Visual Studio builds with: the one picked in the Dynamics 365 tools
/// (Extensions &gt; Dynamics 365 &gt; Configure metadata). The extension follows it instead of
/// keeping a selection of its own, so what is built and what is deployed cannot drift apart.
/// </summary>
internal static class VisualStudioUde
{
    private const string KeyPath = @"Software\Microsoft\Dynamics\AX7\Development\Configurations";
    private const string ValueName = "CurrentMetadataConfig";

    /// <summary>Full path of the active XPPConfig json, or empty when the D365 tools never set one.</summary>
    public static string CurrentConfigPath()
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
        return key?.GetValue(ValueName) as string ?? string.Empty;
    }

    public static XppConfigInfo? Current(out string error)
    {
        var path = CurrentConfigPath();
        if (path.Length == 0)
        {
            error = "Visual Studio has no D365 configuration yet. Pick one in Extensions > Dynamics 365 > Configure metadata.";
            return null;
        }

        var name = Path.GetFileName(path);
        var config = new XppConfigDiscovery(Path.GetDirectoryName(path)).Discover()
            .FirstOrDefault(c => string.Equals(c.ConfigFileName, name, StringComparison.OrdinalIgnoreCase));
        error = config == null ? "The D365 configuration Visual Studio uses was not found: " + path : string.Empty;
        return config;
    }
}
