using System;
using System.Windows;
using System.Windows.Controls;
using D365FinOpsOnDockerTools.Environment;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;

namespace D365FinOpsOnDockerTools;

/// <summary>
/// Gives an instance a display name (alias). Only a label for the panel and the tray: the container, folder,
/// volume and database keep the instance's own name.
/// </summary>
internal sealed class RenameInstanceDialog : DialogWindow
{
    private readonly DockerInstance _instance;
    private readonly TextBox _alias = new() { MinWidth = 320 };
    private readonly TextBlock _error = new() { Foreground = System.Windows.Media.Brushes.IndianRed, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };

    private RenameInstanceDialog(DockerInstance instance)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _instance = instance;
        Title = "Rename - D365 FinOps on Docker";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        HasHelpButton = false;
        SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        SetResourceReference(ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        _alias.SetResourceReference(StyleProperty, VsResourceKeys.TextBoxStyleKey);
        _alias.MaxLength = InstanceAliases.MaxLength;
        _alias.Text = instance.Alias;

        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock { Text = $"Display name for '{instance.Name}'", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
        panel.Children.Add(_alias);
        panel.Children.Add(new TextBlock
        {
            Text = "Shown in the panel and the tray. The container, its folder, volume and database keep the name " +
                   $"'{instance.Name}'. Leave it empty to show the instance name again.",
            Opacity = 0.75, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0)
        });
        panel.Children.Add(_error);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var ok = new Button { Content = "Save", IsDefault = true, MinWidth = 86, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 86 };
        foreach (var button in new[] { ok, cancel }) button.SetResourceReference(StyleProperty, VsResourceKeys.ButtonStyleKey);
        ok.Click += (_, _) => Save();
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        Content = panel;
        Loaded += (_, _) => { _alias.Focus(); _alias.SelectAll(); };
    }

    private void Save()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (InstanceAliases.Validate(_alias.Text) is { } problem)
        {
            _error.Text = problem;
            return;
        }
        try
        {
            InstanceAliases.Set(_instance.Name, _alias.Text);
            DialogResult = true;
        }
        catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
        {
            _error.Text = "Could not save the name: " + ex.Message;
        }
    }

    /// <summary>True when the alias changed.</summary>
    public static bool ShowFor(DockerInstance instance)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return new RenameInstanceDialog(instance).ShowModal() == true;
    }
}
