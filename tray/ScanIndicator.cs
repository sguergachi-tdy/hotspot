using System.Diagnostics;
using System.Globalization;

namespace Hotspot.Tray;

/// <summary>The stages of an investigation, as the progress line names them.</summary>
internal enum ScanPhase { Analyzing, Writing, Done, Stopped, Fault }

/// <summary>
/// One line of investigation progress in the style of an instrument panel: a fixed stage label, a short fixed row of meter cells
/// swept by an amber scanner head with a fading trail, and a fixed-width elapsed time and token count, centered as one group.
/// The count is an estimate, marked "~", from streamed characters until Copilot reports the real output tokens.
/// Every slot is reserved at its widest, so nothing on the line moves while it runs; it animates only while running.
/// </summary>
internal sealed class ScanIndicator : Control
{
    private const int FrameMs = 33;
    /// <summary>One full sweep there and back; slow enough to read as working, not alarm.</summary>
    private const int SweepMs = 1600;
    /// <summary>Logical size of one meter cell and the gap between cells.</summary>
    private const int CellWidth = 4, CellHeight = 10, CellGap = 2;
    /// <summary>Meter length; a compact gauge reads as an instrument, a full-width bar as a page loader.</summary>
    private const int MeterCells = 24;
    /// <summary>Cells behind the head that are still warm.</summary>
    private const float TrailCells = 5;
    /// <summary>How much a finished meter keeps of the head color: lit enough to read as complete, dim enough not to compete with the answer.</summary>
    private const float SettledGlow = 0.4f;
    private const int SecondsPerMinute = 60;
    private const double TokensPerK = 1000;
    /// <summary>Typical characters per token for English text; good enough for a live estimate that is replaced by the reported count.</summary>
    private const int CharsPerToken = 4;
    /// <summary>Character cells between the label, the meter and the readout.</summary>
    private const int SlotGapChars = 2;
    /// <summary>The widest readout the slot reserves; elapsed and tokens are padded to it.</summary>
    private const string WidestReadout = "00:00 ~000.0k tok";
    private readonly System.Windows.Forms.Timer _frames = new() { Interval = FrameMs };
    private readonly Stopwatch _clock = new();
    private long _tokens;
    /// <summary>Whether <see cref="_tokens"/> is Copilot's reported count rather than an estimate.</summary>
    private bool _exact;

    /// <summary>The current stage.</summary>
    public ScanPhase Phase { get; private set; } = ScanPhase.Done;

    /// <summary>Whether the investigation is still running.</summary>
    public bool Running => Phase is ScanPhase.Analyzing or ScanPhase.Writing;

