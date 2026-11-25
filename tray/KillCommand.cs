namespace Hotspot.Tray;

/// <summary>
/// One terminal-style kill of a suspect process instance: the first activation arms it and prints the exact command,
/// a second within the window runs it off the UI thread, and the result prints like a shell would.
/// The host owns placement and shows <see cref="Line"/> where its prompt belongs; <see cref="Changed"/> asks it to re-render.
/// </summary>
internal sealed class KillCommand : IDisposable
{
    /// <summary>How long an armed kill waits for its confirming activation.</summary>
    private const int ConfirmMs = 5000;
    /// <summary>How long a kill's result stays on the host's line.</summary>
    private const int OutputMs = 6000;
    private const string KillText = "kill", ConfirmText = "confirm";
    private readonly System.Windows.Forms.Timer _confirmTimer = new() { Interval = ConfirmMs };
    private readonly System.Windows.Forms.Timer _outputTimer = new() { Interval = OutputMs };
    private readonly ToolTip _tip = new() { InitialDelay = 0, ReshowDelay = 0, UseAnimation = false, UseFading = false };
    /// <summary>The suspect that may be killed, or null when there is none.</summary>
    private FindingRow? _target;
    /// <summary>The suspect a first activation armed; only this exact instance can be killed by the confirming one.</summary>
    private FindingRow? _armed;
    /// <summary>The suspect being killed right now, while the attempt runs off the UI thread.</summary>
    private FindingRow? _killing;
    private KillResult? _output;

    /// <summary>The <c>[ kill ]</c> control; hidden while there is nothing to kill.</summary>
    public TerminalButton Button { get; } = new() { Text = KillText, WidestText = ConfirmText, Visible = false };

    /// <summary>Raised whenever the command, its prompt, or its result changes.</summary>
    public event Action? Changed;

    /// <summary>The armed or running command, or the last result, for the host to print; null when there is nothing to say.</summary>
    public string? Line => (_armed ?? _killing) is { } prompt ? Command(prompt) : _output?.Message;

    /// <summary>A prompt or success reads as normal text; a failure reads as an error.</summary>
    public Color LineColor => _armed is not null || _killing is not null || _output is { Killed: true } ? DarkUi.Text : DarkUi.Danger;

    /// <summary>Wires the two-step activation, Esc to cancel, and both timeouts.</summary>
    public KillCommand()
    {
        // Killing cannot be undone, so the first activation only arms it and prints the exact command; a second one within the window runs it.
        Button.Click += (_, _) => { if (_armed is null) Arm(); else Confirm(); };
        Button.KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape && _armed is not null) { Disarm(); e.Handled = true; } };
        _confirmTimer.Tick += (_, _) => Disarm();
        _outputTimer.Tick += (_, _) => { _outputTimer.Stop(); _output = null; Update(); };
    }

    /// <summary>Offers to kill <paramref name="target"/> when <see cref="ProcessKiller.CanTarget"/> allows it; a changed instance disarms a pending kill.</summary>
    public void SetTarget(FindingRow? target)
    {
        _target = ProcessKiller.CanTarget(target) ? target : null;
        if (_armed is not null && !SameInstance(_armed, _target)) Disarm();
        else Update();
    }

    /// <summary>Returns the command to rest without acting.</summary>
    public void Disarm()
    {
        _confirmTimer.Stop();
        _armed = null;
        Update();
    }

    /// <summary>Whether two findings blame the same process instance.</summary>
    private static bool SameInstance(FindingRow a, FindingRow? b) => b is not null && a.Pid == b.Pid && a.Created == b.Created;

    /// <summary>The shell command a confirmed kill runs, printed as the prompt.</summary>
    private static string Command(FindingRow target) => $"$ kill -9 {target.Pid} {target.Culprit}";

    /// <summary>Arms the kill and prints its exact command.</summary>
    private void Arm()
    {
        if (_target is null) return;
        _armed = _target;
        _output = null;
        _outputTimer.Stop();
        _confirmTimer.Start();
        Update();
    }

    /// <summary>Kills the armed instance off the UI thread, then prints the result.</summary>
    private async void Confirm()
    {
        FindingRow? target = _armed;
        _confirmTimer.Stop();
        _armed = null;
        if (target is null) return;
        _killing = target;
        Update();
        KillResult result = await Task.Run(() => ProcessKiller.Kill(target));
        if (Button.IsDisposed) return;
        _killing = null;
        _output = result;
        _outputTimer.Stop();
        _outputTimer.Start();
        Update();
    }

    /// <summary>Brings the control's visibility, word, color and names in line with the state, then tells the host.</summary>
    private void Update()
    {
        // Visible reads false under a hidden parent even when the button would show on reopen.
        Button.Visible = _target is not null || _killing is not null;
        Button.Enabled = _killing is null;
        Button.Armed = _armed is not null;
        Button.Text = _armed is not null ? ConfirmText : KillText;
        if (_target is not null)
        {
            Button.AccessibleName = _armed is not null ? $"Confirm kill {_target.Culprit} PID {_target.Pid}" : $"Kill {_target.Culprit} PID {_target.Pid}";
            Button.AccessibleDescription = _target.Detail.Trim();
            _tip.SetToolTip(Button, _armed is not null ? "Activate again to end it. Esc cancels." : $"End {_target.Culprit} (PID {_target.Pid}) after confirmation.");
        }
        Changed?.Invoke();
    }

    /// <summary>Releases the timers and tooltip; the button is disposed with its parent.</summary>
    public void Dispose()
    {
        _confirmTimer.Dispose();
        _outputTimer.Dispose();
        _tip.Dispose();
    }
}
