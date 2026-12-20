using System;
using System.Drawing;
using System.Text;
using System.Windows.Forms;

namespace D365FinOpsOnDockerTools.Tray;

/// <summary>What the operations logged, like the Output pane in Visual Studio. Kept while hidden.</summary>
internal sealed class LogWindow : Form
{
    private const int MaxCharacters = 400_000;
    private readonly TextBox _text = new()
    {
        Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false,
        Font = new Font("Consolas", 9f), BackColor = SystemColors.Window
    };

    public LogWindow()
    {
        Text = "D365 FinOps on Docker - log";
        Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        Size = new Size(900, 520);
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = true;
        Controls.Add(_text);
        CreateHandle(); // so lines can be appended before it is first shown
    }

    /// <summary>Thread-safe.</summary>
    public void Append(string message)
    {
        var line = new StringBuilder().Append('[').Append(DateTime.Now.ToString("HH:mm:ss")).Append("] ")
            .Append(message.Replace("\r\n", "\n").Replace("\n", "\r\n")).Append("\r\n").ToString();
        if (InvokeRequired) BeginInvoke(new Action(() => AppendOnUi(line)));
        else AppendOnUi(line);
    }

    private void AppendOnUi(string line)
    {
        if (_text.TextLength > MaxCharacters) _text.Text = _text.Text.Substring(_text.TextLength - MaxCharacters / 2);
        _text.AppendText(line);
    }

    public void ShowWindow()
    {
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Closing only hides it; the tray keeps the log.
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
        }
        base.OnFormClosing(e);
    }
}