    /// <summary>Paints off-screen and exposes itself as a progress bar.</summary>
    public ScanIndicator()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = DarkUi.Background;
        AccessibleRole = AccessibleRole.ProgressBar;
        AccessibleName = "Copilot progress";
        _frames.Tick += (_, _) => DarkUi.Repaint(this);
    }

    /// <summary>Starts a new run from zero.</summary>
    public void Start()
    {
        _tokens = 0;
        _exact = false;
        _clock.Restart();
        SetPhase(ScanPhase.Analyzing);
        // Without animation effects the meter rests and only the clock ticks.
        _frames.Interval = SystemInformation.UIEffectsEnabled ? FrameMs : (int)TimeSpan.FromSeconds(1).TotalMilliseconds;
        _frames.Start();
    }

    /// <summary>Records the tokens so far, reported or estimated; the first answer text moves the stage to writing.</summary>
    public void Report(InvestigationProgress progress)
    {
        if (!Running) return;
        _exact = progress.OutputTokens is not null;
        _tokens = progress.OutputTokens ?? progress.StreamedChars / CharsPerToken;
        if (progress.Answer.Length > 0 && Phase == ScanPhase.Analyzing) SetPhase(ScanPhase.Writing);
        Invalidate();
    }

    /// <summary>Stops the clock and the sweep and shows how the run ended.</summary>
    public void Finish(ScanPhase phase)
    {
        _clock.Stop();
        _frames.Stop();
        SetPhase(phase);
    }

    /// <summary>Changes the stage and its accessible description.</summary>
    private void SetPhase(ScanPhase phase)
    {
        Phase = phase;
        AccessibleDescription = Label(phase);
        Invalidate();
    }

    /// <summary>The stage as the instrument label prints it.</summary>
    private static string Label(ScanPhase phase) => phase.ToString().ToUpperInvariant();

    /// <summary>The elapsed time and tokens, "~" while estimated, always <see cref="WidestReadout"/> wide.</summary>
    private string Readout()
    {
        int seconds = (int)_clock.Elapsed.TotalSeconds;
        string tokens = (_exact ? "" : "~") + (_tokens / TokensPerK).ToString("0.0", CultureInfo.InvariantCulture) + "k";
        return string.Create(CultureInfo.InvariantCulture, $"{seconds / SecondsPerMinute:00}:{seconds % SecondsPerMinute:00} {tokens,7} tok");
    }

    /// <summary>Draws the label slot, the meter cells, and the readout slot on one line.</summary>
    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(BackColor);
        int gap = SlotGapChars * Measure(g, "0");
        int labelWidth = Measure(g, Label(ScanPhase.Analyzing));
        int readoutWidth = Measure(g, WidestReadout);
        int meterWidth = MeterCells * (Px(CellWidth) + Px(CellGap)) - Px(CellGap);
        int left = Math.Max(0, (Width - (labelWidth + meterWidth + readoutWidth + 2 * gap)) / 2);
        // Bottom padding is space below the line, not part of it.
        var line = new Rectangle(0, 0, Width, Height - Padding.Bottom);
        DarkUi.Write(g, Label(Phase), Font, line with { X = left, Width = labelWidth }, Phase == ScanPhase.Fault ? DarkUi.Danger : DarkUi.Text);
        int meterLeft = left + labelWidth + gap;
        DrawMeter(g, new Rectangle(meterLeft, 0, meterWidth, line.Height));
        DarkUi.Write(g, Readout(), Font, line with { X = meterLeft + meterWidth + gap, Width = readoutWidth }, DarkUi.Muted, TextFormatFlags.Right);
    }

    /// <summary>Converts logical pixels at this control's DPI.</summary>
    private int Px(int logical) => DarkUi.Scale(logical, DeviceDpi);

    /// <summary>Fills <paramref name="area"/> with meter cells: a scanner head and trail while running, an even glow when done.</summary>
    private void DrawMeter(Graphics g, Rectangle area)
    {
        int width = Px(CellWidth), height = Px(CellHeight), gap = Px(CellGap);
        const int count = MeterCells;
        int top = area.Top + (area.Height - height) / 2;
        // Cosine-eased ping-pong: the head lingers at each end like a mechanical carriage reversing.
        double turn = 2 * Math.PI * (_clock.ElapsedMilliseconds % SweepMs) / SweepMs;
        float head = (float)((1 - Math.Cos(turn)) / 2 * (count - 1));
        int direction = Math.Sin(turn) >= 0 ? 1 : -1;
        bool sweeping = Running && SystemInformation.UIEffectsEnabled;
        using var brush = new SolidBrush(DarkUi.Border);
        for (int i = 0; i < count; i++)
        {
            brush.Color = Phase switch
            {
                ScanPhase.Done => DarkUi.Lerp(DarkUi.Border, DarkUi.Accent, SettledGlow),
                ScanPhase.Fault => DarkUi.Lerp(DarkUi.Border, DarkUi.Danger, SettledGlow),
                _ when sweeping => DarkUi.Lerp(DarkUi.Border, DarkUi.Accent, Glow((head - i) * direction)),
                _ => DarkUi.Border
            };
            g.FillRectangle(brush, area.Left + i * (width + gap), top, width, height);
        }
    }

    /// <summary>How lit a cell is at <paramref name="behind"/> cells behind the head: full at the head, fading over the trail, dark ahead of it.</summary>
    private static float Glow(float behind)
    {
        if (behind < -0.5f) return 0;
        float t = Math.Clamp(1 - Math.Max(0, behind) / TrailCells, 0, 1);
        return t * t;
    }

    /// <summary>The width of <paramref name="text"/> in this font, without padding.</summary>
    private int Measure(Graphics g, string text) => TextRenderer.MeasureText(g, text, Font, Size.Empty, TextFormatFlags.NoPadding).Width;

    /// <summary>Stops the frame timer with the control.</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing) _frames.Dispose();
        base.Dispose(disposing);
    }
}
