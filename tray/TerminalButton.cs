using System.ComponentModel;
using System.Diagnostics;

namespace Hotspot.Tray;

/// <summary>
/// A shell-style command, drawn as <c>[ word ]</c> with no box: muted at rest and red only on hover, keyboard focus, or while armed.
/// Hover eases in over a few frames: the brackets open by one character from a right-anchored <c>]</c>, the word warms to red, and registration marks draw in at the corners.
/// The control's width is reserved for its widest word and fully open brackets, so nothing beside it ever moves.
/// </summary>
internal sealed class TerminalButton : Button, DarkUi.IPointerState
{
    /// <summary>Ease-in length; short enough that a quick pass of the pointer still reads as a response, not a show.</summary>
    private const int TransitionMs = 140;
    private const int FrameMs = 15;
    /// <summary>Logical length of each corner registration mark when fully drawn.</summary>
    private const int MarkLength = 4;
    private readonly System.Windows.Forms.Timer _frames = new() { Interval = FrameMs };
    private readonly Stopwatch _clock = new();
    private float _progress;
    private float _from;
    private bool _armed;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] public bool Hover { get; set; }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] public bool Pressed { get; set; }

    /// <summary>The word reserved by <see cref="FitTo"/>; the control never resizes when <see cref="Control.Text"/> changes to a shorter word.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] public string WidestText { get; set; } = "";

    /// <summary>Armed means the next activation acts: the command stays fully red and open until it is disarmed.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Armed
    {
        get => _armed;
        set
        {
            if (_armed == value) return;
            _armed = value;
            // Arming is a safety state, not a flourish: it shows fully at once; only the return to rest eases.
            if (value) { _progress = 1; _frames.Stop(); Invalidate(); }
            else Animate();
        }
    }

    /// <summary>Paints off-screen in one blit and animates toward the pointer, focus, and armed state.</summary>
    public TerminalButton()
    {
        DoubleBuffered = true;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        BackColor = DarkUi.Background;
        ForeColor = DarkUi.Muted;
        UseVisualStyleBackColor = false;
        Cursor = Cursors.Hand;
        Margin = Padding.Empty;
        DarkUi.TrackPointer(this);
        MouseEnter += (_, _) => Animate();
        MouseLeave += (_, _) => Animate();
        _frames.Tick += (_, _) => Step();
        EnabledChanged += (_, _) => Animate();
    }

    /// <summary>Whether the command currently shows its active, red state.</summary>
    private bool Active => Enabled && (_armed || Hover || Focused && ShowFocusCues);

    /// <summary>Sizes the hit target to the widest word with open brackets, rounded to the DPI grid, and <paramref name="height"/> tall.</summary>
    public void FitTo(int height)
    {
        int cell = CharWidth();
        int text = TextRenderer.MeasureText(WidestText, Font, Size.Empty, TextFormatFlags.NoPadding).Width;
        int step = Math.Max(1, DarkUi.Scale(DarkUi.Grid, DeviceDpi));
        int width = (text + 6 * cell + step - 1) / step * step;
        if (Size != new Size(width, height)) Size = new Size(width, height);
    }

    /// <summary>Starts easing toward the current state; with Windows animation effects off it jumps straight there.</summary>
    private void Animate()
    {
        float target = Active ? 1 : 0;
        if (!SystemInformation.UIEffectsEnabled || !IsHandleCreated) { _progress = target; _frames.Stop(); Invalidate(); return; }
        if (_progress == target) { Invalidate(); return; }
        _from = _progress;
        _clock.Restart();
        _frames.Start();
        Step();
    }

    /// <summary>Advances one frame along a cubic ease-out, so the response is immediate and settles gently.</summary>
    private void Step()
    {
        float target = Active ? 1 : 0;
        float t = Math.Min(1, (float)_clock.Elapsed.TotalMilliseconds / TransitionMs);
        float eased = 1 - MathF.Pow(1 - t, 3);
        _progress = _from + (target - _from) * eased;
        if (t >= 1) { _progress = target; _frames.Stop(); }
        DarkUi.Repaint(this);
    }

    /// <summary>Focus changes animate like hover, so the keyboard sees the same state as the pointer.</summary>
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Animate(); }
    /// <inheritdoc cref="OnGotFocus"/>
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Animate(); }

    /// <summary>Draws the word, brackets opened by the eased progress, and corner marks; pressing fills the surface.</summary>
    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(Pressed && Hover ? DarkUi.Surface : BackColor);
        float p = _progress;
        Color color = Lerp(ForeColor, DarkUi.Danger, p);
        int cell = CharWidth();
        string word = Text.Replace("&", "");
        int wordWidth = TextRenderer.MeasureText(g, word, Font, Size.Empty, TextFormatFlags.NoPadding).Width;
        int open = (int)MathF.Round(cell * (1 + p));
        // The closing bracket is anchored to the right edge so the command lines up with the text column beside it.
        int close = Width - cell;
        int left = close - open - wordWidth;
        var line = new Rectangle(0, 0, Width, Height);
        DrawAt(g, word, left, line, color);
        DrawAt(g, "[", left - open - cell, line, color);
        DrawAt(g, "]", close, line, color);
        int mark = (int)MathF.Round(DarkUi.Scale(MarkLength, DeviceDpi) * p);
        if (mark <= 0) return;
        using var pen = new Pen(Color.FromArgb((int)(255 * p), DarkUi.Danger));
        int r = Width - 1, b = Height - 1;
        g.DrawLines(pen, [new Point(0, mark), Point.Empty, new Point(mark, 0)]);
        g.DrawLines(pen, [new Point(r - mark, 0), new Point(r, 0), new Point(r, mark)]);
        g.DrawLines(pen, [new Point(0, b - mark), new Point(0, b), new Point(mark, b)]);
        g.DrawLines(pen, [new Point(r - mark, b), new Point(r, b), new Point(r, b - mark)]);
    }

    /// <summary>Draws one run of text from <paramref name="x"/>, vertically centered in <paramref name="line"/>.</summary>
    private void DrawAt(Graphics g, string text, int x, Rectangle line, Color color) =>
        DarkUi.Write(g, text, Font, new Rectangle(x, line.Top, Math.Max(0, line.Right - x), line.Height), color);

    /// <summary>One monospaced character cell, the unit the brackets open by.</summary>
    private int CharWidth() => TextRenderer.MeasureText("0", Font, Size.Empty, TextFormatFlags.NoPadding).Width;

    /// <summary>Linear blend from <paramref name="a"/> to <paramref name="b"/>.</summary>
    private static Color Lerp(Color a, Color b, float t) => Color.FromArgb(
        (int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));

    /// <summary>Stops the frame timer with the control.</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing) _frames.Dispose();
        base.Dispose(disposing);
    }
}
