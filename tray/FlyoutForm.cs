namespace Hotspot.Tray;

/// <summary>One live diagnosis, two inline trends, and direct capture/history access.</summary>
internal sealed class FlyoutForm : DarkWindow
{
    private const int MaxSamples = 60;
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(10);
    private readonly DiagnosisView _diagnosis = new() { Dock = DockStyle.Top };
    private readonly Sparkline _wake = new() { Dock = DockStyle.Top };
    private readonly Sparkline _resource = new() { Dock = DockStyle.Top };
    private readonly IncidentList _recent = new() { Dock = DockStyle.Fill };
    private readonly Label _status = new DarkLabel { Dock = DockStyle.Bottom, Height = 24, AutoEllipsis = true, ForeColor = DarkUi.Muted };
    private readonly Button _capture;
    private readonly List<ServiceMessage> _samples = [];
    private readonly Panel _live = new() { Dock = DockStyle.Fill };
    private readonly IncidentHistoryView _history;
    private readonly RadioButton _historyTab;
    private readonly RadioButton _liveTab;

    /// <summary>Raised when a recent incident is activated.</summary>
    public event Action<ServiceMessage>? IncidentClicked;
    /// <summary>Raised by Capture; the tray owns the request lifecycle.</summary>
    public event Action? CaptureRequested;
    /// <summary>Raised by history's saved-files action.</summary>
    public event Action? CapturesFolderRequested;

    /// <summary>Builds one dark popup with in-place Live/History navigation and a shared capture action.</summary>
    public FlyoutForm() : base("hotspot", new Size(480, 448))
    {
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        MinimumSize = new Size(432, 448);
        _capture = DarkUi.Action("&Capture now", () => CaptureRequested?.Invoke(), primary: true);
        _capture.AccessibleName = "Capture now";
        _capture.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        _capture.Margin = Padding.Empty;
        _capture.ForeColor = DarkUi.Accent;
        _capture.FlatAppearance.BorderSize = 1;
        _capture.FlatAppearance.BorderColor = DarkUi.Accent;
        _capture.Enabled = false;
        _history = new IncidentHistoryView(OpenIncident, () => CapturesFolderRequested?.Invoke())
        {
            Visible = false
        };
        _liveTab = DarkUi.Tab("&Live");
        _historyTab = DarkUi.Tab("&History");
        _liveTab.Checked = true;
        _historyTab.CheckedChanged += (_, _) => ShowPage(_historyTab.Checked);
        var tabs = new FlowLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, WrapContents = false };
        tabs.Controls.AddRange([_liveTab, _historyTab]);
        var navigation = new TableLayoutPanel
        {
            Dock = DockStyle.Top, Height = 48, ColumnCount = 2, RowCount = 1,
            Padding = new Padding(0, 0, 0, 16)
        };
        navigation.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        navigation.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        navigation.Controls.Add(tabs, 0, 0);
        navigation.Controls.Add(_capture, 1, 0);
        _live.Controls.Add(_recent);
        _live.Controls.Add(_resource);
        _live.Controls.Add(_wake);
        _live.Controls.Add(_diagnosis);
        _live.Controls.Add(_status);
        Controls.Add(_history);
        Controls.Add(_live);
        Controls.Add(navigation);
        _recent.OpenIncident += OpenIncident;
        Deactivate += (_, _) => Hide();
        ShowPage(history: false);
        ResumeLayout(performLayout: true);
    }

    /// <summary>Preserves sample history and focus while making stale, disconnected, and pending states explicit.</summary>
    public void UpdateContent(bool connected, ServiceMessage? sample, IEnumerable<ServiceMessage> incidents, IReadOnlyList<HungWindow> hung,
        bool capturePending = false, string captureStatus = "")
    {
        bool stale = sample is not null && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - sample.Time > StaleAfter.TotalMilliseconds;
        bool ready = connected && sample is not null && !stale;
        _capture.Enabled = connected && sample is not null && !capturePending;
        _capture.Text = capturePending ? "Saving..." : "&Capture now";
        _diagnosis.ShowDiagnosis(ready ? sample : null, !connected ? "Disconnected / reconnecting" : stale ? "Measurements delayed" : sample is null ? "Loading..." : null);
        if (ready && hung.Count > 0)
            _status.Text = $"Not responding: {hung[0].Process} / {hung[0].Duration.TotalSeconds:0}s";
        else _status.Text = captureStatus;
        if (ready && sample is not null) RecordSample(sample);
        IReadOnlyList<ServiceMessage> visible = ready ? _samples : [];
        _wake.UpdateSignal(visible, SignalMetric.AppWake);
        _resource.UpdateSignal(visible, sample is null ? SignalMetric.Cpu : IncidentPresentation.Resource(sample));
        _recent.SetItems(incidents.Take(1));
        _history.UpdateIncidents(incidents);
        _history.UpdateCaptureState(connected && sample is not null, captureStatus);
    }

    /// <summary>Changes only the popup's content, preserving the same handle, position, and dimensions.</summary>
    public void ShowHistory()
    {
        _historyTab.Checked = true;
        _history.FocusSearch();
    }

    /// <summary>Keeps navigation local instead of creating another top-level history window.</summary>
    private void ShowPage(bool history)
    {
        SuspendLayout();
        _live.Visible = !history;
        _history.Visible = history;
        ResumeLayout(performLayout: true);
        if (history) _history.FocusSearch();
    }

    /// <summary>Only choosing an actual incident opens its report; switching to history never opens a form.</summary>
    private void OpenIncident(ServiceMessage incident)
    {
        Hide();
        IncidentClicked?.Invoke(incident);
    }

    /// <summary>Retains the last minute while the popup is hidden, not just while the user is watching it.</summary>
    public void RecordSample(ServiceMessage sample)
    {
        if (_samples.Count > 0 && sample.Time <= _samples[^1].Time) return;
        _samples.Add(sample);
        _samples.RemoveAll(s => sample.Time - s.Time >= TimeSpan.FromSeconds(MaxSamples).TotalMilliseconds);
        if (_samples.Count > MaxSamples) _samples.RemoveAt(0);
    }

    /// <summary>Fits the popup beside the tray after monitor DPI scaling.</summary>
    public void ShowNear(Point anchor)
    {
        PerformAutoScale();
        Rectangle area = Screen.FromPoint(anchor).WorkingArea;
        MinimumSize = new Size(Math.Min(MinimumSize.Width, area.Width), Math.Min(MinimumSize.Height, area.Height));
        Size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
        Location = new Point(Math.Clamp(anchor.X - Width / 2, area.Left, area.Right - Width),
            Math.Clamp(anchor.Y - Height, area.Top, area.Bottom - Height));
        Show();
        Activate();
    }

    /// <summary>The tray popup is reusable; closing it never stops collection.</summary>
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
        base.OnFormClosing(e);
    }
}
