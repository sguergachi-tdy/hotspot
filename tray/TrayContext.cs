using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace Hotspot.Tray;

/// <summary>Owns the notification icon, menu, hotkey, flyout and service connection.</summary>
internal sealed class TrayContext : ApplicationContext
{
    private const int MaxTooltipChars = 127;
    private const int MaxIncidents = 50;
    private const int BalloonTimeoutMs = 5000;
    private const int UiRefreshIntervalMs = 2000;
    private const string CheckForUpdatesLabel = "Check for updates";
    private static readonly TimeSpan BalloonCooldown = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FreshIncident = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CaptureDelayNotice = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan StaleSample = TimeSpan.FromSeconds(10);

    private readonly NotifyIcon _icon;
    private readonly Dictionary<string, Icon> _icons;
    private readonly FlyoutForm _flyout;
    private readonly HungWindowProbe _hungProbe = new();
    private readonly AppFreezeProbe _appFreezeProbe;
    private readonly MouseFreezeProbe _mouseFreezeProbe;
    private readonly CollectorSupervisor _collector = new();
    private readonly ServiceConnection _connection;
    private readonly HotkeyWindow _hotkey;
    private readonly LinkedList<ServiceMessage> _incidents = new();
    private readonly ToolStripMenuItem[] _modeItems;
    private ServiceMessage? _lastSample;
    private bool _connected;
    private bool _capturePending;
    private bool _clearPending;
    private DateTime _captureRequestedAt;
    private string _captureStatus = "";
    private DateTime _lastBalloon = DateTime.MinValue;
    private TimelineForm? _timeline;
    private readonly System.Windows.Forms.Timer _refreshTimer;

    /// <summary>Builds the UI and starts connecting to the service.</summary>
    public TrayContext(AppUpdater updater)
    {
        _icons = new()
        {
            ["good"] = DrawIcon(Color.FromArgb(0x2E, 0xA0, 0x43)),
            ["warn"] = DrawIcon(Color.FromArgb(0xE3, 0xA0, 0x08)),
            ["bad"] = DrawIcon(Color.FromArgb(0xD1, 0x24, 0x2F)),
            ["offline"] = DrawIcon(Color.FromArgb(0x8C, 0x8C, 0x8C)),
        };

        _modeItems = new[] { "adaptive", "always", "off" }
            .Select(mode => new ToolStripMenuItem(char.ToUpperInvariant(mode[0]) + mode[1..], null, (_, _) => SetMode(mode)) { Tag = mode })
            .ToArray();
        var deepCapture = new ToolStripMenuItem("Deep capture");
        deepCapture.DropDownItems.AddRange(_modeItems);

        _flyout = new FlyoutForm();
        var menu = new ContextMenuStrip();
        menu.Items.Add("Live status", null, (_, _) => ToggleFlyout());
        menu.Items.Add("Capture now (Ctrl+Alt+L)", null, (_, _) => CaptureNow());
        menu.Items.Add("Incident history...", null, (_, _) => ShowHistory());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(deepCapture);
        menu.Items.Add("Open captures folder", null, (_, _) => OpenCapturesFolder());
        Autostart.Initialize();
        var startAtSignIn = new ToolStripMenuItem("Start at sign-in") { CheckOnClick = true, Checked = Autostart.Enabled };
        startAtSignIn.Click += (_, _) => SetAutostart(startAtSignIn);
        menu.Items.Add(startAtSignIn);
        menu.Items.Add(new ToolStripSeparator());
        var checkForUpdates = new ToolStripMenuItem(CheckForUpdatesLabel) { Enabled = updater.CanCheck };
        checkForUpdates.Click += async (_, _) => await CheckForUpdatesAsync(updater, checkForUpdates);
        menu.Items.Add(checkForUpdates);
        menu.Items.Add("Exit", null, (_, _) => { TrayLog.Write("exit chosen from the tray menu"); ExitThread(); });
        DarkUi.StyleMenu(menu, _flyout.Font);

        _icon = new NotifyIcon { ContextMenuStrip = menu, Visible = true };
        _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ToggleFlyout(); };

        _flyout.IncidentClicked += ShowTimeline;
        _flyout.CaptureRequested += CaptureNow;
        _flyout.TaskManagerRequested += OpenTaskManager;
        _flyout.CapturesFolderRequested += OpenCapturesFolder;
        _flyout.ClearRequested += ClearIncidents;
        _hotkey = new HotkeyWindow(CaptureNow);

