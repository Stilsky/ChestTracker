using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace ChestCounter;

internal static class WinProgram
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        var (replayDirArg, dataDirArg, port, once, _) = BackendHost.ParseArgs(args);
        if (once)
        {
            var dataDir = string.IsNullOrWhiteSpace(dataDirArg) ? Store.DefaultFolder() : ReplayDirectoryResolver.ExpandPath(dataDirArg);
            using var tracker = new TrackerService(dataDir, replayDirArg, new SseHub());
            tracker.RunOnce();
            return;
        }

        using var ctx = new TrayAppContext(replayDirArg, dataDirArg, port);
        Application.Run(ctx);
    }
}

internal sealed class TrayAppContext : ApplicationContext
{
    private readonly BackendInstance _backend;
    private readonly NotifyIcon _tray;
    private readonly ToolStripMenuItem _menuShowOverlay;
    private readonly ToolStripMenuItem _menuToggleDrag;
    private readonly DashboardForm _dashboard;
    private readonly OverlayForm _overlay;
    private readonly SynchronizationContext _uiSync;
    private bool _updatingMenu;
    private bool _exiting;

    public TrayAppContext(string? replayDirArg, string? dataDirArg, int port)
    {
        _uiSync = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

        _backend = BackendHost.Build(replayDirArg, dataDirArg, port, OnBackendOverlayChanged);
        _backend.Tracker.Start();
        _ = _backend.App.StartAsync();

        var ov = _backend.Tracker.GetOverlaySettings();
        var webViewData = Path.Combine(_backend.Tracker.DataDir, "webview2");

        _dashboard = new DashboardForm(_backend.BaseUrl, webViewData);
        _overlay = new OverlayForm($"{_backend.BaseUrl}/overlay", webViewData, ov, (x, y) =>
        {
            _backend.Tracker.UpdateOverlay(new OverlayPatch(X: x, Y: y));
        });

        _menuShowOverlay = new ToolStripMenuItem("Show Overlay")
        {
            CheckOnClick = true,
            Checked = ov.Visible,
        };
        _menuShowOverlay.CheckedChanged += (_, _) =>
        {
            if (_updatingMenu) return;
            var visible = _menuShowOverlay.Checked;
            _overlay.SetOverlayVisible(visible);
            _backend.Tracker.UpdateOverlay(new OverlayPatch(Visible: visible));
        };

        _menuToggleDrag = new ToolStripMenuItem("Toggle Dragging")
        {
            CheckOnClick = true,
            Checked = !ov.Locked,
        };
        _menuToggleDrag.CheckedChanged += (_, _) =>
        {
            if (_updatingMenu) return;
            var locked = !_menuToggleDrag.Checked;
            _overlay.SetOverlayLocked(locked);
            _backend.Tracker.UpdateOverlay(new OverlayPatch(Locked: locked));
        };

        var menu = new ContextMenuStrip();
        menu.Items.Add("Open Dashboard", null, (_, _) => ShowDashboard());
        menu.Items.Add(_menuShowOverlay);
        menu.Items.Add(_menuToggleDrag);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => QuitApp());

        Icon? appIcon = null;
        try { appIcon = Icon.ExtractAssociatedIcon(Environment.ProcessPath ?? ""); } catch { }

        _tray = new NotifyIcon
        {
            Text = "ChestTracker",
            Icon = appIcon ?? SystemIcons.Application,
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => ShowDashboard();

        if (ov.Visible) _overlay.Show();
        ShowDashboard();
    }

    private void OnBackendOverlayChanged(OverlaySettings ov)
    {
        _uiSync.Post(_ =>
        {
            if (_exiting) return;
            _updatingMenu = true;
            try
            {
                _menuShowOverlay.Checked = ov.Visible;
                _menuToggleDrag.Checked = !ov.Locked;
                _overlay.SetOverlayVisible(ov.Visible);
                _overlay.SetOverlayLocked(ov.Locked);
            }
            finally
            {
                _updatingMenu = false;
            }
        }, null);
    }

    private void ShowDashboard()
    {
        _dashboard.Show();
        if (_dashboard.WindowState == FormWindowState.Minimized)
        {
            _dashboard.WindowState = FormWindowState.Normal;
        }
        _dashboard.Activate();
    }

