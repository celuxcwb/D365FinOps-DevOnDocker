using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace D365FinOpsOnDockerTools;

/// <summary>
/// Tools &gt; Options &gt; D365 FinOps on Docker &gt; General. The few preferences that do not depend on the UDE
/// or the container; Visual Studio stores them per user. Read anywhere through <see cref="Settings"/>.
/// </summary>
[ComVisible(true)]
[Guid("5B0D1E6C-7C1F-4F0B-9D6A-3C2E8F4A1B70")]
public sealed class ExtensionOptions : DialogPage
{
    public const int MinHealthTimeoutMinutes = 2;
    public const int MaxHealthTimeoutMinutes = 60;

    [Category("Deploy")]
    [DisplayName("Deploy after each successful build")]
    [Description("After a successful build in Visual Studio, publish the packages it compiled to the container of the current UDE. " +
                 "The same switch as the check box in the D365 Docker panel and Extensions > Dynamics 365 > Docker.")]
    [DefaultValue(true)]
    public bool DeployAfterBuild { get; set; } = true;

    [Category("Deploy")]
    [DisplayName("Sync the database after each deploy")]
    [Description("After a successful deploy, synchronize the tables and views of the deployed customizations that changed since the " +
                 "database's last sync (a partial sync, much faster than a full one). Off: sync from Extensions > Dynamics 365 > Docker or the panel.")]
    [DefaultValue(false)]
    public bool SyncAfterDeploy { get; set; }

    [Category("Deploy")]
    [DisplayName("Parallel full database sync")]
    [Description("Pass -enableParallelSync to SyncEngine in a full sync: its workers run in parallel where they can " +
                 "(measured: 21 instead of 25 minutes). Turn it off if a full sync fails with it.")]
    [DefaultValue(true)]
    public bool ParallelFullSync { get; set; } = true;

    [Category("Deploy")]
    [DisplayName("AOS health timeout (minutes)")]
    [Description("How long a deploy, Restart AOS or Start waits for the AOS to answer before it reports a failure (a deploy then rolls back). " +
                 "Raise it on machines with little memory. 2 to 60; default 10.")]
    [DefaultValue(10)]
    public int AosHealthTimeoutMinutes { get; set; } = 10;

    [Category("Deploy")]
    [DisplayName("Open the Output window when an operation fails")]
    [Description("Brings the 'D365 FinOps on Docker' Output pane to the front when a deploy, build or restart fails. " +
                 "The status bar and the panel show the result either way.")]
    [DefaultValue(true)]
    public bool OpenOutputOnFailure { get; set; } = true;

    [Category("Helper")]
    [DisplayName("Helper root folder")]
    [Description("Where the container helper keeps instances, builds and caches. Empty: the D365FO_ROOT environment variable " +
                 "(as the helper uses it), else C:\\D365Finops. Must be the same folder the helper uses.")]
    [DefaultValue("")]
    public string HelperRoot { get; set; } = string.Empty;

    [Category("Helper")]
    [DisplayName("Helper scripts folder")]
    [Description("The folder of the container helper's scripts (the one with New-D365FoInstance.ps1), used by Create environment. " +
                 "Empty: the D365FO_HELPER environment variable, else the usual clone locations. Create environment asks when it finds none.")]
    [DefaultValue("")]
    public string HelperScriptsFolder { get; set; } = string.Empty;

    protected override void OnApply(PageApplyEventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var root = (HelperRoot ?? string.Empty).Trim();
        if (root.Length > 0 && !Directory.Exists(Path.Combine(root, "Instances")))
        {
            VsShellUtilities.ShowMessageBox(Site, $"'{root}' is not a helper root: it has no Instances folder. Leave it empty to use the default.",
                "D365 FinOps on Docker", OLEMSGICON.OLEMSGICON_WARNING, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
            e.ApplyBehavior = ApplyKind.CancelNoNavigate;
            return;
        }
        HelperRoot = root;
        AosHealthTimeoutMinutes = Math.Max(MinHealthTimeoutMinutes, Math.Min(MaxHealthTimeoutMinutes, AosHealthTimeoutMinutes));
        base.OnApply(e);
    }
}

/// <summary>Current option values from any thread, with the defaults before the package has loaded the page.</summary>
internal static class Settings
{
    private static ExtensionOptions? _page;

    /// <summary>Called once on the UI thread by the package.</summary>
    public static void Attach(ExtensionOptions page) => _page = page;

    public static bool DeployAfterBuild => _page?.DeployAfterBuild ?? true;
    public static bool OpenOutputOnFailure => _page?.OpenOutputOnFailure ?? true;
    public static bool SyncAfterDeploy => _page?.SyncAfterDeploy ?? false;
    public static bool ParallelFullSync => _page?.ParallelFullSync ?? true;

    /// <summary>Changes the sync-after-deploy switch (panel) and saves it like the Options page does.</summary>
    public static void SetSyncAfterDeploy(bool value)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (_page == null) return;
        _page.SyncAfterDeploy = value;
        _page.SaveSettingsToStorage();
    }

    public static TimeSpan AosHealthTimeout => TimeSpan.FromMinutes(Math.Max(ExtensionOptions.MinHealthTimeoutMinutes,
        Math.Min(ExtensionOptions.MaxHealthTimeoutMinutes, _page?.AosHealthTimeoutMinutes ?? 10)));

    /// <summary>Options value, else D365FO_ROOT (the helper's variable), else C:\D365Finops.</summary>
    public static string HelperRoot
    {
        get
        {
            var configured = _page?.HelperRoot?.Trim();
            if (!string.IsNullOrEmpty(configured)) return configured!;
            return Infrastructure.ToolHost.DefaultHelperRoot();
        }
    }

    public static string HelperScriptsFolder => _page?.HelperScriptsFolder?.Trim() ?? string.Empty;

    /// <summary>Keeps the helper scripts folder chosen in Create environment.</summary>
    public static void SetHelperScriptsFolder(string folder)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (_page == null || string.Equals(_page.HelperScriptsFolder, folder, StringComparison.OrdinalIgnoreCase)) return;
        _page.HelperScriptsFolder = folder;
        _page.SaveSettingsToStorage();
    }

    /// <summary>Changes the deploy-after-build switch (panel, menu) and saves it like the Options page does.</summary>
    public static void SetDeployAfterBuild(bool value)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (_page == null) return;
        _page.DeployAfterBuild = value;
        _page.SaveSettingsToStorage();
    }
}
