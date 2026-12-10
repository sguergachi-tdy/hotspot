using System.Runtime.InteropServices;

namespace Hotspot.Tray;

/// <summary>A dark incident report: one diagnosis above aligned small multiples, with detail on inspection.</summary>
internal sealed class TimelineForm : DarkWindow
{
    private readonly ServiceMessage _incident;
    private readonly TimelineChart _chart;
    private readonly DiagnosisView _diagnosis = new() { Dock = DockStyle.Top };
    private readonly Action<string> _copyToClipboard;
    private readonly Label _status = new DarkLabel { Dock = DockStyle.Bottom, Height = 24, AutoEllipsis = true, ForeColor = DarkUi.Muted };
    /// <summary>Visible lines of answer before the box scrolls; enough for the requested cause, evidence and steps.</summary>
    private const int AnswerLines = 9;
    private const string InvestigateText = "&Investigate", StopText = "&Stop";
    private const string MoreSignalsIcon = "\uE70D", MainSignalsIcon = "\uE70E";
    private readonly Func<string, Action<InvestigationProgress>, CancellationToken, Task<string>> _investigate;
    private readonly Button _investigateButton;
    private readonly Button _signalsButton;
    private readonly Panel _signalsBar = new() { Dock = DockStyle.Bottom, Height = 32, Visible = false };
    private readonly Font _signalsIconFont = DarkUi.IconFont();
    private readonly Panel _answerPanel = new() { Dock = DockStyle.Bottom, Visible = false, Padding = new Padding(0, DarkUi.SectionGap, 0, 0) };
    private readonly Label _answerHeading = new DarkLabel { Dock = DockStyle.Top, ForeColor = DarkUi.Accent, Text = $"copilot / {CopilotInvestigator.DisplayName}" };
    private readonly TextBox _answer = new()
    {
        Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, BorderStyle = BorderStyle.None,
        BackColor = DarkUi.Background, ForeColor = DarkUi.Text, AccessibleName = "Copilot answer"
    };
    /// <summary>Stage, sweep and elapsed time of the investigation, on its own line under the answer heading.</summary>
    private readonly ScanIndicator _progress = new() { Dock = DockStyle.Top };
    private readonly Font _meta = DarkUi.Mono(DarkUi.MetaPt);
    private CancellationTokenSource? _running;
    /// <summary>Retains the last investigation failure across clipboard actions until the user retries.</summary>
    private string? _investigationError;
    private const int TypeFrameMs = 16;
    /// <summary>Slowest typing, in characters per frame: about 120 per second, readable as typing rather than a paste.</summary>
    private const int MinCharsPerFrame = 2;
    /// <summary>Frames in which any backlog is typed out, so a large streamed chunk speeds the typing up instead of falling behind.</summary>
    private const int CatchUpFrames = 20;
    private const int CursorBlinkMs = 530;
    /// <summary>The terminal block cursor at the end of the typed answer.</summary>
    private const string BlockCursor = "\u2588";
    private readonly System.Windows.Forms.Timer _typing = new() { Interval = TypeFrameMs };
    /// <summary>All answer text received so far, with Windows line breaks.</summary>
    private string _received = "";
    /// <summary>How much of <see cref="_received"/> has been typed out.</summary>
    private int _typed;
    /// <summary>Whether the answer area is open; it opens with the first text and then stays for later investigations.</summary>
    private bool _expanded;

    /// <summary>Raised by the report's history action.</summary>
    public event Action? HistoryRequested;
    /// <summary>Raised by the file-recovery action.</summary>
    public event Action? CapturesFolderRequested;