        var ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _connection = new ServiceConnection(ui, OnMessage, OnConnectedChanged, _collector.EnsureRunning);
        _appFreezeProbe = new AppFreezeProbe(_connection.QueueFreeze);
        _mouseFreezeProbe = new MouseFreezeProbe(_connection.QueueFreeze);
        _refreshTimer = new System.Windows.Forms.Timer { Interval = UiRefreshIntervalMs };
        _refreshTimer.Tick += (_, _) => Refresh();
        _refreshTimer.Start();
        Refresh();
    }

    /// <summary>Releases native resources (icons, hotkey) and stops background work.</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _mouseFreezeProbe.Dispose();
            _appFreezeProbe.Dispose();
            _connection.Dispose();
            _refreshTimer.Dispose();
            _hungProbe.Dispose();
            _hotkey.Dispose();
            _icon.Visible = false;
            _icon.ContextMenuStrip?.Dispose();
            _icon.Dispose();
            _flyout.Dispose();
            _timeline?.Dispose();
            foreach (Icon icon in _icons.Values) icon.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>Shows progress and the result of a user-requested check in the notification area.</summary>
    private async Task CheckForUpdatesAsync(AppUpdater updater, ToolStripMenuItem item)
    {
        item.Enabled = false;
        item.Text = "Checking for updates...";
        UpdateCheckResult result = await updater.CheckAsync();
        if (item.IsDisposed) return;
        item.Text = CheckForUpdatesLabel;
        item.Enabled = true;
        _icon.ShowBalloonTip(BalloonTimeoutMs, "Hotspot", result.Message, result.Failed ? ToolTipIcon.Warning : ToolTipIcon.Info);
    }

    /// <summary>Routes a service message: samples refresh the UI, incidents go to history.</summary>
    private void OnMessage(ServiceMessage message)
    {
        if (message.Type == "sample")
        {
            _lastSample = message;
            _flyout.RecordSample(message);
        }
        else if (message.Type == "incident")
        {
            LinkedListNode<ServiceMessage>? duplicate = _incidents.First;
            while (duplicate is not null)
            {
                if (duplicate.Value.IncidentKey == message.IncidentKey)
                {
                    _incidents.Remove(duplicate);
                    break;
                }
                duplicate = duplicate.Next;
            }
            _incidents.AddFirst(message);
            if (_incidents.Count > MaxIncidents) _incidents.RemoveLast();
            MaybeNotify(message);
            if (_capturePending && message.Marked)
            {
                _capturePending = false;
                _captureStatus = string.IsNullOrEmpty(message.Timeline)
                    ? "Timeline not saved / check Files and collector log"
                    : "";
                if (!string.IsNullOrEmpty(message.Timeline)) ShowTimeline(message);
                else _icon.ShowBalloonTip(BalloonTimeoutMs, "Hotspot", _captureStatus, ToolTipIcon.Warning);
            }
        }
        else if (message.Type == "cleared")
        {
            _incidents.Clear();
            _flyout.ClearCauses();
            _clearPending = false;
            _timeline?.Close(); // Its timeline file has just been deleted.
            _captureStatus = "Incidents cleared";
        }
        Refresh();
    }

    /// <summary>Tracks connection state; on disconnect, stale data is dropped so nothing misleading is shown.</summary>
    private void OnConnectedChanged(bool connected)
    {
        if (_connected == connected) return;
        _connected = connected;
        TrayLog.Write(connected ? "collector connected" : "collector disconnected");
        if (connected) _collector.OnConnected();
        if (!connected)
        {
            _lastSample = null;
            if (_capturePending)
            {
                _captureStatus = "Capture interrupted / check History or retry";
                _icon.ShowBalloonTip(BalloonTimeoutMs, "Hotspot", "Collector disconnected before capture completed. Try Capture now again.", ToolTipIcon.Warning);
            }
            _capturePending = false;
            if (_clearPending) _captureStatus = "Clear interrupted / try again";
            _clearPending = false;
        }
        // Keep history visible while reconnecting; replayed incidents replace matching entries below.
        Refresh();
    }

    /// <summary>Updates icon, tooltip, menu checks, and the flyout if it is visible.</summary>
    private void Refresh()
    {
        bool fresh = _lastSample is not null && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - _lastSample.Time <= StaleSample.TotalMilliseconds;
        string health = _connected && fresh ? _lastSample!.Health : "offline";
        _icon.Icon = _icons.GetValueOrDefault(health, _icons["offline"]);

        string tip = !_connected ? "Hotspot: starting collector..."
            : _lastSample is null ? "Hotspot: waiting for data"
            : !fresh ? "Hotspot: measurements delayed"
            : $"Hotspot: {_lastSample.Summary}";
        _icon.Text = tip.Length > MaxTooltipChars ? tip[..MaxTooltipChars] : tip;

        string mode = _lastSample?.Capture.Mode ?? "";
        foreach (ToolStripMenuItem item in _modeItems) item.Checked = (string?)item.Tag == mode;

        if (_flyout.Visible) UpdateFlyout();
    }

    /// <summary>Shows a balloon for a fresh stall incident, at most once per cooldown (backlog incidents are old and skipped).</summary>
    private void MaybeNotify(ServiceMessage incident)
    {
        if (!incident.Stall || incident.Freeze.Length != 0 || _lastSample is null) return; // Backlog precedes the first live sample.
        DateTime end = DateTimeOffset.FromUnixTimeMilliseconds(incident.End).UtcDateTime;
        DateTime now = DateTime.UtcNow;
        if (now - end > FreshIncident || now - _lastBalloon < BalloonCooldown) return;
        _lastBalloon = now;
        _icon.ShowBalloonTip(BalloonTimeoutMs, "Stall detected", incident.Summary, ToolTipIcon.Warning);
    }

    /// <summary>Shows or hides the flyout near the tray.</summary>
    private void ToggleFlyout()
    {
        if (_flyout.Visible)
        {
            _flyout.Hide();
            return;
        }
        UpdateFlyout();
        _flyout.ShowNear(Cursor.Position);
    }

    /// <summary>Keeps capture and delayed-data feedback visible even when Windows suppresses balloons.</summary>
    private void UpdateFlyout()
    {
        string status = CaptureStatus;
        if (_lastSample is not null && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - _lastSample.Time > StaleSample.TotalMilliseconds)
            status = "Data delayed / " + status;
        _flyout.UpdateContent(_connected, _lastSample, _incidents,
            _appFreezeProbe.Current is { } app ? [app] : _hungProbe.Current, _capturePending, status);
    }

    /// <summary>Explains delayed completion without falsely cancelling or submitting a duplicate capture.</summary>
    private string CaptureStatus => _capturePending && DateTime.UtcNow - _captureRequestedAt > CaptureDelayNotice
        ? "Still saving / viewer opens when ready"
        : _captureStatus;

    /// <summary>Shows history inside the existing tray popup, never in another top-level window.</summary>
    private void ShowHistory()
    {
        UpdateFlyout();
        _flyout.ShowHistory();
        if (!_flyout.Visible) _flyout.ShowNear(Cursor.Position);
        else _flyout.Activate();
    }

    /// <summary>Requests a marked incident and opens its timeline once saved (plus WPR when usable).</summary>
    private void CaptureNow()
    {
        if (!_connected)
        {
            _captureStatus = "Disconnected / capture after reconnect";
            _icon.ShowBalloonTip(BalloonTimeoutMs, "Hotspot", "Collector not running; cannot capture.", ToolTipIcon.Info);
            return;
        }
        // Backlog incidents precede the first sample, so do not arm auto-open until they are drained.
        if (_lastSample is null)
        {
            _captureStatus = "Loading / capture when live data arrives";
            _icon.ShowBalloonTip(BalloonTimeoutMs, "Hotspot", "Waiting for collector data; try Capture now again shortly.", ToolTipIcon.Info);
            return;
        }
        if (_capturePending) return; // The collector coalesces requests until its next tick.
        _capturePending = _connection.Send("capture");
        _captureRequestedAt = DateTime.UtcNow;
        _captureStatus = _capturePending
            ? "Saving / viewer opens when ready"
            : "Capture failed / try again";
        _icon.ShowBalloonTip(BalloonTimeoutMs, "Hotspot", _captureStatus, _capturePending ? ToolTipIcon.Info : ToolTipIcon.Warning);
        Refresh();
    }

    /// <summary>Asks the collector to delete every incident; history empties when it confirms with "cleared".</summary>
    private void ClearIncidents()
    {
        _clearPending = _connection.Send("clear");
        _captureStatus = _clearPending ? "Clearing incidents" : "Clear failed / collector offline";
        Refresh();
    }

    /// <summary>Opens the timeline window for <paramref name="incident"/>, replacing any open one.</summary>
    private void ShowTimeline(ServiceMessage incident)
    {
        _timeline?.Close();
        _timeline = new TimelineForm(incident);
        _timeline.HistoryRequested += ShowHistory;
        _timeline.CapturesFolderRequested += OpenCapturesFolder;
        _timeline.FormClosed += (sender, _) =>
        {
            if (ReferenceEquals(sender, _timeline)) _timeline = null;
            ((Form)sender!).Dispose();
        };
        _timeline.Show();
        _timeline.Activate();
    }

    /// <summary>Applies the "Start at sign-in" toggle; reverts the check mark if the registry write fails.</summary>
    private void SetAutostart(ToolStripMenuItem item)
    {
        try
        {
            Autostart.Enabled = item.Checked;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            TrayLog.Write($"autostart change failed: {e.Message}");
            item.Checked = Autostart.Enabled;
        }
    }

    /// <summary>Sets the deep-capture mode on the service.</summary>
    private void SetMode(string mode)
    {
        if (_connection.Send($"mode {mode}")) return;
        _icon.ShowBalloonTip(BalloonTimeoutMs, "Hotspot", "Could not change the recording mode. Wait for the collector to reconnect and try again.", ToolTipIcon.Warning);
    }

    /// <summary>Opens Windows Task Manager without depending on the collector connection.</summary>
    private void OpenTaskManager()
    {
        try
        {
            string taskManager = Path.Combine(Environment.SystemDirectory, "Taskmgr.exe");
            using Process? process = Process.Start(new ProcessStartInfo(taskManager) { UseShellExecute = true });
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            TrayLog.Write($"open Task Manager failed: {e.Message}");
            _icon.ShowBalloonTip(BalloonTimeoutMs, "Hotspot", "Couldn't open Windows Task Manager.", ToolTipIcon.Warning);
        }
    }

    /// <summary>Opens the folder of the last capture, else the service's or console-mode captures folder.</summary>
    private void OpenCapturesFolder()
    {
        string? last = _incidents.First?.Value.Timeline is { Length: > 0 } timeline ? timeline : _lastSample?.Capture.LastFile;
        string[] candidates =
        [
            string.IsNullOrEmpty(last) ? "" : Path.GetDirectoryName(last) ?? "",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Hotspot", "captures"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Hotspot", "captures"),
        ];
        string? folder = candidates.FirstOrDefault(c => c.Length > 0 && Directory.Exists(c));
        if (folder is null)
        {
            _icon.ShowBalloonTip(BalloonTimeoutMs, "Hotspot", "No captures yet.", ToolTipIcon.Info);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = false })?.Dispose();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            TrayLog.Write($"open folder failed: {e.Message}");
        }
    }

    /// <summary>
    /// Draws the app's "heat target" (ring + core, as in assets\hotspot.ico) in a status colour at
    /// the system small-icon size, so it is crisp at any DPI.
    /// </summary>
    private static Icon DrawIcon(Color color)
    {
        const float RingRadius = 0.38f;
        const float RingWidth = 0.14f;
        const float CoreRadius = 0.17f;
        Size size = SystemInformation.SmallIconSize;
        using var bitmap = new Bitmap(size.Width, size.Height);
        using (Graphics g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            float c = (size.Width - 1) / 2f;
            float r = size.Width * RingRadius;
            float core = size.Width * CoreRadius;
            using var pen = new Pen(color, Math.Max(1.5f, size.Width * RingWidth));
            using var brush = new SolidBrush(color);
            g.DrawEllipse(pen, c - r, c - r, 2 * r, 2 * r);
            g.FillEllipse(brush, c - core, c - core, 2 * core, 2 * core);
        }
        IntPtr handle = bitmap.GetHicon();
        try
        {
            return (Icon)Icon.FromHandle(handle).Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr handle);
}

