using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using D365FinOpsOnDockerTools.Deployment;
using D365FinOpsOnDockerTools.Docker;
using D365FinOpsOnDockerTools.Environment;
using Microsoft.Win32;

namespace D365FinOpsOnDockerTools.Tray;

/// <summary>
/// The tray icon. It follows the same container as Visual Studio: the instance chosen for the UDE that Visual
/// Studio builds with (Extensions &gt; Dynamics 365 &gt; Configure metadata). Operations go through the same
/// runner as the extension, and only one runs at a time across both.
/// </summary>
internal sealed class TrayContext : ApplicationContext
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string RunValue = "D365FinOpsOnDockerTools.Tray";
    private static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(15);

    private readonly Control _ui = new();
    private readonly NotifyIcon _icon = new();
    private readonly ContextMenuStrip _menu = new();
    private readonly ToolStripMenuItem _title = new() { Enabled = false };
    private readonly ToolStripMenuItem _detail = new() { Enabled = false };
    private readonly ToolStripMenuItem _start, _stop, _restart, _browser, _deploy, _sync, _containerLogs, _folder, _rename, _startup;
    private readonly System.Threading.Timer _poll;
    private int _polling;
    private DockerInstance? _instance;
    private string _state = string.Empty;
    private string _problem = string.Empty;
    private Icon? _current;

    public TrayHost Host { get; }
    public LogWindow Log { get; } = new();

    public TrayContext()
    {
        _ui.CreateControl();
        Host = new TrayHost(this);

        _start = Item("Start environment", () => DeploymentRunner.StartEnvironmentAsync());
        _stop = Item("Stop environment", () => DeploymentRunner.StopEnvironmentAsync());
        _restart = Item("Restart AOS", () => DeploymentRunner.RefreshAsync());
        _browser = new ToolStripMenuItem("Open in browser", null, (_, _) => OpenBrowser());
        _deploy = Item("Deploy latest builds", () => DeploymentRunner.DeployAsync());
        _sync = new ToolStripMenuItem("Sync database");
        _sync.DropDownItems.Add(Item("Changed customizations", () => DeploymentRunner.SyncDatabaseAsync(SyncScope.Changed)));
        _sync.DropDownItems.Add(Item("All customizations", () => DeploymentRunner.SyncDatabaseAsync(SyncScope.AllCustom)));
        _sync.DropDownItems.Add(new ToolStripMenuItem("Full...", null, (_, _) => FullSync()));
        _containerLogs = Item("Container logs", () => DeploymentRunner.ShowLogsAsync(openOutputWindow: true));
        _folder = new ToolStripMenuItem("Open instance folder", null, (_, _) => { if (_instance != null) Open(_instance.RootPath); });
        _rename = new ToolStripMenuItem("Rename...", null, (_, _) => Rename());
        _startup = new ToolStripMenuItem("Start with Windows", null, (_, _) => ToggleStartup());

        _menu.Items.AddRange(new ToolStripItem[]
        {
            _title, _detail, new ToolStripSeparator(),
            _start, _stop, _restart, _browser, new ToolStripSeparator(),
            _deploy, _sync, new ToolStripSeparator(),
            new ToolStripMenuItem("Show log", null, (_, _) => Log.ShowWindow()), _containerLogs, _folder, _rename, new ToolStripSeparator(),
            new ToolStripMenuItem("Resource usage...", null, (_, _) => ShowOnce<ResourceUsageForm>()),
            new ToolStripMenuItem("About", null, (_, _) => ShowOnce<AboutForm>()), new ToolStripSeparator(),
            _startup, new ToolStripMenuItem("Exit", null, (_, _) => ExitThread())
        });
        _menu.Opening += (_, _) => UpdateMenu();

        _icon.ContextMenuStrip = _menu;
        _icon.DoubleClick += (_, _) => OpenBrowser();
        _icon.BalloonTipClicked += (_, _) => Log.ShowWindow();
        DeploymentRunner.StateChanged += () => OnUi(OperationChanged);

        _poll = new System.Threading.Timer(_ => Poll(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public void Start()
    {
        SetIcon(Color.Gray, "D365 FinOps on Docker: looking for the container...");
        _icon.Visible = true;
        Log.Append("Tray started. It follows the container of the UDE that Visual Studio builds with.");
        _poll.Change(TimeSpan.Zero, PollEvery);
    }

    public void OnUi(Action action)
    {
        if (_ui.IsDisposed) return;
        if (_ui.InvokeRequired) _ui.BeginInvoke(action);
        else action();
    }

    /// <summary>Asks on the UI thread, from any thread.</summary>
    public DialogResult Ask(string text, MessageBoxButtons buttons)
    {
        Func<DialogResult> ask = () => MessageBox.Show(text, "D365 FinOps on Docker", buttons, MessageBoxIcon.Question);
        return _ui.InvokeRequired ? (DialogResult)_ui.Invoke(ask) : ask();
    }

    public void ShowStatus(string text, bool busy) => OnUi(() =>
    {
        if (busy) SetIcon(Color.DarkOrange, "D365 Docker: " + text);
    });

    private ToolStripMenuItem Item(string text, Func<Task> operation) =>
        new(text, null, (_, _) => Host.RunInBackground(operation, text));

    private void FullSync()
    {
        if (Ask("A full database sync goes through every table and view of the application and takes about 25 minutes; the AOS is stopped meanwhile.\n\n" +
                "For your own changes, Changed customizations is usually enough. Run the full sync?", MessageBoxButtons.OKCancel) == DialogResult.OK)
            Host.RunInBackground(() => DeploymentRunner.SyncDatabaseAsync(SyncScope.Full), "Full sync");
    }

    /// <summary>Opens the window, or brings forward the one already open.</summary>
    private static void ShowOnce<T>() where T : Form, new()
    {
        foreach (Form open in Application.OpenForms)
            if (open is T existing) { existing.Activate(); return; }
        var form = new T();
        form.FormClosed += (_, _) => form.Dispose();
        form.Show();
    }

    private void Rename()
    {
        if (_instance == null || !RenameForm.ShowFor(_instance)) return;
        _poll.Change(TimeSpan.Zero, PollEvery); // reads the instance, and so the alias, again
    }

    /// <summary>The alias when there is one, else the instance name.</summary>
    private static string Label(DockerInstance instance) => instance.Alias.Length > 0 ? instance.Alias : instance.Name;

    private void OpenBrowser()
    {
        if (_instance == null) Log.ShowWindow();
        else Open(_instance.Url);
    }

    private static void Open(string target) => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });

    private void OperationChanged()
    {
        if (DeploymentRunner.IsBusy) SetIcon(Color.DarkOrange, "D365 Docker: " + DeploymentRunner.CurrentOperation + "...");
        else
        {
            _icon.ShowBalloonTip(5000, "D365 FinOps on Docker", DeploymentRunner.LastResult, DeploymentRunner.LastSucceeded ? ToolTipIcon.Info : ToolTipIcon.Error);
            _poll.Change(TimeSpan.Zero, PollEvery);
        }
    }

    /// <summary>Which container and whether it runs; off the UI thread.</summary>
    private void Poll()
    {
        if (Interlocked.Exchange(ref _polling, 1) == 1) return;
        try
        {
            var environment = ActiveEnvironment.Resolve(needsInstance: false, out var error);
            var instance = environment?.Instance;
            var problem = environment == null ? error
                : instance == null ? (environment.NeedsChoice ? "Several containers fit this UDE: choose one in Visual Studio's D365 Docker panel." : "No container for this UDE yet: create one from Visual Studio.")
                : string.Empty;
            var docker = new DockerRuntimeService();
            var state = instance == null ? string.Empty
                : GetResult(docker.EngineOsAsync()).Length == 0 ? "Docker is not running"
                : GetResult(docker.StateAsync(instance.ContainerName)) is { Length: > 0 } s ? s : "not created";
            OnUi(() =>
            {
                _instance = instance;
                _state = state;
                _problem = problem;
                if (!DeploymentRunner.IsBusy) ShowState();
            });
        }
        catch (Exception ex)
        {
            OnUi(() => { _problem = ex.Message; if (!DeploymentRunner.IsBusy) ShowState(); });
        }
        finally
        {
            Interlocked.Exchange(ref _polling, 0);
        }
    }

    private static T GetResult<T>(Task<T> task) => task.GetAwaiter().GetResult();

    private void ShowState()
    {
        if (_instance == null) SetIcon(Color.Gray, "D365 Docker: " + _problem);
        else SetIcon(_state == "running" ? Color.ForestGreen : Color.Gray, $"D365 Docker: {Label(_instance)} {_state}");
    }

    private void UpdateMenu()
    {
        var busy = DeploymentRunner.IsBusy;
        var running = _state == "running";
        _title.Text = _instance == null ? "No container" : $"{Label(_instance)}: {(busy ? DeploymentRunner.CurrentOperation + "..." : _state)}";
        _detail.Text = _instance == null ? Shorten(_problem)
            : (_instance.Alias.Length > 0 ? _instance.Name + "  ·  " : string.Empty) + $"{_instance.ApplicationVersion} / {_instance.PlatformVersion}  {_instance.Url}";
        var has = _instance != null;
        _start.Enabled = has && !busy && !running;
        _stop.Enabled = has && !busy && running;
        _restart.Enabled = _deploy.Enabled = _sync.Enabled = has && !busy && running;
        _browser.Enabled = has && running;
        _containerLogs.Enabled = has && !busy;
        _folder.Enabled = has && Directory.Exists(_instance?.RootPath);
        _rename.Enabled = has;
        _startup.Checked = StartsWithWindows();
    }

    private static string Shorten(string text) => text.Length <= 90 ? text : text.Substring(0, 87) + "...";

    private void SetIcon(Color color, string tip)
    {
        var previous = _current;
        _current = Draw(color);
        _icon.Icon = _current;
        _icon.Text = tip.Length <= 63 ? tip : tip.Substring(0, 60) + "...";
        previous?.Dispose();
    }

    private static readonly Image Logo = LoadLogo();

    private static Image LoadLogo()
    {
        using var stream = typeof(TrayContext).Assembly.GetManifestResourceStream("D365FinOpsOnDockerTools.Tray.logo.png")!;
        return new Bitmap(stream);
    }

    /// <summary>
    /// The project logo with a status dot in the corner: green running, grey stopped or not found (the logo is
    /// shown in grey too), orange busy.
    /// </summary>
    private static Icon Draw(Color color)
    {
        var size = Math.Max(16, SystemInformation.SmallIconSize.Width);
        using var bitmap = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            var whole = new Rectangle(0, 0, size, size);
            if (color == Color.Gray)
            {
                using var grey = new System.Drawing.Imaging.ImageAttributes();
                grey.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix(new[]
                {
                    new[] { .3f, .3f, .3f, 0f, 0f },
                    new[] { .59f, .59f, .59f, 0f, 0f },
                    new[] { .11f, .11f, .11f, 0f, 0f },
                    new[] { 0f, 0f, 0f, 1f, 0f },
                    new[] { 0f, 0f, 0f, 0f, 1f },
                }));
                g.DrawImage(Logo, whole, 0, 0, Logo.Width, Logo.Height, GraphicsUnit.Pixel, grey);
            }
            else g.DrawImage(Logo, whole);

            var dot = (float)Math.Round(size * 0.44);
            var at = size - dot - 0.5f;
            using var fill = new SolidBrush(color);
            using var ring = new Pen(Color.FromArgb(16, 24, 40), Math.Max(1f, size / 16f));
            g.FillEllipse(fill, at, at, dot, dot);
            g.DrawEllipse(ring, at, at, dot, dot);
        }
        var handle = bitmap.GetHicon();
        try { return (Icon)Icon.FromHandle(handle).Clone(); }
        finally { DestroyIcon(handle); }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    private static bool StartsWithWindows()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(RunValue) is string;
    }

    private void ToggleStartup()
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (StartsWithWindows())
        {
            key.DeleteValue(RunValue, false);
            Log.Append("The tray no longer starts with Windows.");
        }
        else
        {
            key.SetValue(RunValue, $"\"{Application.ExecutablePath}\"");
            Log.Append("The tray starts with Windows. Visual Studio keeps the path current when the extension is updated.");
        }
    }

    protected override void ExitThreadCore()
    {
        _poll.Dispose();
        _icon.Visible = false;
        base.ExitThreadCore();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _poll.Dispose();
            _icon.Dispose();
            _menu.Dispose();
            _current?.Dispose();
            Log.Dispose();
            _ui.Dispose();
        }
        base.Dispose(disposing);
    }
}
