namespace Hotspot.Tray;

/// <summary>One live diagnosis, two inline trends, and direct capture/history access.</summary>
internal sealed class FlyoutForm : DarkWindow
{
    private const int MaxSamples = 60;
    private const int LogicalWidth = 480;
    private const int LogicalMinimumWidth = 432;
    private const int GraphHeight = 48;
    private const int BottleneckLaneHeight = DarkUi.SectionGap;
    private const int ActionGap = DarkUi.SectionGap + DarkUi.ItemGap;
    private const int WmEnterSizeMove = 0x0231;
    private const int WmExitSizeMove = 0x0232;
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(10);
    private readonly DiagnosisView _diagnosis = new(compact: true) { Dock = DockStyle.Top, TabIndex = 0 };
    private readonly Sparkline _memory = new(startsPlayhead: true)
        { TabIndex = 5, Height = GraphHeight + BottleneckLaneHeight, Padding = new Padding(0, BottleneckLaneHeight, 0, 0) };
    private readonly Sparkline _resource = new(startsPlayhead: false)
        { TabIndex = 6, Height = GraphHeight + DarkUi.ItemGap, Padding = new Padding(0, DarkUi.ItemGap, 0, 0) };
    private readonly IncidentList _recent = new(showTime: false, showAge: false) { TabIndex = 3, Visible = false };
    private readonly Font _meta = DarkUi.Mono(DarkUi.MetaPt);
    private readonly Label _recentHeading = new DarkLabel
    {
        TabIndex = 2,
        Text = RecentText, ForeColor = DarkUi.Muted, Visible = false
    };
    private readonly ToolTip _recentAgeTip = new() { UseAnimation = false, UseFading = false };
    private const string RecentText = "Last incident";
    /// <summary>Kills the last incident's suspect from its heading line while that exact instance is still running.</summary>
    private readonly KillCommand _recentKill = new();
    private readonly KillCommand _hungKill = new();
    private readonly Label _status = new DarkLabel
    {
        TabIndex = 4, Padding = new Padding(0, DarkUi.ItemGap, 0, 0),
        AutoEllipsis = true, ForeColor = DarkUi.Muted, Visible = false
    };
    private readonly Panel _actions = new() { TabIndex = 7, Padding = new Padding(0, ActionGap, 0, 0) };
    private ServiceMessage? _liveSample;
    private string? _liveState;
    private HungWindow? _unresponsive;
    private string _captureStatus = "";
    private bool _showHungStatus;
    private long? _reviewTime;
    private bool _reviewPinned;
    private readonly TableLayoutPanel _navigation;
    private readonly Button _capture;
    private readonly Button _taskManager;
    private readonly Button _pin;
    private readonly List<ServiceMessage> _samples = [];
    private readonly List<BottleneckRun> _bottlenecks = [];
    private readonly Panel _live = new() { Dock = DockStyle.Fill };
    private readonly IncidentHistoryView _history;
    private readonly TopCausesView _causes = new() { Visible = false };
    private readonly RadioButton _historyTab;
    private readonly RadioButton _causesTab;
    private readonly RadioButton _liveTab;
    private Screen? _screen;
    private bool _userMoving;

    /// <summary>Raised when a recent incident is activated.</summary>
    public event Action<ServiceMessage>? IncidentClicked;
    /// <summary>Raised by Capture; the tray owns the request lifecycle.</summary>
    public event Action? CaptureRequested;
    /// <summary>Raised when the user asks to open Windows Task Manager.</summary>
    public event Action? TaskManagerRequested;
    /// <summary>Raised by history's saved-files action.</summary>
    public event Action? CapturesFolderRequested;
    /// <summary>Raised once history's Clear has been confirmed; the tray asks the collector to delete incidents.</summary>
    public event Action? ClearRequested;

