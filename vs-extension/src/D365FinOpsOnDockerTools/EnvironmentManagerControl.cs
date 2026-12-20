using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using D365FinOpsOnDockerTools.Build;
using D365FinOpsOnDockerTools.Deployment;
using D365FinOpsOnDockerTools.Environment;
using D365FinOpsOnDockerTools.Infrastructure;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;

namespace D365FinOpsOnDockerTools;

/// <summary>
/// The D365 Docker tool window, laid out like Visual Studio's own: a toolbar with the actions, one
/// line saying where builds go, and tabs for the details. Nothing to set up: it follows the UDE
/// Visual Studio builds with and the container chosen for it. The extension never creates or
/// reconfigures instances or databases; the helper does.
/// </summary>
internal sealed class EnvironmentManagerControl : UserControl
{
    private static readonly Brush OkBrush = Frozen(Color.FromRgb(0x3F, 0xA9, 0x5F));
    private static readonly Brush WarningBrush = Frozen(Color.FromRgb(0xD8, 0x9B, 0x14));
    private static readonly Brush ErrorBrush = Frozen(Color.FromRgb(0xE0, 0x4F, 0x4F));
    private const int MaxLogLines = 2000;

    // Toolbar
    private readonly Button _start = ToolButton("▶", "Start", "Starts Docker Desktop when needed, then the container, and waits until the AOS answers.");
    private readonly Button _stop = ToolButton("■", "Stop", "Stops the container and frees its memory. Docker Desktop keeps running; the database is not touched.");
    private readonly Button _restart = ToolButton("↻", "Restart AOS", "Restarts only the AOS web app and Batch (when it is on) in the container; no files change.");
    private readonly Button _deploy = ToolButton("⇪", "Deploy", "Publishes the newest build of each package that the container does not run yet. The AOS restarts; if it does not come back, the previous build is restored.");
    private readonly Button _refresh = ToolButton("⟳", null, "Reads the state again.");
    private readonly Button _browser = ToolButton("🌐", null, "Opens the AOS in the browser.");
    private readonly Button _cancel = ToolButton("✕", "Cancel", "Stops creating the environment. What was downloaded is kept, so creating it again goes faster.");

    // Target line
    private readonly ComboBox _instanceSelector = new() { MinWidth = 200, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _instanceName = new() { FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _state = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _ude = new() { Opacity = 0.75, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ProgressBar _progress = new() { Height = 2, IsIndeterminate = true, Visibility = Visibility.Hidden };
    private readonly TextBlock _activity = new() { TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(8, 2, 8, 4) };

    // Tabs
    private readonly StackPanel _tabStrip = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 2, 6, 0) };
    private readonly ContentControl _tabContent = new();
    private readonly List<(TextBlock Header, Border Underline, UIElement Content)> _tabs = new();

    // Status tab
    private readonly StackPanel _problems = new();
    private readonly Grid _packages = new() { Margin = new Thickness(0, 4, 0, 0) };
    private readonly StackPanel _advice = new() { Margin = new Thickness(0, 4, 0, 0) };
    private readonly TextBlock _deployBlocker = new() { Opacity = 0.75, Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };

    // Environment tab
    private readonly StackPanel _details = new();
    private readonly CheckBox _batch = new() { Content = "Run Batch in this container", VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _batchState = new() { Opacity = 0.75, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };

    private readonly Button _create = new() { Content = "Create environment...", Padding = new Thickness(10, 3, 10, 3), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) };

    // Build & deploy tab
    private readonly CheckBox _deployAfterBuild = new() { Content = "Deploy automatically after each successful build" };
    private readonly CheckBox _syncAfterDeploy = new() { Content = "Sync the changed customizations after each deploy" };
    private readonly TextBlock _lastSync = new() { Opacity = 0.75, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };

    // Logs tab
    private readonly TextBox _log = new()
    {
        IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, BorderThickness = new Thickness(0),
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        FontFamily = new FontFamily("Consolas"), Padding = new Thickness(6)
    };

    private readonly List<FrameworkElement> _busySensitive = new();
    private EnvironmentSnapshot? _snapshot;
    private int _refreshVersion;
    private bool _loading;

    public EnvironmentManagerControl()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        SetResourceReference(FontFamilyProperty, VsFonts.EnvironmentFontFamilyKey);
        SetResourceReference(FontSizeProperty, VsFonts.EnvironmentFontSizeKey);
        Content = BuildLayout();
        Loaded += (_, _) => RefreshStatus();
        IsVisibleChanged += (_, e) => { if ((bool)e.NewValue) RefreshStatus(); };
        DeploymentRunner.StateChanged += OnRunnerStateChanged;
        DeploymentRunner.MessageLogged += OnRunnerMessage;
        VisualStudioBuildEventCoordinator.BuildRecorded += OnBuildRecorded;
        Unloaded += (_, _) =>
        {
            DeploymentRunner.StateChanged -= OnRunnerStateChanged;
            DeploymentRunner.MessageLogged -= OnRunnerMessage;
            VisualStudioBuildEventCoordinator.BuildRecorded -= OnBuildRecorded;
        };
    }

