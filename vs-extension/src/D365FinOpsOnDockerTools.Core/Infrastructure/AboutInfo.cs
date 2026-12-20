using System.Collections.Generic;
using System.Reflection;

namespace D365FinOpsOnDockerTools.Infrastructure;

/// <summary>What the About windows of the extension and the tray show.</summary>
internal static class AboutInfo
{
    public const string Product = "D365 FinOps on Docker";
    public const string Summary =
        "Visual Studio extension and tray app for the D365FO container helper: build in Visual Studio as usual, and the " +
        "AOS running in Docker gets what you built. Community project under the MIT license; it ships no Microsoft binaries.";

    public static string Version
    {
        get
        {
            var version = typeof(AboutInfo).Assembly.GetName().Version;
            return version == null ? "?" : $"{version.Major}.{version.Minor}.{version.Build}";
        }
    }

    public static IReadOnlyList<(string Text, string Url)> Links { get; } = new[]
    {
        ("Project site", "https://celuxcwb.github.io/D365FinOps-DevOnDocker/"),
        ("Source code on GitHub", "https://github.com/celuxcwb/D365FinOps-DevOnDocker"),
        ("Releases", "https://github.com/celuxcwb/D365FinOps-DevOnDocker/releases"),
        ("Report a problem", "https://github.com/celuxcwb/D365FinOps-DevOnDocker/issues"),
        ("License (MIT)", "https://github.com/celuxcwb/D365FinOps-DevOnDocker/blob/main/LICENSE"),
    };
}