    /// <summary>Starts at a typical Live height; <see cref="FitToContent"/> then sizes it to what is actually shown.</summary>
    public FlyoutForm() : base("hotspot", new Size(LogicalWidth, 496))
    {
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        MinimumSize = new Size(LogicalMinimumWidth, 256);
        _pin = AddTitleAction(DarkUi.PinIcon, "Keep on top", TogglePin);
        _capture = DarkUi.Action("&Capture now", () => CaptureRequested?.Invoke());
        _capture.AccessibleName = "Capture now";
        _capture.Margin = Padding.Empty;
        _capture.ForeColor = DarkUi.Accent;
        _capture.FlatAppearance.BorderSize = 1;
        _capture.FlatAppearance.BorderColor = DarkUi.Accent;
        _capture.Enabled = false;
        _diagnosis.SetCaptureAction(_capture);
        Button powerModeButton = _diagnosis.PowerModeButton;
        _taskManager = DarkUi.Action("Task &Manager", () => TaskManagerRequested?.Invoke());
        _taskManager.Margin = Padding.Empty;
        _taskManager.TabIndex = 2;
        _actions.Controls.Add(_capture);
        _actions.Controls.Add(powerModeButton);
        _actions.Controls.Add(_taskManager);
        _history = new IncidentHistoryView(OpenIncident, () => CapturesFolderRequested?.Invoke(), () => ClearRequested?.Invoke())
        {
            Visible = false
        };
        _liveTab = DarkUi.Tab("&Live");
        _historyTab = DarkUi.Tab("&History");
        _causesTab = DarkUi.Tab("&Top causes");
        _liveTab.Checked = true;
        _liveTab.CheckedChanged += (_, _) => { if (_liveTab.Checked) ShowPage(_live); };
        _historyTab.CheckedChanged += (_, _) => { if (_historyTab.Checked) ShowPage(_history); };
        _causesTab.CheckedChanged += (_, _) => { if (_causesTab.Checked) ShowPage(_causes); };
        _causes.CauseChosen += ShowCause;
        var tabs = new FlowLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, WrapContents = false };
        tabs.Controls.AddRange([_liveTab, _historyTab, _causesTab]);
        _navigation = new TableLayoutPanel
        {
            Dock = DockStyle.Top, Height = 32 + DarkUi.SectionGap + DarkUi.Grid, ColumnCount = 1, RowCount = 1,
            // The tab underline is ink at the box edge, unlike text lines with built-in leading; one extra grid step evens the section gap.
            Padding = new Padding(0, 0, 0, DarkUi.SectionGap + DarkUi.Grid)
        };
        _navigation.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _navigation.Controls.Add(tabs, 0, 0);
        _recentHeading.Font = _meta;
        _recent.Font = _meta;
        _recentKill.Button.Font = _meta;
        _recentKill.Changed += RenderRecentHeading;
        _recentHeading.Controls.Add(_recentKill.Button);
        _recentHeading.SizeChanged += (_, _) => RenderRecentHeading();
        _recentHeading.VisibleChanged += (_, _) => RenderRecentHeading();
        _status.Font = _meta;
        _hungKill.Button.Font = _meta;
        _hungKill.Changed += RenderStatus;
        _status.Controls.Add(_hungKill.Button);
        _status.SizeChanged += (_, _) => RenderStatus();
        _status.VisibleChanged += (_, _) => { if (_status.Visible) RenderStatus(); };
        foreach (Sparkline graph in new[] { _memory, _resource })
        {
            graph.StepRequested += StepThroughSamples;
            graph.ReviewRequested += PinSample;
            graph.PreviewRequested += time => { if (!_reviewPinned) ReviewSample(time); };
        }
        VisibleChanged += (_, _) => { if (!Visible) LeaveLive(); };
        _live.Controls.Add(_actions);
        _live.Controls.Add(_recent);
        _live.Controls.Add(_recentHeading);
        _live.Controls.Add(_status);
        _live.Controls.Add(_diagnosis);
        _live.Controls.Add(_memory);
        _live.Controls.Add(_resource);
        _live.Layout += (_, _) => ArrangeLiveDetails();
        Controls.Add(_causes);
        Controls.Add(_history);
        Controls.Add(_live);
        Controls.Add(_navigation);
        _recent.OpenIncident += OpenIncident;
        Deactivate += (_, _) => { if (!TopMost) Hide(); };
        ShowPage(_live);
        ResumeLayout(performLayout: true);
        // Fit using the reserved height, not the diagnosis's changing visible content.
        _diagnosis.SizeChanged += (_, _) => FitToContent();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    /// <summary>WinForms rescales fonts on a DPI change but sizes the window from a suggested rectangle clamped by the old size limits,
    /// which left a narrow window clipping every line; rebuild the size from logical units at the new DPI.</summary>
    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        SetStatusPadding(_showHungStatus);
        RestoreLayout();
    }

    /// <summary>A monitor was added, removed, or rearranged; the event arrives on a system thread, so restore on the UI thread.</summary>
    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (IsHandleCreated && !IsDisposed) BeginInvoke(RestoreLayout);
    }

    /// <summary>Sizes the popup from its logical width at the current DPI and, unless the user is dragging it, re-docks it above the tray,
    /// since its previous monitor or work area may no longer exist.</summary>
    private void RestoreLayout()
    {
        _screen = Screen.AllScreens.FirstOrDefault(s => s.DeviceName == _screen?.DeviceName) ?? Screen.PrimaryScreen;
        Rectangle area = (_screen ?? Screen.FromControl(this)).WorkingArea;
        MaximumSize = new Size(area.Width, MaximumSize.Height);
        MinimumSize = new Size(MinimumPopupWidth(area), MinimumSize.Height);
        int width = Math.Min(Math.Max(Px(LogicalWidth), MinimumSize.Width), area.Width);
        if (Width != width) Width = width;
        FitToContent();
        if (!Visible || _userMoving || _screen is null) return;
        Rectangle docked = DockedBounds(_screen);
        if (Bounds != docked) Bounds = docked;
        PaintNow();
    }

    /// <summary>Keeps all three bottom actions on one line at the current display scale.</summary>
    private int MinimumPopupWidth(Rectangle area)
    {
        int actionsWidth = _capture.GetPreferredSize(Size.Empty).Width + _diagnosis.PowerModeActionWidth +
            _taskManager.GetPreferredSize(Size.Empty).Width + 2 * Px(DarkUi.ItemGap);
        return Math.Min(area.Width, Math.Max(Px(LogicalMinimumWidth), Padding.Horizontal + actionsWidth));
    }

    /// <summary>Tracks the user's drag, so a DPI change while crossing monitors resizes the popup without snapping it back to the tray.</summary>
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmEnterSizeMove) _userMoving = true;
        else if (m.Msg == WmExitSizeMove) _userMoving = false;
        base.WndProc(ref m);
    }

    /// <summary>Preserves sample history and focus while making stale, disconnected, and pending states explicit.</summary>
    public void UpdateContent(bool connected, ServiceMessage? sample, IEnumerable<ServiceMessage> incidents, IReadOnlyList<HungWindow> hung,
        bool capturePending = false, string captureStatus = "")
    {
        bool stale = sample is not null && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - sample.Time > StaleAfter.TotalMilliseconds;
        bool ready = connected && sample is not null && !stale;
        _capture.Enabled = connected && sample is not null && !capturePending;
        _capture.Text = capturePending ? "Saving..." : "&Capture now";
        _liveSample = ready ? sample : null;
        _liveState = !connected ? "Disconnected / reconnecting" : stale ? "Measurements delayed" : sample is null ? "Loading..." : null;
        _unresponsive = ready ? hung.FirstOrDefault() : null;
        _captureStatus = captureStatus;
        if (_liveSample is not null) RecordSample(_liveSample);
        RenderLive();
        _recent.SetItems(incidents.Take(1));
        bool hasRecent = _recent.Items.Count > 0;
        RenderRecentHeading();
        _recentHeading.Visible = hasRecent;
        _recent.Visible = hasRecent;
        FindingRow? recentCause = hasRecent ? IncidentPresentation.Cause((ServiceMessage)_recent.Items[0]) : null;
        // A past incident's suspect may have exited or its PID been reused, so only a still-running exact instance is offered.
        _recentKill.SetTarget(recentCause is not null && ProcessKiller.CanTarget(recentCause) && ProcessKiller.IsRunning(recentCause) ? recentCause : null);
        _history.UpdateIncidents(incidents);
        _history.UpdateCaptureState(connected && sample is not null, captureStatus);
        _causes.UpdateIncidents(incidents);
        FitToContent();
    }

    /// <summary>Keeps both graphs and the diagnosis on the same recorded second, without making past processes actionable.</summary>
    private void RenderLive()
    {
        int selected = _liveSample is not null && _reviewTime is long time ? _samples.FindIndex(s => s.Time == time) : -1;
        if (selected < 0)
        {
            _reviewTime = null;
            _reviewPinned = false;
        }
        ServiceMessage? shown = selected < 0 ? _liveSample : _samples[selected];
        FindingRow? hungTarget = selected < 0 ? _unresponsive?.Target : null;
        FindingRow? cause = shown is null ? null : IncidentPresentation.Cause(shown);
        bool sameProcess = hungTarget is not null && cause is not null && hungTarget.Pid == cause.Pid && hungTarget.Created == cause.Created;
        _diagnosis.ShowDiagnosis(shown, _liveState, live: _liveSample is not null && selected < 0 && !sameProcess, reviewing: selected >= 0);
        _hungKill.SetTarget(hungTarget);
        IReadOnlyList<ServiceMessage> visible = _liveSample is null ? [] : _samples;
        _memory.UpdateSignal(visible, SignalMetric.Memory, selected, _liveSample is null ? [] : _bottlenecks);
        _resource.UpdateSignal(visible, SignalMetric.Cpu, selected);
    }

    /// <summary>Escape exits a mouse preview without dismissing the popup, even if the graph does not have focus.</summary>
    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (keyData != Keys.Escape || _reviewTime is null) return base.ProcessDialogKey(keyData);
        PinSample(null);
        return true;
    }

    /// <summary>Moves by real samples, not imaginary data in recording gaps. The newest sample resumes Live.</summary>
    private void StepThroughSamples(int delta)
    {
        if (_liveSample is null || _samples.Count == 0) return;
        int current = _reviewTime is long time ? _samples.FindIndex(s => s.Time == time) : _samples.Count - 1;
        int next = Math.Clamp(current + delta, 0, _samples.Count - 1);
        PinSample(next == _samples.Count - 1 ? null : _samples[next].Time);
    }

    /// <summary>Keeps a clicked or keyboard-selected sample until the user returns to Live.</summary>
    private void PinSample(long? time)
    {
        _reviewPinned = time.HasValue;
        ReviewSample(time);
    }

    /// <summary>Updates the timestamp and readings only when the reviewed second changes.</summary>
    private void ReviewSample(long? time)
    {
        if (_reviewTime == time) return;
        _reviewTime = time;
        RenderLive();
    }

    /// <summary>Places the shared status row around Last incident without moving the graphs or bottom controls.</summary>
    private void ArrangeLiveDetails()
    {
        int actionHeight = _capture.Height;
        _actions.SetBounds(0, _live.ClientSize.Height - _actions.Height, _live.ClientSize.Width, _actions.Height);
        Place(_resource, _actions.Top - _resource.Height);
        Place(_memory, _resource.Top - _memory.Height);
        int headingTop = _memory.Top - _status.Height - _recent.Height - _recentHeading.Height;
        int statusTop = _memory.Top - _status.Height;
        if (_showHungStatus)
        {
            // Use the diagnosis's spare space first; a full diagnosis needs the reserved status row instead.
            statusTop = Math.Clamp(_diagnosis.Bottom, headingTop - _status.Height, headingTop);
            headingTop = statusTop + _status.Height;
        }
        Place(_recentHeading, headingTop);
        Place(_recent, headingTop + _recentHeading.Height);
        Place(_status, statusTop);
        _capture.SetBounds(0, _actions.Padding.Top, _capture.Width, actionHeight);
        _diagnosis.PowerModeButton.SetBounds(_capture.Right + DarkUi.Scale(DarkUi.ItemGap, DeviceDpi), _capture.Top,
            _diagnosis.PowerModeActionWidth, actionHeight);
        _taskManager.SetBounds(_actions.ClientSize.Width - _taskManager.Width, _capture.Top, _taskManager.Width, actionHeight);

        void Place(Control row, int y)
        {
            row.SetBounds(0, y, _live.ClientSize.Width, row.Height);
        }
    }

    /// <summary>Sizes the popup once to hold the Live page's largest content: the diagnosis, incident/status rows and control strip are always reserved,
    /// so live updates never resize the window; resizing showed unpainted area for a frame. The taskbar-side edge stays put; History shares the height.</summary>
    private void FitToContent()
    {
        // The heading's text box is one measured meta line, like the diagnosis eyebrow above its title, so both headings sit equally close to their content.
        int headingHeight = DarkUi.LineHeight(_meta, DeviceDpi);
        if (_recentHeading.Height != headingHeight) _recentHeading.Height = headingHeight;
        if (_recent.Height != _recent.RowTextHeight) _recent.Height = _recent.RowTextHeight;
        int statusHeight = _status.Padding.Vertical + headingHeight;
        if (_status.Height != statusHeight) _status.Height = statusHeight;
        int actionsHeight = _capture.Height + _actions.Padding.Top;
        if (_actions.Height != actionsHeight) _actions.Height = actionsHeight;
        int height = Padding.Vertical + _navigation.Height + _diagnosis.ReservedHeight + _memory.Height + _resource.Height
            + _recentHeading.Height + _recent.RowTextHeight + _status.Height + _actions.Height;
        Rectangle area = (_screen ?? Screen.FromControl(this)).WorkingArea;
        height = Math.Min(height, area.Height);
        if (Height == height && MinimumSize.Height == height && MaximumSize.Height == height) return;
        bool taskbarAbove = _screen is not null && area.Top > _screen.Bounds.Top;
        var target = new Rectangle(Left, taskbarAbove ? Top : Bottom - height, Width, height);
        // Each size limit that excludes the current height resizes the window by itself, and the compositor shows every step:
        // shrinking first lifted the bottom edge and exposed the window behind. Loosen the limits, move and resize in one step, then pin them.
        MinimumSize = new Size(MinimumSize.Width, Math.Min(Height, height));
        MaximumSize = new Size(area.Width, Math.Max(Height, height));
        Bounds = target;
        MinimumSize = new Size(MinimumSize.Width, height);
        MaximumSize = new Size(area.Width, height);
        PaintNow();
    }

    /// <summary>Shows the alert or capture status without changing the reserved height.</summary>
    private void RenderStatus()
    {
        HungWindow? unresponsive = _reviewTime is null ? _unresponsive : null;
        bool showHungStatus = unresponsive is not null || _hungKill.Line is not null;
        if (_showHungStatus != showHungStatus)
        {
            _showHungStatus = showHungStatus;
            _status.TabIndex = showHungStatus ? 1 : 4;
            SetStatusPadding(showHungStatus);
            _live.PerformLayout();
        }
        string text = unresponsive is null ? _captureStatus : $"Not responding: {unresponsive.Process} / {IncidentPresentation.FreezeDuration((long)unresponsive.Duration.TotalMilliseconds)}";
        _status.Visible = showHungStatus || text.Length > 0;
        RenderCommandLine(_status, _hungKill, text, unresponsive is null ? DarkUi.Muted : DarkUi.Accent);
    }

    /// <summary>Uses the reserved item gap below a Not responding warning and above ordinary capture status.</summary>
    private void SetStatusPadding(bool warning)
    {
        int gap = DarkUi.Scale(DarkUi.ItemGap, DeviceDpi);
        var padding = warning ? new Padding(0, 0, 0, gap) : new Padding(0, gap, 0, 0);
        if (_status.Padding != padding) _status.Padding = padding;
    }

    /// <summary>Keeps the saved time visible and exposes the relative age on hover.</summary>
    private void RenderRecentHeading()
    {
        var incident = _recent.Items.Count > 0 ? (ServiceMessage)_recent.Items[0] : null;
        string text = incident is null ? RecentText : $"{RecentText} / {IncidentPresentation.When(incident.Start)}";
        RenderCommandLine(_recentHeading, _recentKill, text, DarkUi.Muted);
        string age = incident is not null && _recentKill.Line is null
            ? IncidentPresentation.Age(incident.Start, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) : "";
        if ((_recentAgeTip.GetToolTip(_recentHeading) ?? "") != age)
        {
            _recentAgeTip.SetToolTip(_recentHeading, age);
            _recentHeading.AccessibleDescription = age;
        }
    }

    /// <summary>Shares the line between its text or command result and the right-aligned action.</summary>
    private void RenderCommandLine(Label label, KillCommand command, string text, Color color)
    {
        TerminalButton button = command.Button;
        int reserve = 0;
        if (button.Visible)
        {
            button.FitTo(DarkUi.LineHeight(_meta, DeviceDpi));
            button.Location = new Point(label.Width - button.Width, label.Padding.Top);
            reserve = button.Width + DarkUi.Scale(DarkUi.ItemGap, DeviceDpi);
        }
        if (label.Padding.Right != reserve) label.Padding = label.Padding with { Right = reserve };
        label.Text = command.Line ?? text;
        label.ForeColor = command.Line is not null ? command.LineColor : color;
    }

    /// <summary>Reopening Live starts with current measurements and no pending confirmations.</summary>
    private void LeaveLive()
    {
        _recentKill.Disarm();
        _hungKill.Disarm();
        PinSample(null);
    }

    /// <summary>Changes only the popup's content, preserving the same handle, position, and dimensions.</summary>
    public void ShowHistory()
    {
        _historyTab.Checked = true;
        _history.FocusSearch();
    }

    /// <summary>Clears the Top causes history when the collector confirms deletion.</summary>
    public void ClearCauses() => _causes.Clear();

    /// <summary>Keeps navigation local instead of creating another top-level window; Top causes re-reads the saved log each time it opens.</summary>
    private void ShowPage(Control page)
    {
        if (page != _live) LeaveLive();
        SuspendLayout();
        _live.Visible = page == _live;
        _history.Visible = page == _history;
        _causes.Visible = page == _causes;
        ResumeLayout(performLayout: true);
        if (page == _live) ArrangeLiveDetails();
        if (page == _history) _history.FocusSearch();
        if (page == _causes) { _causes.Reload(); _causes.FocusList(); }
    }

    /// <summary>Shows a chosen cause's incidents in History, in place.</summary>
    private void ShowCause(string name)
    {
        _history.Search(name);
        _historyTab.Checked = true;
    }

    /// <summary>Only choosing an actual incident opens its report; switching to history never opens a form. A pinned popup stays open beside it.</summary>
    private void OpenIncident(ServiceMessage incident)
    {
        if (!TopMost) Hide();
        IncidentClicked?.Invoke(incident);
    }

    /// <summary>Keeps the popup above other windows when pinned and updates the pin icon.</summary>
    private void TogglePin()
    {
        TopMost = !TopMost;
        _pin.Text = TopMost ? DarkUi.PinnedIcon : DarkUi.PinIcon;
        _pin.ForeColor = TopMost ? DarkUi.Accent : DarkUi.Text;
        _pin.AccessibleName = TopMost ? "Unpin" : "Keep on top";
        Invalidate();
    }

    /// <summary>Retains the last minute while the popup is hidden, not just while the user is watching it.</summary>
    public void RecordSample(ServiceMessage sample)
    {
        ServiceMessage? previous = _samples.Count > 0 ? _samples[^1] : null;
        if (previous is not null && sample.Time <= previous.Time) return;
        var diagnosis = Bottleneck(sample);
        if (diagnosis != default)
        {
            if (previous is not null && SignalPlot.AreAdjacent(previous, sample) && diagnosis == Bottleneck(previous))
                _bottlenecks[^1] = _bottlenecks[^1] with { End = sample.Time };
            else
                _bottlenecks.Add(new(sample.Time, sample.Time));
        }
        _samples.Add(sample);
        _samples.RemoveAll(s => sample.Time - s.Time >= TimeSpan.FromSeconds(MaxSamples).TotalMilliseconds);
        if (_samples.Count > MaxSamples) _samples.RemoveAt(0);
        long oldest = _samples[0].Time;
        _bottlenecks.RemoveAll(run => run.End < oldest);
        if (_bottlenecks.Count > 0 && _bottlenecks[0].Start < oldest)
            _bottlenecks[0] = _bottlenecks[0] with { Start = oldest };
    }

    /// <summary>Groups detected issues by cause, not by changes in the readings.</summary>
    private static (string? Category, string? Culprit) Bottleneck(ServiceMessage sample)
    {
        if (IncidentPresentation.Cause(sample) is { } cause) return (cause.Category, cause.Culprit);
        return sample.Stall ? ("stall", null) : default;
    }

    /// <summary>Shows the popup docked to the notification-area corner of the taskbar's screen.</summary>
    public void ShowNear(Point anchor)
    {
        PerformAutoScale();
        _screen = TaskbarScreen(anchor);
        FitToContent();
        // Docking while hidden is free; if the target monitor's DPI differs, the rescale and re-dock happen while still cloaked.
        if (!Visible) Bounds = DockedBounds(_screen);
        Show();
        Activate();
    }

    /// <summary>Re-docks at the target monitor's DPI before the first frame is revealed; an unchanged position costs nothing.</summary>
    protected override void OnBeforeReveal()
    {
        if (_screen is null) return;
        Rectangle area = _screen.WorkingArea;
        MinimumSize = new Size(MinimumPopupWidth(area), Math.Min(MinimumSize.Height, area.Height));
        FitToContent();
        Rectangle docked = DockedBounds(_screen);
        if (Bounds != docked) Bounds = docked;
        ArrangeLiveDetails();
    }

    /// <summary>The popup's current size fitted to the work area and placed at the tray corner with one grid step of clearance.</summary>
    private Rectangle DockedBounds(Screen screen)
    {
        Rectangle area = screen.WorkingArea, bounds = screen.Bounds;
        int gap = Px(DarkUi.Grid);
        var size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
        // The tray sits at the right end of a horizontal taskbar and the bottom of a vertical one.
        int x = area.Left > bounds.Left ? area.Left + gap : area.Right - size.Width - gap;
        int y = area.Top > bounds.Top ? area.Top + gap : area.Bottom - size.Height - gap;
        return new Rectangle(new Point(Math.Max(area.Left, x), Math.Max(area.Top, y)), size);
    }

    /// <summary>The screen whose taskbar was clicked; keyboard and menu invocations use the primary taskbar, which hosts the tray.</summary>
    private static Screen TaskbarScreen(Point anchor)
    {
        Screen screen = Screen.FromPoint(anchor);
        return screen.Bounds.Contains(anchor) && !screen.WorkingArea.Contains(anchor) ? screen : Screen.PrimaryScreen ?? screen;
    }

    /// <summary>The tray popup is reusable; closing it never stops collection.</summary>
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
        base.OnFormClosing(e);
    }

    /// <summary>Releases the heading font and the static display-change subscription, which would otherwise keep this popup alive.</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing) Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        base.Dispose(disposing);
        if (disposing) { _meta.Dispose(); _recentAgeTip.Dispose(); _recentKill.Dispose(); _hungKill.Dispose(); }
    }
}
