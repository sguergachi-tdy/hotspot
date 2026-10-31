using System.Runtime.InteropServices;

namespace Hotspot.Tray;

/// <summary>A dark incident report: one diagnosis above aligned small multiples, with detail on inspection.</summary>
internal sealed class TimelineForm : DarkWindow
{
    private readonly ServiceMessage _incident;
    private readonly TimelineChart _chart;
    private readonly DiagnosisView _diagnosis = new() { Dock = DockStyle.Top };
    private readonly Label _status = new DarkLabel { Dock = DockStyle.Bottom, Height = 24, AutoEllipsis = true, ForeColor = DarkUi.Muted };
    /// <summary>Visible lines of answer before the box scrolls; enough for the requested cause, evidence and steps.</summary>
    private const int AnswerLines = 9;
    private const string InvestigateText = "&Investigate", StopText = "&Stop";
    private readonly Func<string, Action<string>, CancellationToken, Task<string>> _investigate;
    private readonly Button _investigateButton;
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

    /// <summary>Raised by the report's history action.</summary>
    public event Action? HistoryRequested;
    /// <summary>Raised by the file-recovery action.</summary>
    public event Action? CapturesFolderRequested;

    /// <summary>Keeps the useful incident graphs, removes the Windows frame and verbose duplicated evidence.</summary>
    /// <param name="incident">The incident to report.</param>
    /// <param name="investigate">Answers a prompt, streaming partial text; defaults to Copilot.</param>
    public TimelineForm(ServiceMessage incident, Func<string, Action<string>, CancellationToken, Task<string>>? investigate = null)
        : base($"hotspot / {IncidentPresentation.When(incident.Start)} / {IncidentPresentation.Duration(incident)}", new Size(816, 576))
    {
        _incident = incident;
        MinimumSize = new Size(680, 544);
        _chart = new TimelineChart(incident) { Dock = DockStyle.Fill };
        var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 40, Padding = new Padding(0, 8, 0, 0) };
        actions.Controls.Add(DarkUi.Action("&History", () => HistoryRequested?.Invoke()));
        actions.Controls.Add(DarkUi.Action("&Copy report", CopyReport));
        actions.Controls.Add(DarkUi.Action("&Files", () => CapturesFolderRequested?.Invoke()));
        _investigate = investigate ?? CopilotInvestigator.InvestigateAsync;
        _investigateButton = DarkUi.Action(InvestigateText, Investigate);
        _investigateButton.AccessibleDescription = $"Asks {CopilotInvestigator.DisplayName} to explain this incident from its saved measurements";
        actions.Controls.Add(_investigateButton);
        _answer.Font = Font;
        _answer.HandleCreated += (_, _) =>
        {
            SetWindowTheme(_answer.Handle, "DarkMode_Explorer", null);
            SendMessage(_answer.Handle, SetMarginsMessage, LeftAndRightMargins, IntPtr.Zero);
        };
        _progress.Font = _meta;
        _answerPanel.Controls.Add(_answer);
        _answerPanel.Controls.Add(_progress);
        _answerPanel.Controls.Add(_answerHeading);
        Controls.Add(_chart);
        Controls.Add(_answerPanel);
        Controls.Add(_diagnosis);
        Controls.Add(_status);
        Controls.Add(actions);
        _chart.SelectionChanged += UpdateEvidence;
        UpdateEvidence();
        if (_chart.Error is not null) _status.Text = "Summary retained / open Files for saved captures";
        ResumeLayout(performLayout: true);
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
        _answer.Text = "";
        _answer.ForeColor = DarkUi.Text;
        _progress.Start();
        SetStatus($"Investigating with {CopilotInvestigator.DisplayName}: this can take a few minutes", DarkUi.Muted);
        try
        {
            string answer = await _investigate(prompt, text => BeginInvokeIfOpen(() => { if (_running == running) ShowAnswer(text); }), running.Token);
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
            SetStatus($"investigate: {FirstLine(e.Message)}", DarkUi.Danger);
        }
        finally
        {
            if (_running == running) _running = null;
            if (!IsDisposed) _investigateButton.Text = InvestigateText;
        }
    }

    /// <summary>Grows the window by the answer panel, within the screen, so the graphs keep their height.</summary>
    private void ShowAnswerPanel()
    {
        Rectangle area = Screen.FromControl(this).WorkingArea;
        _progress.Padding = new Padding(0, 0, 0, DarkUi.Scale(DarkUi.ItemGap, DeviceDpi));
        _progress.Height = DarkUi.LineHeight(_meta, DeviceDpi) + _progress.Padding.Bottom;
        _answerPanel.Height = _answerPanel.Padding.Vertical + _answerHeading.Height + _progress.Height + AnswerLines * DarkUi.LineHeight(_answer.Font, DeviceDpi);
        int height = Math.Min(Height + _answerPanel.Height, area.Height);
        _answerPanel.Visible = true;
        SetBounds(Left, Math.Clamp(Top, area.Top, area.Bottom - height), Width, height);
    }

    /// <summary>Replaces the answer text with Windows line breaks, keeping the reader's scroll position at the end while it streams.</summary>
    private void ShowAnswer(string text)
    {
        _answer.Text = text.ReplaceLineEndings("\r\n");
        _progress.SetChars(text.Length);
        int lines = _answer.GetLineFromCharIndex(_answer.TextLength) + 1;
        _answer.ScrollBars = lines * DarkUi.LineHeight(_answer.Font, DeviceDpi) > _answer.ClientSize.Height ? ScrollBars.Vertical : ScrollBars.None;
        _answer.SelectionStart = _answer.TextLength;
        _answer.ScrollToCaret();
    }

    /// <summary>Shows one status line in the given color.</summary>
    private void SetStatus(string text, Color color)
    {
        _status.ForeColor = color;
        _status.Text = text;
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

    /// <summary>Releases the progress line's font.</summary>
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) _meta.Dispose();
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
            : $"CPU {current.Cpu:0}%; memory {current.MemoryLoad:0}%; paging {current.HardFaults:0}/s; " +
              $"disk {(current.DiskLatencyMs < 0 ? "not measured" : $"{current.DiskLatencyMs:0} ms")}; core DPC/ISR {current.MaxCoreInterrupt:0}%";
        try
        {
            Clipboard.SetText($"Hotspot / {IncidentPresentation.When(_incident.Start)} / {IncidentPresentation.Duration(_incident)}\r\n" +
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