    /// <summary>Keeps the useful incident graphs, removes the Windows frame and verbose duplicated evidence.</summary>
    /// <param name="incident">The incident to report.</param>
    /// <param name="investigate">Answers a prompt, streaming partial text; defaults to Copilot.</param>
    /// <param name="copyToClipboard">Writes the finished report to the clipboard; defaults to the Windows clipboard.</param>
    public TimelineForm(ServiceMessage incident, Func<string, Action<InvestigationProgress>, CancellationToken, Task<string>>? investigate = null,
        Action<string>? copyToClipboard = null)
        : base($"hotspot / {IncidentPresentation.When(incident.Start)} / {IncidentPresentation.Duration(incident)}", new Size(816, 648))
    {
        _incident = incident;
        _copyToClipboard = copyToClipboard ?? (text => Clipboard.SetText(text));
        // Tall enough for every graph lane at its minimum height, the axis and the clue line; each added lane needs 24 more.
        MinimumSize = new Size(680, 656);
        _chart = new TimelineChart(incident) { Dock = DockStyle.Fill };
        var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 40, Padding = new Padding(0, 8, 0, 0) };
        actions.Controls.Add(DarkUi.Action("&History", () => HistoryRequested?.Invoke()));
        actions.Controls.Add(DarkUi.Action("&Copy report", CopyReport));
        actions.Controls.Add(DarkUi.Action("&Files", () => CapturesFolderRequested?.Invoke()));
        _investigate = investigate ?? CopilotInvestigator.InvestigateAsync;
        _investigateButton = DarkUi.Action(InvestigateText, Investigate);
        _investigateButton.AccessibleDescription = $"Asks {CopilotInvestigator.DisplayName} to explain this incident from its saved measurements";
        actions.Controls.Add(_investigateButton);
        _signalsButton = DarkUi.Action(MoreSignalsIcon, ToggleSignals);
        _signalsButton.Font = _signalsIconFont;
        _signalsButton.AutoSize = false;
        _signalsButton.Size = new Size(32, 32);
        _signalsButton.Margin = Padding.Empty;
        _signalsButton.Padding = Padding.Empty;
        _signalsButton.FlatAppearance.BorderSize = 0;
        _signalsButton.AccessibleName = "Show more signals";
        _signalsButton.AccessibleDescription = "Replace the main graph set with the additional measurements";
        _signalsButton.Visible = _chart.HasMoreSignals;
        _signalsBar.Visible = _chart.HasMoreSignals;
        _chart.Controls.Add(_signalsButton);
        _chart.Layout += (_, _) => _signalsButton.Location = new Point(
            Math.Max(0, (_chart.LabelColumnWidth - _signalsButton.Width) / 2), _chart.MetricsBottom);
        _answer.Font = Font;
        _answer.HandleCreated += (_, _) =>
        {
            SetWindowTheme(_answer.Handle, "DarkMode_Explorer", null);
            SendMessage(_answer.Handle, SetMarginsMessage, LeftAndRightMargins, IntPtr.Zero);
        };
        _progress.Font = _meta;
        _typing.Tick += (_, _) => TypeFrame();
        _answerPanel.Controls.Add(_answer);
        _answerPanel.Controls.Add(_progress);
        _answerPanel.Controls.Add(_answerHeading);
        Controls.Add(_chart);
        Controls.Add(_answerPanel);
        Controls.Add(_diagnosis);
        Controls.Add(_signalsBar);
        Controls.Add(_status);
        Controls.Add(actions);
        _chart.SelectionChanged += UpdateEvidence;
        UpdateEvidence();
        if (_chart.Error is not null) _status.Text = "Summary retained / open Files for saved captures";
        ResumeLayout(performLayout: true);
    }

    /// <summary>Toggles the expanded resource graphs in the current report.</summary>
    private void ToggleSignals()
    {
        bool showingMore = _chart.ToggleSignalGroup();
        _signalsButton.Text = showingMore ? MainSignalsIcon : MoreSignalsIcon;
        _signalsButton.AccessibleName = showingMore ? "Show main signals" : "Show more signals";
        _signalsButton.AccessibleDescription = showingMore
            ? "Return to the main incident signals"
            : "Replace the main graph set with the additional measurements";
    }

    /// <summary>The diagnosis follows the selected second instead of pairing a current actor with unrelated peaks.</summary>
    private void UpdateEvidence()
    {
        _diagnosis.ShowDiagnosis(_chart.SelectedSample ?? _incident);
    }

    /// <summary>Starts an investigation, or stops the running one; the answer streams into a panel under the graphs.</summary>
    private async void Investigate()
    {
        if (_running is not null) { _running.Cancel(); return; }
        using var running = _running = new CancellationTokenSource();
        string prompt = CopilotInvestigator.Prompt(_incident, _chart.Seconds);
        _investigateButton.MinimumSize = _investigateButton.Size;
        _investigateButton.Text = StopText;
        if (!_answerPanel.Visible) ShowAnswerPanel();
        _received = "";
        _typed = 0;
        _answer.Text = "";
        _answer.ForeColor = DarkUi.Text;
        _progress.Start();
        _investigationError = null;
        SetStatus($"Investigating with {CopilotInvestigator.DisplayName}: this can take a few minutes", DarkUi.Muted);
        try
        {
            string answer = await _investigate(prompt, progress => BeginInvokeIfOpen(() =>
            {
                if (_running != running) return;
                _progress.Report(progress);
                if (progress.Answer.Length > 0) ShowAnswer(progress.Answer);
            }), running.Token);
            if (IsDisposed) return;
            ShowAnswer(answer);
            _progress.Finish(ScanPhase.Done);
            SetStatus("Suggested by Copilot from the saved measurements; verify before acting", DarkUi.Muted);
        }
        catch (OperationCanceledException) when (running.IsCancellationRequested)
        {
            if (IsDisposed) return;
            _progress.Finish(ScanPhase.Stopped);
            SetStatus("Investigation stopped", DarkUi.Muted);
        }
        catch (Exception e)
        {
            TrayLog.Write($"investigate failed: {e.GetType().Name}: {e.Message}");
            if (IsDisposed) return;
            _progress.Finish(ScanPhase.Fault);
            _investigationError = e is TimeoutException
                ? "Investigation timed out / select Investigate to retry"
                : $"investigate: {FirstLine(e.Message)}";
            SetStatus(_investigationError, DarkUi.Danger);
        }
        finally
        {
            if (_running == running) _running = null;
            if (!IsDisposed) _investigateButton.Text = InvestigateText;
        }
    }

    /// <summary>Opens the panel with only its heading and progress line; the answer area waits for the first text.</summary>
    private void ShowAnswerPanel()
    {
        _progress.Padding = new Padding(0, 0, 0, DarkUi.Scale(DarkUi.ItemGap, DeviceDpi));
        _progress.Height = DarkUi.LineHeight(_meta, DeviceDpi) + _progress.Padding.Bottom;
        _answer.Visible = false;
        _answerPanel.Height = _answerPanel.Padding.Vertical + _answerHeading.Height + _progress.Height;
        _answerPanel.Visible = true;
        Grow(_answerPanel.Height);
    }

    /// <summary>Grows the window by the answer area, so the graphs keep their height.</summary>
    private void ExpandAnswer()
    {
        _expanded = true;
        int lines = AnswerLines * DarkUi.LineHeight(_answer.Font, DeviceDpi);
        _answerPanel.Height += lines;
        _answer.Visible = true;
        Grow(lines);
    }

    /// <summary>Makes the window <paramref name="extra"/> taller, within the screen, in one step.</summary>
    private void Grow(int extra)
    {
        Rectangle area = Screen.FromControl(this).WorkingArea;
        int height = Math.Min(Height + extra, area.Height);
        SetBounds(Left, Math.Clamp(Top, area.Top, area.Bottom - height), Width, height);
        PaintNow();
    }

    /// <summary>Takes the answer so far; text that no longer continues what was typed is retyped from where they differ.</summary>
    private void ShowAnswer(string text)
    {
        string next = text.ReplaceLineEndings("\r\n");
        int same = 0;
        while (same < _typed && same < next.Length && next[same] == _received[same]) same++;
        _typed = same;
        _received = next;

        if (next.Length > 0 && !_expanded) ExpandAnswer();
        // Without animation effects the answer appears as it arrives.
        if (!SystemInformation.UIEffectsEnabled) _typed = next.Length;
        _typing.Start();
        TypeFrame();
    }

    /// <summary>Types the next characters behind a block cursor, which blinks while Copilot is still working and goes away when done.</summary>
    private void TypeFrame()
    {
        int backlog = _received.Length - _typed;
        if (backlog > 0)
        {
            _typed = Math.Min(_received.Length, _typed + Math.Max(MinCharsPerFrame, backlog / CatchUpFrames));
            // Never stop between the two characters of a line break.
            if (_typed < _received.Length && _received[_typed - 1] == '\r') _typed++;
        }
        bool typing = _typed < _received.Length;
        bool blinkOn = !SystemInformation.UIEffectsEnabled || Environment.TickCount64 / CursorBlinkMs % 2 == 0;
        bool cursor = _expanded && (typing || _running is not null && blinkOn);
        string view = _received[.._typed] + (cursor ? BlockCursor : "");
        if (!typing && _running is null) _typing.Stop();
        string current = _answer.Text;
        if (current == view) return;
        int keep = current.EndsWith(BlockCursor, StringComparison.Ordinal) ? current.Length - BlockCursor.Length : current.Length;
        // Appending only the new characters keeps the box from repainting and rescrolling the whole answer every frame.
        if (view.StartsWith(current[..keep], StringComparison.Ordinal))
        {
            _answer.Select(keep, current.Length - keep);
            _answer.SelectedText = view[keep..];
        }
        else _answer.Text = view;
        int lines = _answer.GetLineFromCharIndex(_answer.TextLength) + 1;
        ScrollBars bars = lines * DarkUi.LineHeight(_answer.Font, DeviceDpi) > _answer.ClientSize.Height ? ScrollBars.Vertical : ScrollBars.None;
        if (_answer.ScrollBars != bars) _answer.ScrollBars = bars;
        _answer.SelectionStart = _answer.TextLength;
        _answer.ScrollToCaret();
    }
    /// <summary>Shows an action's status without hiding an investigation failure before the user retries.</summary>
    private void SetStatus(string text, Color color)
    {
        _status.ForeColor = _investigationError is null ? color : DarkUi.Danger;
        _status.Text = _investigationError is not null && text != _investigationError
            ? $"{text} / {_investigationError}" : text;
    }

    /// <summary>Marshals SDK-thread updates to the UI, dropping them once the report is closed.</summary>
    private void BeginInvokeIfOpen(Action action)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(action); }
        catch (InvalidOperationException) { }
    }

    /// <summary>The first line of an error, short enough for the status line.</summary>
    private static string FirstLine(string message) => message.Split('\n', 2)[0].Trim();

    /// <summary>Stops a running investigation with the report.</summary>
    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _running?.Cancel();
        base.OnFormClosed(e);
    }

    /// <summary>Releases the form-owned fonts and timers.</summary>
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) { _meta.Dispose(); _signalsIconFont.Dispose(); _typing.Dispose(); }
    }

    /// <summary>EM_SETMARGINS with EC_LEFTMARGIN | EC_RIGHTMARGIN: zero inner margins put the answer on the heading's text column.</summary>
    private const int SetMarginsMessage = 0xD3;
    private static readonly IntPtr LeftAndRightMargins = 3;

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr window, string? subAppName, string? subIdList);

    /// <summary>Preserves all findings and observed processes for sharing without putting the dump on screen.</summary>
    private void CopyReport()
    {
        ServiceMessage current = _chart.SelectedSample ?? _incident;
        string scope = _chart.SelectedSample is null ? "Incident overview" : $"Selected second {IncidentPresentation.When(current.Time)}";
        string findings = current.Findings.Count > 0
            ? string.Join("\r\n", current.Findings.Select(f => $"{f.Culprit}: {f.Detail}"))
            : IncidentPresentation.Evidence(current);
        string signals = _chart.SelectedSample is null
            ? $"Peak app wake: {_incident.PeakNormalLateMs:0} ms; critical wake: {_incident.PeakRtLateMs:0.0} ms"
            : $"CPU {current.Cpu:0}%; CPU clock {(current.CpuPerformance < 0 ? "not measured" : $"{current.CpuPerformance:0}%")}; " +
              $"GPU {(current.Gpu < 0 ? "not measured" : $"{current.Gpu:0}%")}; memory {current.MemoryLoad:0}%; paging {(current.HardFaults < 0 ? "not measured" : $"{current.HardFaults:0}/s")}; " +
              $"disk {(current.DiskLatencyMs < 0 ? "not measured" : $"{current.DiskLatencyMs:0} ms")}; core DPC/ISR {current.MaxCoreInterrupt:0}%";
        if (_chart.SelectedSample is not null)
            signals += $"\r\nBusiest CPU core (logical) {(current.MaxCoreCpu < 0 ? "not measured" : $"{current.MaxCoreCpu:0}%")}; " +
                $"CPU limit {(current.CpuPerformanceLimit < 0 ? "not measured" : $"{current.CpuPerformanceLimit:0}% of nominal")}; " +
                $"limit flags {(current.CpuLimitFlags < 0 ? "not measured" : $"{current.CpuLimitFlags:0} (raw Windows flags)")}; " +
                $"CPU queue {(current.ProcessorQueue < 0 ? "not measured" : $"{current.ProcessorQueue:0} ready threads")} / {current.LogicalProcessors} logical CPUs; " +
                $"pages read {(current.PagesInput < 0 ? "not measured" : $"{current.PagesInput:0}/s")}, " +
                $"written {(current.PagesOutput < 0 ? "not measured" : $"{current.PagesOutput:0}/s")}; thermal cause unconfirmed" +
                $"\r\nPerformance cores {(current.PerformanceCoreBusy < 0 ? "not measured" : $"{current.PerformanceCoreBusy:0}%")}; " +
                $"efficiency cores {(current.EfficiencyCoreBusy < 0 ? "not measured" : $"{current.EfficiencyCoreBusy:0}%")}; " +
                $"power mode {(current.PowerMode.Length > 0 ? current.PowerMode : "unknown")}\r\n" +
                IncidentPresentation.ResourceReadings(current);
        try
        {
            _copyToClipboard($"Hotspot / {IncidentPresentation.When(_incident.Start)} / {IncidentPresentation.Duration(_incident)}\r\n" +
                $"{scope}\r\nSuspected findings, not proof of cause:\r\n{findings}\r\n{signals}\r\nTimeline: {_incident.Timeline}");
            SetStatus("Report copied", DarkUi.Muted);
        }
        catch (System.Runtime.InteropServices.ExternalException e)
        {
            TrayLog.Write($"copy incident report failed: {e.Message}");
            SetStatus("Clipboard busy / try Copy report again", DarkUi.Danger);
        }
    }
}
