using System;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using D365FinOpsOnDockerTools.Docker;
using D365FinOpsOnDockerTools.Environment;
using D365FinOpsOnDockerTools.Infrastructure;

namespace D365FinOpsOnDockerTools.Tray;

/// <summary>Memory of the container (whole, AOS, Batch) and of the host SQL Server, read on open and on Refresh only.</summary>
internal sealed class ResourceUsageForm : Form
{
    private readonly ListView _list = new() { View = View.Details, FullRowSelect = true, HeaderStyle = ColumnHeaderStyle.Nonclickable, Width = Ui.S(760), Height = Ui.S(170) };
    private readonly Label _header = new() { AutoSize = true, Font = new Font(SystemFonts.MessageBoxFont, FontStyle.Bold) };
    private readonly Label _footer = new() { AutoSize = true, MaximumSize = new Size(Ui.S(760), 0), ForeColor = SystemColors.GrayText, Margin = new Padding(3, 8, 3, 0) };
    private readonly Button _refresh = new() { Text = "Refresh", AutoSize = true };

    public ResourceUsageForm()
    {
        Text = "Resource usage - D365 FinOps on Docker";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12);
        Font = SystemFonts.MessageBoxFont;

        _list.Columns.Add("What", Ui.S(150));
        _list.Columns.Add("Process", Ui.S(180));
        _list.Columns.Add("In use", Ui.S(80), HorizontalAlignment.Right);
        _list.Columns.Add("Committed", Ui.S(85), HorizontalAlignment.Right);
        _list.Columns.Add("", Ui.S(245));

        var close = new Button { Text = "Close", DialogResult = DialogResult.Cancel, AutoSize = true };
        CancelButton = close;
        _refresh.Click += (_, _) => Load();
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 10, 0, 0) };
        buttons.Controls.Add(close);
        buttons.Controls.Add(_refresh);

        var layout = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Fill };
        layout.Controls.Add(_header);
        layout.Controls.Add(_list);
        layout.Controls.Add(_footer);
        layout.Controls.Add(buttons);
        Controls.Add(layout);
        Shown += (_, _) => Load();
    }

    private new void Load()
    {
        _refresh.Enabled = false;
        _header.Text = "Reading memory...";
        _list.Items.Clear();
        _footer.Text = string.Empty;
        Task.Run(async () =>
        {
            try
            {
                var instance = ActiveEnvironment.Resolve(needsInstance: false, out _)?.Instance;
                var snapshot = await ResourceUsage.ReadAsync(instance, CancellationToken.None).ConfigureAwait(false);
                if (!IsDisposed) BeginInvoke(new Action(() => Show(snapshot)));
            }
            catch (Exception ex)
            {
                if (!IsDisposed) BeginInvoke(new Action(() => { _refresh.Enabled = true; _header.Text = "Could not read the memory: " + ex.Message; }));
            }
        });
    }

    private void Show(ResourceSnapshot snapshot)
    {
        _refresh.Enabled = true;
        _header.Text = (snapshot.Instance.Length > 0 ? snapshot.Instance + "  ·  " : string.Empty) + $"read at {snapshot.TakenAt:HH:mm:ss}";
        foreach (var line in snapshot.Lines)
            _list.Items.Add(new ListViewItem(new[] { line.Name, line.Where, ResourceUsage.Format(line.InUseBytes), ResourceUsage.Format(line.CommittedBytes), line.Note }));
        _list.Columns[_list.Columns.Count - 1].Width = -2; // the notes take the rest of the width
        var footer = "In use: physical memory now (working set). Committed: memory the process holds (private bytes).";
        if (snapshot.HostTotalBytes > 0)
            footer += $"\nThis machine: {ResourceUsage.Format(snapshot.HostAvailableBytes)} free of {ResourceUsage.Format(snapshot.HostTotalBytes)}.";
        foreach (var note in snapshot.Notes) footer += "\n" + note;
        _footer.Text = footer;
    }
}

/// <summary>Version, what the tool is, and links to the project.</summary>
internal sealed class AboutForm : Form
{
    public AboutForm()
    {
        Text = "About - D365 FinOps on Docker";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(14);
        Font = SystemFonts.MessageBoxFont;

        var layout = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill };
        var side = Ui.S(72);
        var logo = new PictureBox { Image = Logo(side), SizeMode = PictureBoxSizeMode.CenterImage, Size = new Size(side, side), Margin = new Padding(0, 0, 12, 0) };
        layout.Controls.Add(logo, 0, 0);
        layout.SetRowSpan(logo, 4);

        var text = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        text.Controls.Add(new Label { Text = AboutInfo.Product, AutoSize = true, Font = new Font(Font.FontFamily, 14f, FontStyle.Bold) });
        text.Controls.Add(new Label { Text = "Version " + AboutInfo.Version, AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(3, 0, 3, 8) });
        text.Controls.Add(new Label { Text = AboutInfo.Summary, AutoSize = true, MaximumSize = new Size(Ui.S(380), 0), Margin = new Padding(3, 0, 3, 8) });
        foreach (var (caption, url) in AboutInfo.Links)
        {
            var link = new LinkLabel { Text = caption, AutoSize = true, Tag = url };
            link.LinkClicked += (_, _) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            new ToolTip().SetToolTip(link, url);
            text.Controls.Add(link);
        }
        var close = new Button { Text = "Close", DialogResult = DialogResult.Cancel, AutoSize = true, Anchor = AnchorStyles.Right, Margin = new Padding(3, 12, 3, 3) };
        CancelButton = close;
        AcceptButton = close;
        text.Controls.Add(close);
        layout.Controls.Add(text, 1, 0);
        Controls.Add(layout);
    }

    /// <summary>The 128 px project logo (embedded PNG) drawn once at the size shown, with high-quality scaling.</summary>
    private static Bitmap Logo(int side)
    {
        using var stream = typeof(AboutForm).Assembly.GetManifestResourceStream("D365FinOpsOnDockerTools.Tray.logo.png")!;
        using var source = new Bitmap(stream);
        var bitmap = new Bitmap(side, side);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
        graphics.DrawImage(source, new Rectangle(0, 0, side, side));
        return bitmap;
    }
}