    // ----- layout -------------------------------------------------------------------------

    private UIElement BuildLayout()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var root = new DockPanel();

        // Toolbar, as in Visual Studio's own tool windows.
        var toolbar = new Border { Padding = new Thickness(4, 2, 4, 2) };
        toolbar.SetResourceReference(Border.BackgroundProperty, EnvironmentColors.CommandBarGradientBeginBrushKey);
        var tools = new StackPanel { Orientation = Orientation.Horizontal };
        _start.Click += (_, _) => SafeFireAndForget.Run(DeploymentRunner.StartEnvironmentAsync, "Start environment");
        _stop.Click += (_, _) => SafeFireAndForget.Run(DeploymentRunner.StopEnvironmentAsync, "Stop environment");
        _restart.Click += (_, _) => SafeFireAndForget.Run(DeploymentRunner.RefreshAsync, "Restart AOS");
        _deploy.Click += (_, _) => SafeFireAndForget.Run(DeploymentRunner.DeployAsync, "Deploy");
        _refresh.Click += (_, _) => RefreshStatus();
        _browser.Click += (_, _) => OpenBrowser();
        _cancel.Click += (_, _) => DeploymentRunner.Cancel();
        _cancel.Visibility = Visibility.Collapsed;
        foreach (var button in new[] { _start, _stop, _restart }) tools.Children.Add(button);
        tools.Children.Add(Separator());
        tools.Children.Add(_deploy);
        tools.Children.Add(Separator());
        tools.Children.Add(_refresh);
        tools.Children.Add(_browser);
        tools.Children.Add(_cancel);
        toolbar.Child = tools;
        DockPanel.SetDock(toolbar, Dock.Top);
        root.Children.Add(toolbar);

