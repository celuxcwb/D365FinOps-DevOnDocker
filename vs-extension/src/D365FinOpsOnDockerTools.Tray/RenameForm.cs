using System;
using System.Drawing;
using System.Windows.Forms;
using D365FinOpsOnDockerTools.Environment;

namespace D365FinOpsOnDockerTools.Tray;

/// <summary>The tray's Rename...: a display name for the instance, the same one the Visual Studio panel shows.</summary>
internal sealed class RenameForm : Form
{
    private readonly DockerInstance _instance;
    private readonly TextBox _alias = new() { Width = Ui.S(360), MaxLength = InstanceAliases.MaxLength };
    private readonly Label _error = new() { AutoSize = true, ForeColor = Color.Firebrick, MaximumSize = new Size(Ui.S(380), 0) };

    private RenameForm(DockerInstance instance)
    {
        _instance = instance;
        Text = "Rename - D365 FinOps on Docker";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12);
        Font = SystemFonts.MessageBoxFont;
        _alias.Text = instance.Alias;

        var ok = new Button { Text = "Save", DialogResult = DialogResult.None, AutoSize = true };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
        ok.Click += (_, _) => Save();
        AcceptButton = ok;
        CancelButton = cancel;

        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 10, 0, 0) };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);

        var layout = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Fill };
        layout.Controls.Add(new Label { Text = $"Display name for '{instance.Name}'", AutoSize = true, Font = new Font(Font, FontStyle.Bold) });
        layout.Controls.Add(_alias);
        layout.Controls.Add(new Label
        {
            Text = $"Shown in the tray and in Visual Studio's panel. The container, folder, volume and database keep the name '{instance.Name}'. Leave it empty to show the instance name again.",
            AutoSize = true, MaximumSize = new Size(Ui.S(380), 0), ForeColor = SystemColors.GrayText, Margin = new Padding(3, 6, 3, 0)
        });
        layout.Controls.Add(_error);
        layout.Controls.Add(buttons);
        Controls.Add(layout);
    }

    private void Save()
    {
        if (InstanceAliases.Validate(_alias.Text) is { } problem)
        {
            _error.Text = problem;
            return;
        }
        try
        {
            InstanceAliases.Set(_instance.Name, _alias.Text);
            DialogResult = DialogResult.OK;
        }
        catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
        {
            _error.Text = "Could not save the name: " + ex.Message;
        }
    }

    /// <summary>True when the alias was saved.</summary>
    public static bool ShowFor(DockerInstance instance)
    {
        using var form = new RenameForm(instance);
        return form.ShowDialog() == DialogResult.OK;
    }
}
