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
    private static readonly TimeSpan BalloonCooldown = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FreshIncident = TimeSpan.FromSeconds(30);

    private readonly NotifyIcon _icon;
    private readonly Dictionary<string, Icon> _icons;
    private readonly FlyoutForm _flyout;
    private readonly HungWindowProbe _hungProbe = new();
    private readonly CollectorSupervisor _collector = new();
    private readonly ServiceConnection _connection;
    private readonly HotkeyWindow _hotkey;
    private readonly LinkedList<ServiceMessage> _incidents = new();
    private readonly ToolStripMenuItem[] _modeItems;
    private ServiceMessage? _lastSample;
    private bool _connected;
    private bool _capturePending;
    private DateTime _lastBalloon = DateTime.MinValue;
    private TimelineForm? _timeline;

    /// <summary>Builds the UI and starts connecting to the service.</summary>
    public TrayContext()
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

        var menu = new ContextMenuStrip();
        menu.Items.Add("Show hotspots", null, (_, _) => ToggleFlyout());
        menu.Items.Add("Capture now (Ctrl+Alt+L)", null, (_, _) => CaptureNow());
        menu.Items.Add(deepCapture);
        menu.Items.Add("Open captures folder", null, (_, _) => OpenCapturesFolder());
        Autostart.Initialize();
        var startAtSignIn = new ToolStripMenuItem("Start at sign-in") { CheckOnClick = true, Checked = Autostart.Enabled };
        startAtSignIn.Click += (_, _) => SetAutostart(startAtSignIn);
        menu.Items.Add(startAtSignIn);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitThread());

        _icon = new NotifyIcon { ContextMenuStrip = menu, Visible = true };
        _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ToggleFlyout(); };

        _flyout = new FlyoutForm();
        _flyout.IncidentClicked += ShowTimeline;
        _hotkey = new HotkeyWindow(CaptureNow);

        var ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _connection = new ServiceConnection(ui, OnMessage, OnConnectedChanged, _collector.EnsureRunning);
        Refresh();
    }

    /// <summary>Releases native resources (icons, hotkey) and stops background work.</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _connection.Dispose();
            _hungProbe.Dispose();
            _hotkey.Dispose();
            _icon.Visible = false;
            _icon.Dispose();
            _flyout.Dispose();
            _timeline?.Dispose();
            foreach (Icon icon in _icons.Values) icon.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>Routes a service message: samples refresh the UI, incidents go to history.</summary>
    private void OnMessage(ServiceMessage message)
    {
        if (message.Type == "sample")
        {
            _lastSample = message;
        }
        else if (message.Type == "incident")
        {
            _incidents.AddFirst(message);
            if (_incidents.Count > MaxIncidents) _incidents.RemoveLast();
            MaybeNotify(message);
            if (_capturePending && message.Marked)
            {
                _capturePending = false;
                if (!string.IsNullOrEmpty(message.Timeline)) ShowTimeline(message);
                else _icon.ShowBalloonTip(BalloonTimeoutMs, "Hotspot", "Could not save the incident timeline.", ToolTipIcon.Warning);
            }
        }
        Refresh();
    }

    /// <summary>Tracks connection state; on disconnect, stale data is dropped so nothing misleading is shown.</summary>
    private void OnConnectedChanged(bool connected)
    {
        if (_connected == connected) return;
        _connected = connected;
        if (connected) _collector.OnConnected();
        if (!connected)
        {
            _lastSample = null;
            if (_capturePending)
                _icon.ShowBalloonTip(BalloonTimeoutMs, "Hotspot", "Collector disconnected before capture completed. Try Capture now again.", ToolTipIcon.Warning);
            _capturePending = false;
        }
        else _incidents.Clear();  // the service resends its backlog on connect
        Refresh();
    }

    /// <summary>Updates icon, tooltip, menu checks, and the flyout if it is visible.</summary>
    private void Refresh()
    {
        string health = _connected && _lastSample is not null ? _lastSample.Health : "offline";
        _icon.Icon = _icons.GetValueOrDefault(health, _icons["offline"]);

        string tip = !_connected ? "Hotspot: starting collector..."
            : _lastSample is null ? "Hotspot: waiting for data"
            : $"Hotspot: {_lastSample.Summary}";
        _icon.Text = tip.Length > MaxTooltipChars ? tip[..MaxTooltipChars] : tip;

        string mode = _lastSample?.Capture.Mode ?? "";
        foreach (ToolStripMenuItem item in _modeItems) item.Checked = (string?)item.Tag == mode;

        if (_flyout.Visible) _flyout.UpdateContent(_connected, _lastSample, _incidents, _hungProbe.Current);
    }

    /// <summary>Shows a balloon for a fresh stall incident, at most once per cooldown (backlog incidents are old and skipped).</summary>
    private void MaybeNotify(ServiceMessage incident)
    {
        if (!incident.Stall) return;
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
        _flyout.UpdateContent(_connected, _lastSample, _incidents, _hungProbe.Current);
        _flyout.ShowNear(Cursor.Position);
    }

    /// <summary>Requests a marked incident and opens its timeline once saved (plus WPR when usable).</summary>
    private void CaptureNow()
    {
        if (!_connected)
        {
            _icon.ShowBalloonTip(BalloonTimeoutMs, "Hotspot", "Collector not running; cannot capture.", ToolTipIcon.Info);
            return;
        }
        // Backlog incidents precede the first sample, so do not arm auto-open until they are drained.
        if (_lastSample is null)
        {
            _icon.ShowBalloonTip(BalloonTimeoutMs, "Hotspot", "Waiting for collector data; try Capture now again shortly.", ToolTipIcon.Info);
            return;
        }
        if (_capturePending) return; // The collector coalesces requests until its next tick.
        _capturePending = _connection.Send("capture");
        _icon.ShowBalloonTip(BalloonTimeoutMs, "Hotspot", _capturePending
            ? "Capture requested. The incident viewer will open when saved."
            : "Could not request capture. Try Capture now again.", _capturePending ? ToolTipIcon.Info : ToolTipIcon.Warning);
    }

    /// <summary>Opens the timeline window for <paramref name="incident"/>, replacing any open one.</summary>
    private void ShowTimeline(ServiceMessage incident)
    {
        _timeline?.Close();
        _timeline = new TimelineForm(incident);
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
    private void SetMode(string mode) => _connection.Send($"mode {mode}");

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