        // Where builds go: the instance, its state, and the UDE behind it.
        var target = new DockPanel { Margin = new Thickness(8, 6, 8, 2), LastChildFill = true };
        var deploysTo = new TextBlock { Text = "Deploys to", Opacity = 0.75, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(deploysTo, Dock.Left);
        target.Children.Add(deploysTo);
        Themed(_instanceSelector, VsResourceKeys.ComboBoxStyleKey);
        _instanceSelector.SelectionChanged += (_, _) => OnInstanceChosen();
        _instanceSelector.ToolTip = "The container created by the helper for exactly these versions. Builds of another platform are never deployed to it.";
        foreach (var element in new UIElement[] { _instanceSelector, _instanceName, _state })
        {
            DockPanel.SetDock(element, Dock.Left);
            target.Children.Add(element);
        }
        _ude.Margin = new Thickness(12, 0, 0, 0);
        _ude.ToolTip = "The D365 configuration (UDE) Visual Studio builds with. Change it in Extensions > Dynamics 365 > Configure Metadata.";
        target.Children.Add(_ude);
        DockPanel.SetDock(target, Dock.Top);
        root.Children.Add(target);

        DockPanel.SetDock(_activity, Dock.Top);
        root.Children.Add(_activity);
        DockPanel.SetDock(_progress, Dock.Top);
        root.Children.Add(_progress);

        AddTab("Status", Scroll(StatusTab()));
        AddTab("Environment", Scroll(EnvironmentTab()));
        AddTab("Build & deploy", Scroll(BuildTab()));
        AddTab("Logs", LogsTab());
        var strip = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Child = _tabStrip };
        strip.SetResourceReference(Border.BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);
        DockPanel.SetDock(strip, Dock.Top);
        root.Children.Add(strip);
        root.Children.Add(_tabContent);
        SelectTab(0);
        return root;
    }

    private UIElement StatusTab()
    {
        var panel = new StackPanel { Margin = new Thickness(10, 8, 10, 10) };
        panel.Children.Add(_problems);
        _packages.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MinWidth = 150 });
        _packages.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MinWidth = 220 });
        _packages.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        panel.Children.Add(_packages);
        panel.Children.Add(_advice);
        panel.Children.Add(_deployBlocker);
        return panel;
    }

    private UIElement EnvironmentTab()
    {
        var panel = new StackPanel { Margin = new Thickness(10, 0, 10, 10) };
        panel.Children.Add(_details);

        panel.Children.Add(Heading("Batch"));
        var batch = new WrapPanel();
        Themed(_batch, VsResourceKeys.CheckBoxStyleKey);
        _batch.ToolTip = "Off: about 1.5 GB less memory and faster AOS restarts, but batch jobs do not run. Kept for this instance: " +
                         "applied at once when the container runs, otherwise when it starts.";
        _batch.Click += (_, _) =>
        {
            var on = _batch.IsChecked == true;
            SafeFireAndForget.Run(() => DeploymentRunner.SetBatchAsync(on), on ? "Turn Batch on" : "Turn Batch off");
        };
        _busySensitive.Add(_batch);
        batch.Children.Add(_batch);
        batch.Children.Add(_batchState);
        panel.Children.Add(batch);

        panel.Children.Add(Heading("Another environment"));
        panel.Children.Add(Note("Creates a new container for this UDE with the helper's New-D365FoInstance.ps1, for example with a copy of another database."));
        _create.Click += (_, _) => { ThreadHelper.ThrowIfNotOnUIThread(); CreateEnvironment(); };
        Themed(_create, VsResourceKeys.ButtonStyleKey);
        panel.Children.Add(_create);
        return panel;
    }

    private UIElement BuildTab()
    {
        var panel = new StackPanel { Margin = new Thickness(10, 8, 10, 10) };
        Themed(_deployAfterBuild, VsResourceKeys.CheckBoxStyleKey);
        _deployAfterBuild.ToolTip = "After a successful build in Visual Studio, publish what it compiled to the container. Same setting as Tools > Options > D365 FinOps on Docker.";
        _deployAfterBuild.Click += (_, _) => { ThreadHelper.ThrowIfNotOnUIThread(); Settings.SetDeployAfterBuild(_deployAfterBuild.IsChecked == true); };
        panel.Children.Add(_deployAfterBuild);
        panel.Children.Add(Note("A build with no change deploys nothing, so the AOS is not restarted for it."));

        panel.Children.Add(Heading("Clean full build"));
        panel.Children.Add(Note("Visual Studio builds are incremental. A clean full build compiles the solution's packages from scratch with the UDE's own " +
                                "compiler, in a separate folder, so nothing left by earlier builds survives; then it deploys them. Slower than a Visual Studio build."));
        var clean = new Button { Content = "Clean full build and deploy", Padding = new Thickness(10, 3, 10, 3), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) };
        Themed(clean, VsResourceKeys.ButtonStyleKey);
        clean.Click += (_, _) => CleanBuild();
        _busySensitive.Add(clean);
        panel.Children.Add(clean);

        panel.Children.Add(Heading("Database sync"));
        panel.Children.Add(Note("New tables, fields and views reach the database with a sync. Changed customizations syncs only the deployed " +
                                "tables and views that changed since this database's last sync (an extension syncs its base object): usually minutes. " +
                                "A full sync covers the whole application (about 25 minutes); it is needed after a platform update or when objects were removed."));
        Themed(_syncAfterDeploy, VsResourceKeys.CheckBoxStyleKey);
        _syncAfterDeploy.ToolTip = "After a successful deploy, sync the changed customizations. Same setting as Tools > Options > D365 FinOps on Docker.";
        _syncAfterDeploy.Click += (_, _) => { ThreadHelper.ThrowIfNotOnUIThread(); Settings.SetSyncAfterDeploy(_syncAfterDeploy.IsChecked == true); };
        _syncAfterDeploy.Margin = new Thickness(0, 4, 0, 0);
        panel.Children.Add(_syncAfterDeploy);
        var syncRow = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        foreach (var (label, run) in new (string, Func<Task>)[]
                 {
                     ("Sync changed customizations", () => DeploymentRunner.SyncDatabaseAsync(SyncScope.Changed)),
                     ("Sync all customizations", () => DeploymentRunner.SyncDatabaseAsync(SyncScope.AllCustom)),
                     ("Full sync...", DockerCommands.FullSyncAsync)
                 })
        {
            var button = new Button { Content = label, Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(0, 0, 6, 4) };
            Themed(button, VsResourceKeys.ButtonStyleKey);
            button.Click += (_, _) => SafeFireAndForget.Run(run, "Database sync");
            _busySensitive.Add(button);
            syncRow.Children.Add(button);
        }
        panel.Children.Add(syncRow);
        panel.Children.Add(_lastSync);

        panel.Children.Add(Heading("More settings"));
        panel.Children.Add(Link("Tools > Options > D365 FinOps on Docker", () => SafeFireAndForget.Run(async () =>
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (Package.GetGlobalService(typeof(EnvDTE.DTE)) is EnvDTE.DTE dte) dte.ExecuteCommand("Tools.Options", "D365 FinOps on Docker.General");
        }, "Open options")));
        return panel;
    }

    private UIElement LogsTab()
    {
        var panel = new DockPanel();
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 4, 6, 4) };
        var containerLogs = ToolButton(null, "Container logs", "Adds the last 200 lines of the container log.");
        containerLogs.Click += (_, _) => SafeFireAndForget.Run(() => DeploymentRunner.ShowLogsAsync(openOutputWindow: false), "Container logs");
        _busySensitive.Add(containerLogs);
        var clear = ToolButton(null, "Clear", null);
        clear.Click += (_, _) => _log.Clear();
        var output = ToolButton(null, "Output window", "The same messages, kept in the Output window's D365 FinOps on Docker pane.");
        output.Click += (_, _) => SafeFireAndForget.Run(OutputLog.ActivateAsync, "Show log");
        bar.Children.Add(containerLogs);
        bar.Children.Add(clear);
        bar.Children.Add(output);
        DockPanel.SetDock(bar, Dock.Top);
        panel.Children.Add(bar);
        _log.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        _log.SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        panel.Children.Add(_log);
        return panel;
    }

    private void AddTab(string title, UIElement content)
    {
        var index = _tabs.Count;
        var header = new TextBlock { Text = title, Margin = new Thickness(8, 4, 8, 3) };
        var underline = new Border { Height = 2 };
        underline.SetResourceReference(Border.BackgroundProperty, EnvironmentColors.ControlLinkTextBrushKey);
        var tab = new StackPanel { Cursor = Cursors.Hand, Background = Brushes.Transparent };
        tab.Children.Add(header);
        tab.Children.Add(underline);
        tab.MouseLeftButtonUp += (_, _) => SelectTab(index);
        _tabStrip.Children.Add(tab);
        _tabs.Add((header, underline, content));
    }

    private void SelectTab(int index)
    {
        for (var i = 0; i < _tabs.Count; i++)
        {
            _tabs[i].Header.FontWeight = i == index ? FontWeights.SemiBold : FontWeights.Normal;
            _tabs[i].Header.Opacity = i == index ? 1 : 0.75;
            _tabs[i].Underline.Visibility = i == index ? Visibility.Visible : Visibility.Hidden;
        }
        _tabContent.Content = _tabs[index].Content;
    }

    // ----- reading the state --------------------------------------------------------------

    private void RefreshStatus()
    {
        var version = ++_refreshVersion;
        if (_snapshot == null) _ude.Text = "checking...";
        UpdateActions();

        SafeFireAndForget.Run(async () =>
        {
            var snapshot = await EnvironmentSnapshot.ReadAsync(
                () => { SafeFireAndForget.Run(DeploymentRunner.StartEnvironmentAsync, "Start environment"); return Task.CompletedTask; },
                () => { SafeFireAndForget.Run(DeploymentRunner.RefreshAsync, "Restart AOS"); return Task.CompletedTask; },
                () => { SafeFireAndForget.Run(DeploymentRunner.StopEnvironmentAsync, "Stop environment"); return Task.CompletedTask; },
                () => { SafeFireAndForget.Run(DeploymentRunner.StartSqlServerAsync, "Start SQL Server"); return Task.CompletedTask; },
                () => { CreateEnvironment(); return Task.CompletedTask; }).ConfigureAwait(false);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (version != _refreshVersion) return; // a newer refresh replaced this one
            _snapshot = snapshot;
            Show(snapshot);
            UpdateActions();
        }, "Read environment status");
    }

    private void Show(EnvironmentSnapshot snapshot)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var environment = snapshot.Environment;
        var config = environment?.Config;
        _ude.Text = config == null ? string.Empty : $"UDE {config.EnvironmentName} · {config.ApplicationVersion} · platform {config.PlatformVersion}";

        _loading = true;
        var candidates = environment?.Candidates ?? Array.Empty<DockerInstance>();
        _instanceSelector.ItemsSource = candidates;
        _instanceSelector.SelectedItem = environment?.Instance;
        _instanceSelector.Visibility = candidates.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        _loading = false;

        var instance = environment?.Instance;
        _instanceName.Text = candidates.Count <= 1 ? instance?.DisplayName ?? string.Empty : string.Empty;
        _instanceName.ToolTip = instance == null ? null : $"Instance {instance.Name}, container {instance.ContainerName}";
        _instanceName.Visibility = _instanceName.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        _state.Children.Clear();
        if (instance == null)
            _state.Children.Add(environment?.NeedsChoice == true
                ? Status(CheckState.Warning, "choose the container you work with")
                : Status(CheckState.Error, "no container for this UDE"));
        else if (snapshot.Container is { } container)
            _state.Children.Add(Status(container.State, container.Text));

        _problems.Children.Clear();
        foreach (var problem in snapshot.Problems)
            _problems.Children.Add(Line(problem.State, problem.Text, problem.Action is { } fix ? (problem.ActionText ?? "Fix", () => fix()) : null));

        ShowPackages(snapshot, instance);
        ShowDetails(snapshot, environment, instance);
        ShowBatch(snapshot, environment, instance);
        _deployAfterBuild.IsChecked = Settings.DeployAfterBuild;
        _syncAfterDeploy.IsChecked = Settings.SyncAfterDeploy;
        _lastSync.Text = instance == null ? string.Empty : $"Last sync of '{instance.Name}' by this extension: {SyncStateStore.LastSyncText(instance)}";
        _busySensitive.RemoveAll(element => element.Parent == null); // links of the previous refresh
    }

    /// <summary>
    /// What the instance was built from and connects to, in sections. Read only: values come from the helper's
    /// files (never a password), and only the host-side fixes (SQL service, certificate, hosts) are offered.
    /// </summary>
    private void ShowDetails(EnvironmentSnapshot snapshot, ActiveEnvironment? environment, DockerInstance? instance)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _details.Children.Clear();
        if (instance == null)
        {
            _details.Children.Add(Note(environment?.NeedsChoice == true ? "Choose the container in 'Deploys to'." : "There is no container for this UDE."));
            return;
        }
        var d = snapshot.Details;

        var container = DetailSection("Container");
        AddDetail(container, "Instance", Text(instance.Name));
        var rename = Link("Rename...", () => { ThreadHelper.ThrowIfNotOnUIThread(); RenameInstance(instance); });
        rename.Margin = new Thickness(10, 0, 0, 0);
        rename.ToolTip = "Gives the instance a display name for the panel and the tray. The container, folder, volume and database keep their names.";
        AddDetail(container, "Display name", Row(Text(instance.Alias.Length > 0 ? instance.Alias : "-"), rename));
        AddDetail(container, "Container", Text(instance.ContainerName));
        AddDetail(container, "Image", Text(d == null || d.Image.Length == 0 ? "-" : ShortImage(d.Image)), d?.Image);
        if (d != null && d.Sync.Length > 0) AddDetail(container, "Database sync at creation", Text(d.Sync));
        if (TryLocalTime(instance.CreatedUtc) is { } created) AddDetail(container, "Created", Text(created));

        var database = DetailSection("Database");
        var sqlState = snapshot.SqlService switch
        {
            null => Status(null, "service not found on this machine"),
            System.ServiceProcess.ServiceControllerStatus.Running => Status(CheckState.Ok, "running"),
            { } other => Status(CheckState.Error, other.ToString().ToLowerInvariant())
        };
        var sqlRow = Row(Text(ToolPaths.HostSqlServer + (d is { SqlServer.Length: > 0 } ? $"  (the container uses {d.SqlServer})" : string.Empty) + "  ·  "), sqlState);
        if (snapshot.SqlService is { } s && s != System.ServiceProcess.ServiceControllerStatus.Running)
            sqlRow.Children.Add(BusyLink("Start SQL Server", () => SafeFireAndForget.Run(DeploymentRunner.StartSqlServerAsync, "Start SQL Server"),
                "Starts the SQL Server service. Windows asks for administrator rights."));
        AddDetail(database, "SQL Server", sqlRow, $"Service {ToolPaths.HostSqlService} on this machine. The container reaches it through the Docker host address.");
        AddDetail(database, "Database", Text(instance.DatabaseName.Length == 0 ? "-" : instance.DatabaseName));
        AddDetail(database, "Copied from", Text(d == null ? "-" : d.SourceDatabase.Length == 0 ? "Microsoft's official empty database (Empty Data)" : d.SourceDatabase),
            "The database the helper copied when it created the instance (New-D365FoInstance -SourceDatabase).");
        AddDetail(database, "SQL login", Text(d == null || d.SqlLogin.Length == 0 ? "-" : d.SqlLogin + "  (password kept by the helper)"));

        var web = DetailSection("Address and certificate");
        AddDetail(web, "Address", instance.HostName.Length == 0 ? Text("-") : Link(instance.Url, OpenBrowser));
        if (instance.HostName.Length > 0 && d != null)
        {
            var resolves = Row(d.HostResolvesLocally ? Status(CheckState.Ok, "points to this machine") : Status(CheckState.Error, "not in the hosts file"));
            if (!d.HostResolvesLocally)
                resolves.Children.Add(BusyLink("Add to hosts file", () => SafeFireAndForget.Run(DeploymentRunner.AddHostsEntryAsync, "Add host name"),
                    $"Adds '127.0.0.1 {instance.HostName}' to the hosts file. Windows asks for administrator rights."));
            AddDetail(web, "Host name", resolves);
        }
        if (d is { TlsThumbprint.Length: > 0 })
        {
            var expiry = d.TlsNotAfter is { } notAfter ? $"  ·  expires {notAfter:d}" : string.Empty;
            var trust = Row(d.TlsTrusted ? Status(CheckState.Ok, "trusted" + expiry) : Status(CheckState.Warning, "not trusted: the browser warns" + expiry));
            if (!d.TlsTrusted)
            {
                var file = d.TlsCertificateFile;
                trust.Children.Add(BusyLink("Trust", () => SafeFireAndForget.Run(() => DeploymentRunner.TrustCertificateAsync(file), "Trust certificate"),
                    "Trusts this self-signed certificate for your Windows user only (no administrator rights). Windows asks to confirm. " +
                    "Same as the helper's Register-D365FoTls.ps1."));
            }
            AddDetail(web, "Certificate", trust, "Thumbprint " + d.TlsThumbprint);
        }

        var versions = DetailSection("Versions and folders");
        AddDetail(versions, "Application", Text(instance.ApplicationVersion));
        AddDetail(versions, "Platform", Text(instance.PlatformVersion));
        if (environment != null) AddDetail(versions, "UDE", Text(environment.Config.EnvironmentName));
        AddDetail(versions, "Models folder", Link(instance.ActiveModelsPath, () => Process.Start(new ProcessStartInfo(instance.ActiveModelsPath) { UseShellExecute = true })));
        AddDetail(versions, "Instance folder", Link(instance.RootPath, () => Process.Start(new ProcessStartInfo(instance.RootPath) { UseShellExecute = true })));
    }

    private Grid DetailSection(string title)
    {
        _details.Children.Add(Heading(title));
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _details.Children.Add(grid);
        return grid;
    }

    private static StackPanel Row(params UIElement[] children)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var child in children) row.Children.Add(child);
        return row;
    }

    private static string ShortImage(string image) =>
        image.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) && image.Length > 19 ? image.Substring(0, 19) : image;

    private static string? TryLocalTime(string utc) =>
        DateTime.TryParse(utc, null, System.Globalization.DateTimeStyles.RoundtripKind, out var time) ? time.ToLocalTime().ToString("g") : null;

    private void ShowBatch(EnvironmentSnapshot snapshot, ActiveEnvironment? environment, DockerInstance? instance)
    {
        _batch.IsEnabled = instance != null && !DeploymentRunner.IsBusy;
        if (instance == null || environment == null)
        {
            _batch.IsChecked = false;
            _batchState.Text = string.Empty;
            return;
        }
        if (snapshot.Batch is { } batch)
        {
            _batch.IsChecked = batch.Enabled;
            _batchState.Text = !batch.Enabled ? "off · batch jobs do not run" : batch.Running ? "running" : "starting (" + batch.Status + ")";
        }
        else
        {
            var wanted = environment.Manifest.BatchWanted(instance.Name);
            _batch.IsChecked = wanted;
            _batchState.Text = wanted ? "on when the container starts" : "off when the container starts";
        }
    }

    private void ShowPackages(EnvironmentSnapshot snapshot, DockerInstance? instance)
    {
        _packages.Children.Clear();
        _packages.RowDefinitions.Clear();
        _advice.Children.Clear();
        if (instance == null) return;

        if (snapshot.Packages.Count == 0)
        {
            AddCell(new TextBlock { Text = "Nothing built yet. Build a D365 project in Visual Studio and it shows up here.", Opacity = 0.75, TextWrapping = TextWrapping.Wrap }, 0, 0, 3);
            return;
        }

        AddHeader("Package", 0, 0);
        AddHeader("Last build for this container", 0, 1);
        AddHeader("In " + instance.Name, 0, 2);
        var row = 1;
        foreach (var package in snapshot.Packages)
        {
            AddCell(new TextBlock { Text = package.Name, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 2, 12, 2) }, row, 0);
            AddCell(Status(package.State == PackageState.NeedsBuild ? CheckState.Warning : CheckState.Ok, package.BuildText, package.Advice.Length > 0 ? package.Advice : null), row, 1);
            AddCell(package.State switch
            {
                PackageState.Deployed => Status(CheckState.Ok, package.ContainerText),
                PackageState.ReadyToDeploy => Status(CheckState.Warning, package.ContainerText + " - deploy pending"),
                _ => Status(null, package.ContainerText)
            }, row, 2);
            row++;
            if (package.State == PackageState.NeedsBuild && package.Advice.Length > 0)
                _advice.Children.Add(Line(CheckState.Warning, package.Advice));
        }
    }

    // ----- actions ------------------------------------------------------------------------

    private void UpdateActions()
    {
        var busy = DeploymentRunner.IsBusy;
        var snapshot = _snapshot;
        var instance = snapshot?.Environment?.Instance;
        var running = snapshot?.Running;
        var ready = snapshot?.ReadyCount ?? 0;
        var blocker = busy ? null : snapshot == null ? "checking..." : snapshot.DeployBlocker;

        SetLabel(_deploy, ready == 0 ? "Deploy" : $"Deploy {(ready == 1 ? "1 package" : ready + " packages")}");
        _deploy.IsEnabled = !busy && blocker == null;
        _deploy.ToolTip = blocker == null && instance != null
            ? $"Publishes to {instance.Name} the newest build of each package it does not run yet. The AOS restarts; if it does not come back, the previous build is restored."
            : blocker == null ? null : Capitalize(blocker) + ".";
        _start.IsEnabled = !busy && instance != null && running != true;
        _stop.IsEnabled = !busy && instance != null && running == true;
        _restart.IsEnabled = !busy && instance != null && running == true;
        _browser.IsEnabled = instance != null && instance.HostName.Length > 0;
        _deployBlocker.Text = blocker == null ? string.Empty : Capitalize(blocker) + ".";
        _deployBlocker.Visibility = blocker == null ? Visibility.Collapsed : Visibility.Visible;
        foreach (var element in _busySensitive) element.IsEnabled = !busy;
        if (!busy) _batch.IsEnabled = instance != null;
        _instanceSelector.IsEnabled = !busy;
        _cancel.Visibility = busy && DeploymentRunner.CanCancel ? Visibility.Visible : Visibility.Collapsed;
        _create.IsEnabled = !busy;
        _progress.Visibility = busy ? Visibility.Visible : Visibility.Hidden;
    }

    private void OnInstanceChosen()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (_loading || _instanceSelector.SelectedItem is not DockerInstance chosen || _snapshot?.Environment is not { } environment) return;
        try
        {
            var store = new EnvironmentManifestStore();
            var manifest = store.Load(environment.Config);
            manifest.InstanceName = chosen.Name;
            store.Save(environment.Config, manifest);
        }
        catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException)
        {
            ShowMessage("Could not save the choice: " + ex.Message, ErrorBrush);
        }
        RefreshStatus();
    }

    private void RenameInstance(DockerInstance instance)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (RenameInstanceDialog.ShowFor(instance)) RefreshStatus();
    }

    private static void CreateEnvironment() => SafeFireAndForget.Run(async () =>
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        CreateEnvironmentDialog.ShowAndRun();
    }, "Create environment");

    private void OpenBrowser()
    {
        if (_snapshot?.Environment?.Instance is { HostName.Length: > 0 } instance)
            Process.Start(new ProcessStartInfo(instance.Url) { UseShellExecute = true });
    }

    private void CleanBuild() => SafeFireAndForget.Run(async () =>
    {
        if (_snapshot?.Environment is not { } environment) return;
        var packages = await VisualStudioBuildEventCoordinator.SolutionPackagesAsync(environment.Config);
        if (packages.Count == 0) packages = _snapshot.Packages.Select(p => p.Name).ToList();
        if (packages.Count == 0)
        {
            ShowMessage("Open a solution with D365 projects first: its packages are the ones compiled.", WarningBrush);
            return;
        }
        await DeploymentRunner.CleanBuildAndDeployAsync(packages);
    }, "Clean full build");

    private void OnRunnerStateChanged() => SafeFireAndForget.Run(async () =>
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (DeploymentRunner.IsBusy)
        {
            ShowMessage(DeploymentRunner.CurrentOperation + "...", null);
        }
        else
        {
            ShowMessage(DeploymentRunner.LastResult, DeploymentRunner.LastSucceeded ? OkBrush : ErrorBrush);
            AppendLog(DeploymentRunner.LastResult);
            RefreshStatus();
        }
        UpdateActions();
    }, "Update D365 Docker panel");

    private void OnRunnerMessage(string message) => SafeFireAndForget.Run(async () =>
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        AppendLog(message);
        if (DeploymentRunner.IsBusy)
            ShowMessage(message.Trim(), message.StartsWith("Error", StringComparison.Ordinal) ? ErrorBrush : null);
    }, "Update D365 Docker panel");

    private void OnBuildRecorded() => SafeFireAndForget.Run(async () =>
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        RefreshStatus();
    }, "Update D365 Docker panel");

    // ----- small helpers ------------------------------------------------------------------

    private void AppendLog(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        _log.AppendText($"{DateTime.Now:HH:mm:ss}  {message.TrimEnd()}{System.Environment.NewLine}");
        if (_log.LineCount > MaxLogLines)
            _log.Text = string.Join(System.Environment.NewLine, _log.Text.Split('\n').Skip(_log.LineCount - MaxLogLines).Select(l => l.TrimEnd('\r')));
        _log.ScrollToEnd();
    }

    private void ShowMessage(string text, Brush? brush)
    {
        _activity.Text = text;
        _activity.ToolTip = text;
        if (brush == null) _activity.SetResourceReference(TextBlock.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        else _activity.Foreground = brush;
    }

    private static void AddDetail(Grid grid, string label, UIElement value, string? tooltip = null)
    {
        var row = grid.RowDefinitions.Count;
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var caption = new TextBlock { Text = label, Opacity = 0.75, Margin = new Thickness(0, 2, 16, 2), ToolTip = tooltip };
        Grid.SetRow(caption, row);
        grid.Children.Add(caption);
        if (value is FrameworkElement element)
        {
            element.Margin = new Thickness(0, 2, 0, 2);
            element.ToolTip ??= tooltip;
        }
        Grid.SetRow(value, row);
        Grid.SetColumn(value, 1);
        grid.Children.Add(value);
    }

    private void AddHeader(string text, int row, int column) =>
        AddCell(new TextBlock { Text = text, Opacity = 0.7, Margin = new Thickness(0, 0, 12, 2) }, row, column);

    private void AddCell(UIElement element, int row, int column, int span = 1)
    {
        while (_packages.RowDefinitions.Count <= row) _packages.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(element, row);
        Grid.SetColumn(element, column);
        Grid.SetColumnSpan(element, span);
        _packages.Children.Add(element);
    }

    private static Button ToolButton(string? glyph, string? label, string? tooltip)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        if (glyph != null) content.Children.Add(new TextBlock { Text = glyph, Margin = new Thickness(0, 0, label == null ? 0 : 4, 0), VerticalAlignment = VerticalAlignment.Center });
        if (label != null) content.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        var button = new Button { Content = content, ToolTip = tooltip, Padding = new Thickness(6, 2, 6, 2), Margin = new Thickness(0, 0, 2, 0), Template = ToolButtonTemplate.Value, Cursor = Cursors.Hand };
        button.SetResourceReference(ForegroundProperty, EnvironmentColors.CommandBarTextActiveBrushKey);
        ToolTipService.SetShowOnDisabled(button, true);
        button.IsEnabledChanged += (_, e) => button.Opacity = (bool)e.NewValue ? 1 : 0.4;
        return button;
    }

    /// <summary>Flat, like Visual Studio's toolbar buttons: no chrome, a themed highlight on hover, dimmed when disabled.</summary>
    private static readonly Lazy<ControlTemplate> ToolButtonTemplate = new(() =>
    {
        var border = new FrameworkElementFactory(typeof(Border), "Chrome");
        border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);
        var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        var hover = new MultiTrigger();
        hover.Conditions.Add(new Condition(IsMouseOverProperty, true));
        hover.Conditions.Add(new Condition(IsEnabledProperty, true));
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension(EnvironmentColors.CommandBarMouseOverBackgroundBeginBrushKey), "Chrome"));
        template.Triggers.Add(hover);
        return template;
    });

    private static void SetLabel(Button button, string text)
    {
        if (button.Content is StackPanel { Children.Count: > 0 } panel && panel.Children[panel.Children.Count - 1] is TextBlock label)
            label.Text = text;
    }

    private static UIElement Separator()
    {
        var line = new Border { Width = 1, Margin = new Thickness(4, 3, 6, 3) };
        line.SetResourceReference(Border.BackgroundProperty, EnvironmentColors.CommandBarToolBarSeparatorBrushKey);
        return line;
    }

    private static ScrollViewer Scroll(UIElement content) =>
        new() { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

    private static TextBlock Heading(string text) =>
        new() { Text = text, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 14, 0, 4) };

    private static TextBlock Note(string text) =>
        new() { Text = text, Opacity = 0.75, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), MaxWidth = 640, HorizontalAlignment = HorizontalAlignment.Left };

    private static TextBlock Text(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    private static string Capitalize(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text.Substring(1);

    private static UIElement Line(CheckState state, string text) => LineCore(state, text, null);

    /// <summary>A problem line whose fix is a link right after the text (disabled while an operation runs).</summary>
    private UIElement Line(CheckState state, string text, (string Text, Action OnClick)? action)
    {
        var line = LineCore(state, text, action);
        if (action != null && line.Children[line.Children.Count - 1] is TextBlock body) _busySensitive.Add(body);
        return line;
    }

    private static DockPanel LineCore(CheckState state, string text, (string Text, Action OnClick)? action)
    {
        var line = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
        var icon = Icon(state);
        icon.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(icon, Dock.Left);
        line.Children.Add(icon);
        var body = new TextBlock { TextWrapping = TextWrapping.Wrap };
        body.Inlines.Add(new Run(text));
        if (action is { } a)
        {
            body.Inlines.Add(new Run("   "));
            var link = new Hyperlink(new Run(a.Text));
            link.SetResourceReference(TextElement.ForegroundProperty, EnvironmentColors.ControlLinkTextBrushKey);
            link.Click += (_, _) => a.OnClick();
            body.Inlines.Add(link);
        }
        line.Children.Add(body);
        return line;
    }

    private static UIElement Status(CheckState? state, string text, string? tooltip = null)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, ToolTip = tooltip, Margin = new Thickness(0, 2, 12, 2) };
        if (state is { } s) panel.Children.Add(Icon(s));
        panel.Children.Add(new TextBlock { Text = text, Opacity = state == null ? 0.75 : 1, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
        return panel;
    }

    private static TextBlock Icon(CheckState state) => new()
    {
        Text = state switch { CheckState.Ok => "●", CheckState.Warning => "▲", _ => "✖" },
        Foreground = state switch { CheckState.Ok => OkBrush, CheckState.Warning => WarningBrush, _ => ErrorBrush },
        Width = 16,
        VerticalAlignment = VerticalAlignment.Center
    };

    /// <summary>A link that is disabled while an operation runs.</summary>
    private TextBlock BusyLink(string text, Action onClick, string? tooltip, Thickness? margin = null)
    {
        var link = Link(text, onClick);
        link.ToolTip = tooltip;
        link.Margin = margin ?? new Thickness(10, 0, 0, 0);
        link.IsEnabled = !DeploymentRunner.IsBusy;
        _busySensitive.Add(link);
        return link;
    }

    private static TextBlock Link(string text, Action onClick)
    {
        var hyperlink = new Hyperlink(new Run(text));
        hyperlink.SetResourceReference(TextElement.ForegroundProperty, EnvironmentColors.ControlLinkTextBrushKey);
        hyperlink.Click += (_, _) => onClick();
        return new TextBlock(hyperlink) { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    }

    private static void Themed(FrameworkElement element, object styleKey) => element.SetResourceReference(StyleProperty, styleKey);

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
