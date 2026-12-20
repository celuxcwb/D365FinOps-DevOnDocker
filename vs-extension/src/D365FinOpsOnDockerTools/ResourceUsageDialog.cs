using System;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using D365FinOpsOnDockerTools.Docker;
using D365FinOpsOnDockerTools.Environment;
using D365FinOpsOnDockerTools.Infrastructure;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;

namespace D365FinOpsOnDockerTools;

/// <summary>
/// Memory of the container (whole, AOS, Batch) and of the host SQL Server. Read when the window opens and on
/// Refresh only; nothing is measured in the background.
/// </summary>
internal sealed class ResourceUsageDialog : DialogWindow
{
    private readonly Grid _table = new() { Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBlock _header = new() { FontWeight = FontWeights.SemiBold };
    private readonly TextBlock _footer = new() { Opacity = 0.75, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
    private readonly Button _refresh = new() { Content = "Refresh", MinWidth = 86, Margin = new Thickness(0, 0, 8, 0) };

    private ResourceUsageDialog()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        Title = "Resource usage - D365 FinOps on Docker";
        Width = 720;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        HasHelpButton = false;
        SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);

        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(_header);
        panel.Children.Add(_table);
        panel.Children.Add(_footer);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var close = new Button { Content = "Close", IsCancel = true, IsDefault = true, MinWidth = 86 };
        foreach (var button in new[] { _refresh, close }) button.SetResourceReference(StyleProperty, VsResourceKeys.ButtonStyleKey);
        _refresh.Click += (_, _) => { ThreadHelper.ThrowIfNotOnUIThread(); Load(); };
        buttons.Children.Add(_refresh);
        buttons.Children.Add(close);
        panel.Children.Add(buttons);
        Content = panel;
        Loaded += (_, _) => { ThreadHelper.ThrowIfNotOnUIThread(); Load(); };
    }

    private void Load()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _refresh.IsEnabled = false;
        _header.Text = "Reading memory...";
        _table.Children.Clear();
        _table.RowDefinitions.Clear();
        _footer.Text = string.Empty;
        SafeFireAndForget.Run(async () =>
        {
            var instance = ActiveEnvironment.Resolve(needsInstance: false, out _)?.Instance;
            var snapshot = await System.Threading.Tasks.Task.Run(() => ResourceUsage.ReadAsync(instance, CancellationToken.None)).ConfigureAwait(false);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            Show(snapshot);
        }, "Resource usage");
    }

    private void Show(ResourceSnapshot snapshot)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _refresh.IsEnabled = true;
        _header.Text = (snapshot.Instance.Length > 0 ? snapshot.Instance + "  ·  " : string.Empty) + $"read at {snapshot.TakenAt:HH:mm:ss}";

        _table.ColumnDefinitions.Clear();
        foreach (var width in new[] { 150.0, 200.0, 90.0, 90.0 }) _table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width) });
        _table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        AddRow(true, "What", "Process", "In use", "Committed", string.Empty);
        foreach (var line in snapshot.Lines)
            AddRow(false, line.Name, line.Where, ResourceUsage.Format(line.InUseBytes), ResourceUsage.Format(line.CommittedBytes), line.Note);

        var footer = "In use: physical memory now (working set). Committed: memory the process holds (private bytes).";
        if (snapshot.HostTotalBytes > 0)
            footer += $"\nThis machine: {ResourceUsage.Format(snapshot.HostAvailableBytes)} free of {ResourceUsage.Format(snapshot.HostTotalBytes)}.";
        foreach (var note in snapshot.Notes) footer += "\n" + note;
        _footer.Text = footer;
    }

    private void AddRow(bool header, params string[] cells)
    {
        var row = _table.RowDefinitions.Count;
        _table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (var column = 0; column < cells.Length; column++)
        {
            var text = new TextBlock
            {
                Text = cells[column], Margin = new Thickness(0, 2, 10, 2), TextWrapping = TextWrapping.Wrap,
                FontWeight = header ? FontWeights.SemiBold : FontWeights.Normal, Opacity = header || column == 4 ? 0.75 : 1,
                TextAlignment = column is 2 or 3 ? TextAlignment.Right : TextAlignment.Left
            };
            Grid.SetRow(text, row);
            Grid.SetColumn(text, column);
            _table.Children.Add(text);
        }
    }

    public static void ShowWindow()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        new ResourceUsageDialog().ShowModal();
    }
}

/// <summary>Version, what the extension is, and links to the project.</summary>
internal sealed class AboutDialog : DialogWindow
{
    private AboutDialog()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        Title = "About - D365 FinOps on Docker";
        Width = 600;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        HasHelpButton = false;
        SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);

        var panel = new StackPanel();
        var outer = new DockPanel { Margin = new Thickness(16) };
        if (Logo() is { } logo)
        {
            var image = new System.Windows.Controls.Image { Source = logo, Width = 72, Height = 72, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 14, 0) };
            System.Windows.Media.RenderOptions.SetBitmapScalingMode(image, System.Windows.Media.BitmapScalingMode.HighQuality);
            DockPanel.SetDock(image, Dock.Left);
            outer.Children.Add(image);
        }
        outer.Children.Add(panel);
        panel.Children.Add(new TextBlock { Text = AboutInfo.Product, FontSize = 18, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock { Text = "Version " + AboutInfo.Version, Opacity = 0.75, Margin = new Thickness(0, 2, 0, 10) });
        panel.Children.Add(new TextBlock { Text = AboutInfo.Summary, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        foreach (var (text, url) in AboutInfo.Links)
        {
            var link = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run(text)) { NavigateUri = new Uri(url), ToolTip = url };
            link.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, EnvironmentColors.ControlLinkTextBrushKey);
            link.RequestNavigate += (_, e) => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
            panel.Children.Add(new TextBlock(link) { Margin = new Thickness(0, 2, 0, 2) });
        }
        var close = new Button { Content = "Close", IsCancel = true, IsDefault = true, MinWidth = 86, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        close.SetResourceReference(StyleProperty, VsResourceKeys.ButtonStyleKey);
        panel.Children.Add(close);
        Content = outer;
    }

    /// <summary>The 128 px project logo embedded in the extension; null if it cannot be read.</summary>
    private static System.Windows.Media.ImageSource? Logo()
    {
        using var stream = typeof(AboutDialog).Assembly.GetManifestResourceStream("D365FinOpsOnDockerTools.logo.png");
        if (stream == null) return null;
        var bitmap = new System.Windows.Media.Imaging.BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    public static void ShowWindow()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        new AboutDialog().ShowModal();
    }
}
