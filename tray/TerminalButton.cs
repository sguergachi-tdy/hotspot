using System.ComponentModel;
using System.Diagnostics;

namespace Hotspot.Tray;

/// <summary>
/// A shell-style command, drawn as <c>[ word ]</c> with no box: muted at rest and red when armed.
/// The command is right-aligned on the character grid and never moves. On hover it eases toward its highlight colour
/// and draws registration marks. The word decodes left to right; pressing clamps the marks in without a fill.
/// The control's width is reserved for its widest word, so nothing beside it ever moves.
/// </summary>
internal sealed class TerminalButton : Button, DarkUi.IPointerState
{
    /// <summary>Ease-in length; short enough that a quick pass of the pointer still reads as a response, not a show.</summary>
    private const int TransitionMs = 140;
    private const int FrameMs = 15;
    /// <summary>Logical length of each corner registration mark when fully drawn.</summary>
    private const int MarkLength = 4;
    /// <summary>Logical distance the marks clamp inward while pressed.</summary>
    private const int PressInset = 2;
    /// <summary>Time before the first cell locks, and between each later cell locking.</summary>
    private const int DecodeLeadMs = 40, DecodeCellMs = 35;
    /// <summary>How long each scrambled glyph shows before the next.</summary>
    private const int GlyphMs = 30;
    /// <summary>Same-width glyphs a cell cycles through while decoding.</summary>
    private const string Glyphs = "#%&$@/\\<>*=+";
    private readonly Stopwatch _decode = new();
    private readonly System.Windows.Forms.Timer _frames = new() { Interval = FrameMs };
    private readonly Stopwatch _clock = new();
    private float _progress;
    private float _from;
    private bool _armed;
    private bool _companionHovered;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] public bool Hover { get; set; }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] public bool Pressed { get; set; }

    /// <summary>The unarmed pointer highlight, red unless paired with an accent-coloured label.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Color HoverColor { get; set; } = DarkUi.Danger;

    /// <summary>Shares the pointer highlight with the adjacent label without making that label clickable.</summary>
    internal void SetCompanionHover(bool hovered)
    {
        if (_companionHovered == hovered) return;
        _companionHovered = hovered;
        Animate();
    }

    /// <summary>The word reserved by <see cref="FitTo"/>; the control never resizes when <see cref="Control.Text"/> changes to a shorter word.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] public string WidestText { get; set; } = "";

    /// <summary>Armed means the next activation acts: the command stays fully red and framed until it is disarmed.</summary>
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
        MouseEnter += (_, _) => { Decode(); Animate(); };
        MouseLeave += (_, _) => Animate();
        _frames.Tick += (_, _) => Step();
        EnabledChanged += (_, _) => Animate();
    }

    /// <summary>Whether the command currently shows its highlight.</summary>
    private bool Active => Enabled && (_armed || PointerActive || Focused && ShowFocusCues);
    private bool PointerActive => Hover || _companionHovered;

    /// <summary>Sizes the hit target to the widest bracketed word plus margin for the marks, rounded to the DPI grid, and <paramref name="height"/> tall.</summary>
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

    /// <summary>Starts the word decoding in, once per approach from rest; with Windows animation effects off the word simply shows.</summary>
    private void Decode()
    {
        if (!SystemInformation.UIEffectsEnabled || !IsHandleCreated || _progress > 0 || _armed) return;
        _decode.Restart();
        _frames.Start();
    }

    /// <summary>Whether some cell of <paramref name="word"/> is still scrambled.</summary>
    private bool Decoding(string word) => _decode.IsRunning && _decode.ElapsedMilliseconds < DecodeLeadMs + word.Length * DecodeCellMs;

    /// <summary>The word as currently shown: locked cells read normally, the rest show a cycling glyph; spaces stay spaces.</summary>
    private string Shown(string word)
    {
        if (!Decoding(word) || !Active) return word;
        long elapsed = _decode.ElapsedMilliseconds;
        char[] cells = word.ToCharArray();
        for (int i = 0; i < cells.Length; i++)
            if (cells[i] != ' ' && elapsed < DecodeLeadMs + (i + 1) * DecodeCellMs)
                cells[i] = Glyphs[(int)((elapsed / GlyphMs + i * 5) % Glyphs.Length)];
        return new string(cells);
    }

    /// <summary>Advances one frame along a cubic ease-out, so the response is immediate and settles gently; frames continue until the word has decoded.</summary>
    private void Step()
    {
        float target = Active ? 1 : 0;
        float t = Math.Min(1, (float)_clock.Elapsed.TotalMilliseconds / TransitionMs);
        float eased = 1 - MathF.Pow(1 - t, 3);
        _progress = _from + (target - _from) * eased;
        if (t >= 1) _progress = target;
        bool decoding = Active && Decoding(Text.Replace("&", ""));
        if (!decoding) _decode.Reset();
        if (t >= 1 && !decoding) _frames.Stop();
        DarkUi.Repaint(this);
    }

    /// <summary>Focus changes animate like hover, so the keyboard sees the same state as the pointer.</summary>
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); if (ShowFocusCues) Decode(); Animate(); }
    /// <inheritdoc cref="OnGotFocus"/>
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Animate(); }

    /// <summary>Draws the bracketed word flush right, colored, framed and decoded by the eased progress; pressing clamps the frame in.</summary>
    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(BackColor);
        float p = _progress;
        Color highlight = _armed || !PointerActive && Focused && ShowFocusCues ? DarkUi.Danger : HoverColor;
        Color color = DarkUi.Lerp(ForeColor, highlight, p);
        int cell = CharWidth();
        string word = Text.Replace("&", "");
        int wordWidth = TextRenderer.MeasureText(g, word, Font, Size.Empty, TextFormatFlags.NoPadding).Width;
        // The command is set on the character grid and right-aligned to the content edge, like every value column:
        // "] " never moves, and nothing inside the brackets moves either, so only color and the marks animate.
        int close = Width - cell;
        int left = close - cell - wordWidth;
        int bracket = left - 2 * cell;
        var line = new Rectangle(0, 0, Width, Height);
        DrawAt(g, "[", bracket, line, color);
        DrawAt(g, Shown(word), left, line, color);
        DrawAt(g, "]", close, line, color);
        int mark = (int)MathF.Round(DarkUi.Scale(MarkLength, DeviceDpi) * p);
        if (mark <= 0) return;
        // Registration marks frame the command's own cells, from "[" to "]", not the reserved width.
        using var pen = new Pen(Color.FromArgb((int)(255 * p), highlight));
        int inset = Pressed && Hover ? DarkUi.Scale(PressInset, DeviceDpi) : 0;
        int l = Math.Max(0, bracket - cell / 2) + inset, r = Width - 1 - inset, top = inset, b = Height - 1 - inset;
        g.DrawLines(pen, [new Point(l, top + mark), new Point(l, top), new Point(l + mark, top)]);
        g.DrawLines(pen, [new Point(r - mark, top), new Point(r, top), new Point(r, top + mark)]);
        g.DrawLines(pen, [new Point(l, b - mark), new Point(l, b), new Point(l + mark, b)]);
        g.DrawLines(pen, [new Point(r - mark, b), new Point(r, b), new Point(r, b - mark)]);
    }
    /// <summary>Draws one run of text from <paramref name="x"/>, vertically centered in <paramref name="line"/>.</summary>
    private void DrawAt(Graphics g, string text, int x, Rectangle line, Color color) =>
        DarkUi.Write(g, text, Font, new Rectangle(x, line.Top, Math.Max(0, line.Right - x), line.Height), color);

    /// <summary>One monospaced character cell, the unit the command is set on.</summary>
    private int CharWidth() => TextRenderer.MeasureText("0", Font, Size.Empty, TextFormatFlags.NoPadding).Width;

    /// <summary>Stops the frame timer with the control.</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing) _frames.Dispose();
        base.Dispose(disposing);
    }
}