/// <summary>Message-only window that owns the global Ctrl+Alt+L hotkey. Registration failure (key taken) is logged, not fatal.</summary>
internal sealed class HotkeyWindow : NativeWindow, IDisposable
{
    private const int WmHotkey = 0x0312;
    private const int HotkeyId = 1;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModNoRepeat = 0x4000;
    private static readonly IntPtr HwndMessage = new(-3);

    private readonly Action _onHotkey;
    private readonly bool _registered;

    /// <summary>Creates the window and registers the hotkey.</summary>
    public HotkeyWindow(Action onHotkey)
    {
        _onHotkey = onHotkey;
        CreateHandle(new CreateParams { Parent = HwndMessage });
        _registered = RegisterHotKey(Handle, HotkeyId, ModControl | ModAlt | ModNoRepeat, (uint)Keys.L);
        if (!_registered) TrayLog.Write("Ctrl+Alt+L hotkey unavailable (in use by another app)");
    }

    /// <summary>Unregisters the hotkey and destroys the window.</summary>
    public void Dispose()
    {
        if (_registered) UnregisterHotKey(Handle, HotkeyId);
        DestroyHandle();
    }

    /// <summary>Invokes the callback on WM_HOTKEY.</summary>
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmHotkey && m.WParam == HotkeyId) _onHotkey();
        base.WndProc(ref m);
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
}
