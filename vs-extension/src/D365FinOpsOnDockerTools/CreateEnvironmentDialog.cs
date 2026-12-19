using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using D365FinOpsOnDockerTools.Deployment;
using D365FinOpsOnDockerTools.Environment;
using D365FinOpsOnDockerTools.Infrastructure;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;

namespace D365FinOpsOnDockerTools;

/// <summary>
/// Create environment: the parameters of the helper's New-D365FoInstance.ps1, filled in for the UDE Visual Studio
/// builds with. The version is the UDE's and cannot be changed, so the new container always matches the builds.
/// </summary>
internal sealed class CreateEnvironmentDialog : DialogWindow
{
    private const string OfficialEmpty = "Microsoft's official empty database (downloaded once from LCS)";

    private readonly IReadOnlyList<DockerInstance> _instances;
    private readonly TextBox _scripts = new() { MinWidth = 360 };
    private readonly TextBox _name = new();
    private readonly ComboBox _source = new();
    private readonly TextBox _database = new();
    private readonly TextBox _host = new();
    private readonly TextBox _port = new() { Width = 80, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly ComboBox _sync = new() { Width = 120, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly CheckBox _batch = new() { Content = "Run Batch (off: about 1.5 GB less memory; batch jobs do not run)" };
    private readonly TextBlock _error = new() { Foreground = System.Windows.Media.Brushes.IndianRed, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly Button _create = new() { Content = "Create", IsDefault = true, MinWidth = 86, Margin = new Thickness(0, 0, 8, 0) };
    private string _proposedDatabase;

    public CreateEnvironmentDialog(XppConfigInfo config, IReadOnlyList<DockerInstance> instances)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _instances = instances;
        var proposal = EnvironmentCreation.Propose(config, instances);
        _proposedDatabase = proposal.Database;
        Version = proposal.Version;

        Title = "Create environment - D365 FinOps on Docker";
        Width = 640;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        HasHelpButton = false;
        SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);

        foreach (var box in new[] { _scripts, _name, _database, _host, _port }) box.SetResourceReference(StyleProperty, VsResourceKeys.TextBoxStyleKey);
        foreach (var combo in new[] { _source, _sync }) combo.SetResourceReference(StyleProperty, VsResourceKeys.ComboBoxStyleKey);
        _batch.SetResourceReference(StyleProperty, VsResourceKeys.CheckBoxStyleKey);

        _scripts.Text = proposal.ScriptsFolder;
        _name.Text = proposal.Name;
        _database.Text = proposal.Database;
        _host.Text = proposal.HostName;
        _port.Text = proposal.HttpsPort.ToString();
        _sync.ItemsSource = new[] { "Auto", "Always", "Never" };
        _sync.SelectedItem = proposal.Sync;
        _batch.IsChecked = proposal.Batch;
        _source.ItemsSource = new[] { OfficialEmpty };
        _source.SelectedIndex = 0;
        _name.TextChanged += (_, _) =>
        {
            // The database follows the name until the developer edits it.
            if (_database.Text == _proposedDatabase) _database.Text = _proposedDatabase = EnvironmentCreation.DatabaseFor(_name.Text.Trim());
        };

        var grid = new Grid { Margin = new Thickness(16, 14, 16, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var browse = new Button { Content = "Browse...", Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(8, 1, 8, 1) };
        browse.SetResourceReference(StyleProperty, VsResourceKeys.ButtonStyleKey);
        browse.Click += (_, _) => Browse();
        var scriptsRow = new DockPanel();
        DockPanel.SetDock(browse, Dock.Right);
        scriptsRow.Children.Add(browse);
        scriptsRow.Children.Add(_scripts);

        AddRow(grid, "Version", new TextBlock { Text = $"{config.ApplicationVersion}  ·  platform {config.PlatformVersion}  (the UDE {config.EnvironmentName})", VerticalAlignment = VerticalAlignment.Center },
            "The container runs exactly the UDE's application and platform, so your builds can be deployed to it.");
        AddRow(grid, "Name", _name, "Instance name: lower-case letters, digits and '-'. The container is d365fo-<name>.");
        AddRow(grid, "Copy database from", _source, "The new instance gets its own copy; the source is only read. Microsoft's empty database is restored once per version and reused.");
        AddRow(grid, "New database", _database, "The instance's own database on the host SQL Server.");
        AddRow(grid, "Host name", _host, "The address the browser uses. It must point to this machine (hosts file).");
        AddRow(grid, "HTTPS port", _port, "A port no other instance or program uses.");
        AddRow(grid, "Database sync", _sync, "Auto: only when the database is older than the platform. Always / Never as said.");
        AddRow(grid, string.Empty, _batch, null);
        AddRow(grid, "Helper scripts", scriptsRow, $"The container helper's folder (the one with {EnvironmentCreation.ScriptName}).");

        var note = new TextBlock
        {
            Text = "The helper's New-D365FoInstance.ps1 does the work, as from the command line: it needs 'az login' with an account that has LCS access " +
                   "and uses the tenant settings of its config.json. The first instance of a version downloads its packages (and Microsoft's empty database), " +
                   "which can take an hour or more; you can keep working and follow it in the panel's Logs tab, or cancel it there.",
            TextWrapping = TextWrapping.Wrap, Opacity = 0.8, Margin = new Thickness(16, 10, 16, 0)
        };

        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 86 };
        foreach (var b in new[] { _create, cancel }) b.SetResourceReference(StyleProperty, VsResourceKeys.ButtonStyleKey);
        _create.Click += (_, _) => Accept();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(16, 14, 16, 14) };
        buttons.Children.Add(_create);
        buttons.Children.Add(cancel);

        var root = new StackPanel();
        root.Children.Add(grid);
        root.Children.Add(new ContentControl { Content = _error, Margin = new Thickness(16, 0, 16, 0) });
        root.Children.Add(note);
        root.Children.Add(buttons);
        Content = root;

        Loaded += (_, _) => SafeFireAndForget.Run(LoadSourceDatabasesAsync, "Read databases");
    }

    public string Version { get; }

    /// <summary>The request when the developer chose Create.</summary>
    public EnvironmentRequest? Request { get; private set; }

    private async Task LoadSourceDatabasesAsync()
    {
        var databases = await Task.Run(EnvironmentCreation.SourceDatabases);
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        var instanceDatabases = new HashSet<string>(_instances.Select(i => i.DatabaseName), StringComparer.OrdinalIgnoreCase);
        // Other instances' databases are listed last: copying one carries its data over to the new instance.
        _source.ItemsSource = new[] { OfficialEmpty }
            .Concat(databases.Where(d => !instanceDatabases.Contains(d)))
            .Concat(databases.Where(instanceDatabases.Contains))
            .ToList();
        _source.SelectedIndex = 0;
    }

    private void Browse()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose the helper's " + EnvironmentCreation.ScriptName,
            Filter = EnvironmentCreation.ScriptName + "|" + EnvironmentCreation.ScriptName,
            InitialDirectory = Directory.Exists(_scripts.Text) ? _scripts.Text : string.Empty
        };
        if (dialog.ShowDialog(this) == true) _scripts.Text = Path.GetDirectoryName(dialog.FileName) ?? string.Empty;
    }

    private void Accept()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var request = new EnvironmentRequest
        {
            ScriptsFolder = _scripts.Text.Trim(),
            Name = _name.Text.Trim(),
            Version = Version,
            SourceDatabase = _source.SelectedItem as string is { } source && source != OfficialEmpty ? source : string.Empty,
            Database = _database.Text.Trim(),
            HostName = _host.Text.Trim(),
            HttpsPort = int.TryParse(_port.Text.Trim(), out var port) ? port : 0,
            Sync = _sync.SelectedItem as string ?? "Auto",
            Batch = _batch.IsChecked == true
        };
        var problem = EnvironmentCreation.Validate(request, _instances);
        if (problem != null)
        {
            _error.Text = problem;
            return;
        }
        Settings.SetHelperScriptsFolder(request.ScriptsFolder);
        Request = request;
        DialogResult = true;
    }

    private static void AddRow(Grid grid, string label, UIElement content, string? tooltip)
    {
        var row = grid.RowDefinitions.Count;
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var caption = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 12, 4), ToolTip = tooltip };
        Grid.SetRow(caption, row);
        grid.Children.Add(caption);
        if (content is FrameworkElement element)
        {
            element.Margin = new Thickness(0, 4, 0, 4);
            element.ToolTip ??= tooltip;
        }
        Grid.SetRow(content, row);
        Grid.SetColumn(content, 1);
        grid.Children.Add(content);
    }

    /// <summary>Shows the dialog for the UDE Visual Studio builds with and starts the creation when the developer confirms.</summary>
    public static void ShowAndRun()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var environment = ActiveEnvironment.Resolve(needsInstance: false, out var error);
        if (environment == null)
        {
            OutputLog.Write("Create environment: " + error);
            StatusBar.Show(error, busy: false);
            return;
        }
        if (DeploymentRunner.IsBusy)
        {
            StatusBar.Show("Wait until the running operation ends, then create the environment.", busy: false);
            return;
        }
        var dialog = new CreateEnvironmentDialog(environment.Config, new DockerInstanceDiscovery().Discover());
        if (dialog.ShowModal() == true && dialog.Request is { } request)
            SafeFireAndForget.Run(() => DeploymentRunner.CreateEnvironmentAsync(request), "Create environment");
    }
}