    private void QuitApp()
    {
        if (_exiting) return;
        _exiting = true;
        _tray.Visible = false;
        _dashboard.AllowClose = true;
        _overlay.AllowClose = true;
        try { _dashboard.Close(); } catch { }
        try { _overlay.Close(); } catch { }
        try { _backend.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2)); } catch { }
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tray.Dispose();
            _dashboard.Dispose();
            _overlay.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class DashboardForm : Form
{
    private readonly WebView2 _webView = new() { Dock = DockStyle.Fill };
    private readonly string _url;
    private readonly string _userDataDir;
    internal bool AllowClose;

    public DashboardForm(string url, string userDataDir)
    {
        _url = url;
        _userDataDir = userDataDir;
        Text = "ChestTracker | My Stats";
        Width = 1240;
        Height = 860;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(9, 9, 11);
        Controls.Add(_webView);

        Load += async (_, _) =>
        {
            var env = await CoreWebView2Environment.CreateAsync(null, _userDataDir);
            await _webView.EnsureCoreWebView2Async(env);
            _webView.DefaultBackgroundColor = Color.FromArgb(9, 9, 11);
            _webView.CoreWebView2.Navigate(_url);
        };

        Resize += (_, _) =>
        {
            if (WindowState == FormWindowState.Minimized)
            {
                Hide();
            }
        };

        FormClosing += (_, e) =>
        {
            if (!AllowClose)
            {
                e.Cancel = true;
                Hide();
            }
        };
    }
}

internal sealed class OverlayForm : Form
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WM_NCLBUTTONDOWN = 0xA1;
    private const int HTCAPTION = 0x2;

    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    private readonly WebView2 _webView = new() { Dock = DockStyle.Fill };
    private readonly string _url;
    private readonly string _userDataDir;
    private readonly Action<int, int> _onMoved;
    private bool _locked;
    internal bool AllowClose;

    public OverlayForm(string url, string userDataDir, OverlaySettings initial, Action<int, int> onMoved)
    {
        _url = url;
        _userDataDir = userDataDir;
        _onMoved = onMoved;
        _locked = initial.Locked;

        FormBorderStyle = FormBorderStyle.None;
        TopMost = true;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Location = new Point(Math.Max(0, initial.X), Math.Max(0, initial.Y));
        Size = new Size(340, 360);
        BackColor = Color.FromArgb(1, 1, 2);
        TransparencyKey = Color.FromArgb(1, 1, 2);

        Controls.Add(_webView);

        Load += async (_, _) =>
        {
            ApplyClickThrough();
            var env = await CoreWebView2Environment.CreateAsync(null, _userDataDir);
            await _webView.EnsureCoreWebView2Async(env);
            _webView.DefaultBackgroundColor = Color.Transparent;
            _webView.CoreWebView2.WebMessageReceived += (_, e) =>
            {
                if (!_locked && e.TryGetWebMessageAsString() == "drag")
                {
                    BeginInvoke(() =>
                    {
                        ReleaseCapture();
                        SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
                        _onMoved(Left, Top);
                    });
                }
            };
            _webView.CoreWebView2.Navigate(_url);
        };

        FormClosing += (_, e) =>
        {
            if (!AllowClose)
            {
                e.Cancel = true;
                Hide();
            }
        };
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
            if (_locked) cp.ExStyle |= WS_EX_TRANSPARENT;
            return cp;
        }
    }

    protected override bool ShowWithoutActivation => true;

    public void SetOverlayVisible(bool visible)
    {
        if (visible)
        {
            if (!Visible) Show();
            ApplyClickThrough();
        }
        else
        {
            if (Visible) Hide();
        }
    }

    public void SetOverlayLocked(bool locked)
    {
        _locked = locked;
        if (IsHandleCreated) ApplyClickThrough();
    }

    private void ApplyClickThrough()
    {
        var exStyle = GetWindowLong(Handle, GWL_EXSTYLE);
        exStyle |= WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        if (_locked) exStyle |= WS_EX_TRANSPARENT;
        else exStyle &= ~WS_EX_TRANSPARENT;
        SetWindowLong(Handle, GWL_EXSTYLE, exStyle);
    }
}
