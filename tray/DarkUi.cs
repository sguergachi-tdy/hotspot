using System.ComponentModel;

namespace Hotspot.Tray;

/// <summary>One restrained dark palette and mono type scale for every Hotspot surface.</summary>
internal static class DarkUi
{
    public const int Grid = 8;
    /// <summary>Space between related items inside one section.</summary>
    public const int ItemGap = Grid;
    /// <summary>Space between sections; always larger than any gap inside a section.</summary>
    public const int SectionGap = 2 * Grid;
    public const float TitlePt = 16;
    public const float BodyPt = 10;
    public const float MetaPt = 9;
    public const string CloseIcon = "\uE8BB";
    public const string SearchIcon = "\uE721";
    public const string PinIcon = "\uE718";
    /// <summary>Icon text is drawn as stacked layers: the pin's fill under its outline, so the needle stays visible.</summary>
    public const string PinnedIcon = "\uE842\uE718";
    public static readonly Color Background = Color.FromArgb(20, 22, 25);
    public static readonly Color Surface = Color.FromArgb(29, 32, 37);
    public static readonly Color Border = Color.FromArgb(48, 53, 61);
    public static readonly Color Text = Color.FromArgb(230, 233, 239);
    public static readonly Color Muted = Color.FromArgb(163, 172, 185);
    public static readonly Color Accent = Color.FromArgb(230, 181, 108);
    public static readonly Color HighUsage = Color.FromArgb(246, 214, 106);
    /// <summary>Destructive intent only: shown while a kill is hovered, focused, armed, or has failed, never at rest.</summary>
    public static readonly Color Danger = Color.FromArgb(240, 98, 88);
    private static readonly string FontName = FontFamily.Families.Any(f => f.Name == "Cascadia Mono") ? "Cascadia Mono" : "Consolas";

    /// <summary>Creates an owned font; callers dispose it with their window or control.</summary>
    public static Font Mono(float size = BodyPt, FontStyle style = FontStyle.Regular) => new(FontName, size, style);

    private const string FluentIcons = "Segoe Fluent Icons", Mdl2Icons = "Segoe MDL2 Assets";

    /// <summary>Uses the Windows icon font, with MDL2 compatibility on systems without Fluent Icons.</summary>
    public static Font IconFont() => new(FontFamily.Families.Any(f => f.Name == FluentIcons) ? FluentIcons : Mdl2Icons, MetaPt);

    /// <summary>Whether a font is the Windows icon font, whose text is glyph layers rather than words.</summary>
    public static bool IsIconFont(Font font) => font.Name is FluentIcons or Mdl2Icons;

    /// <summary>Creates an outlined action whose box, not its inset text, sits on the content grid.</summary>
    public static Button Action(string text, Action click)
    {
        var button = new DarkButton
        {
            Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, MinimumSize = new Size(0, 32),
            FlatStyle = FlatStyle.Flat, BackColor = Background, ForeColor = Text,
            Padding = new Padding(8, 0, 8, 0), Margin = new Padding(0, 0, 8, 0),
            UseVisualStyleBackColor = false, Cursor = Cursors.Hand
        };
        button.FlatAppearance.BorderSize = 1;
        button.FlatAppearance.BorderColor = Border;
        button.Click += (_, _) => click();
        return button;
    }

    /// <summary>Creates an underlined page selector with native mutually exclusive selection and keyboard navigation.
    /// Tabs touch: the button's own text padding, rounded to the grid, leaves a 16px gap between labels at 96 DPI that stays clickable.</summary>
    public static RadioButton Tab(string text)
    {
        var tab = new DarkTab
        {
            Text = text, Appearance = Appearance.Button, AutoSize = true, MinimumSize = new Size(0, 32),
            FlatStyle = FlatStyle.Flat, BackColor = Background, ForeColor = Muted,
            Padding = Padding.Empty, Margin = Padding.Empty,
            TextAlign = ContentAlignment.MiddleCenter, UseVisualStyleBackColor = false, Cursor = Cursors.Hand
        };
        tab.FlatAppearance.BorderSize = 0;
        tab.FlatAppearance.CheckedBackColor = Background;
        tab.CheckedChanged += (_, _) =>
        {
            tab.ForeColor = tab.Checked ? Text : Muted;
            tab.Invalidate();
        };
        return tab;
    }

    /// <summary>Scales a logical length to a control's monitor DPI.</summary>
    public static int Scale(int logical, int dpi) => (int)Math.Round(logical * dpi / 96.0);

    /// <summary>Measures a rendered line before grid spacing is added.</summary>
    public static int TextHeight(Font font) =>
        TextRenderer.MeasureText("Ag", font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Height;

    /// <summary>One text line's box: the font's measured rendered height plus half a grid step of leading, rounded up to the DPI-scaled grid,
    /// so no line is ever shorter than its glyphs whatever the font, fallback face, or monitor.</summary>
    public static int LineHeight(Font font, int dpi)
    {
        int step = Math.Max(1, Scale(Grid, dpi));
        return (TextHeight(font) + Scale(Grid / 2, dpi) + step - 1) / step * step;
    }

    /// <summary>Repaints synchronously so pointer feedback never waits for the next idle paint.</summary>
    internal static void Repaint(Control control)
    {
        control.Invalidate();
        control.Update();
    }

    /// <summary>Rounds measured hit targets to the same DPI-scaled grid without guessing glyph widths.</summary>
    private static Size GridSize(Size measured, int dpi)
    {
        int step = Math.Max(1, (int)Math.Round(Grid * dpi / 96.0));
        return new Size((measured.Width + step - 1) / step * step, Math.Max(measured.Height, 4 * step));
    }

    /// <summary>Tracks pointer state locally so every hover and press repaints in the same input message.</summary>
    internal interface IPointerState
    {
        bool Hover { get; set; }
        bool Pressed { get; set; }
    }

    /// <summary>Applies one shared enter, leave, press, and release state machine to custom-painted controls.</summary>
    internal static void TrackPointer<T>(T control) where T : Control, IPointerState
    {
        control.MouseEnter += (_, _) => { control.Hover = true; Repaint(control); };
        control.MouseLeave += (_, _) => { control.Hover = control.Pressed = false; Repaint(control); };
        control.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) { control.Pressed = true; Repaint(control); } };
        control.MouseUp += (_, _) => { control.Pressed = false; Repaint(control); };
        control.EnabledChanged += (_, _) =>
        {
            control.Pressed = false;
            control.Hover = control.Enabled && control.IsHandleCreated && control.ClientRectangle.Contains(control.PointToClient(Cursor.Position));
            control.Invalidate();
        };
    }

    /// <summary>Draws page selection as text and an underline, never as an action-button box.</summary>
    private sealed class DarkTab : RadioButton, IPointerState
    {
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] public bool Hover { get; set; }
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] public bool Pressed { get; set; }

        /// <summary>Starts pointer tracking for instant underline feedback, painted off-screen in one blit.</summary>
        public DarkTab()
        {
            DoubleBuffered = true;
            TrackPointer(this);
        }

        /// <summary>Uses the same measured grid as actions while retaining native radio-group behavior.</summary>
        public override Size GetPreferredSize(Size proposedSize) => GridSize(base.GetPreferredSize(proposedSize), DeviceDpi);

        /// <summary>Keeps text on the page's origin: selection is an accent rule, hover a quiet rule, focus an accent label.</summary>
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Background);
            string text = Text.Replace("&", "");
            bool focusCue = Focused && ShowFocusCues;
            Write(e.Graphics, text, Font, new Rectangle(0, 0, Width - Padding.Right, Height),
                focusCue ? Accent : Hover || Checked ? DarkUi.Text : Muted);
            Color? rule = Checked ? Accent : Pressed ? Muted : Hover ? Border : null;
            if (rule is null) return;
            int thickness = Math.Max(1, DarkUi.Scale(2, DeviceDpi));
            int textWidth = TextRenderer.MeasureText(e.Graphics, text, Font, Size.Empty, TextFormatFlags.NoPadding).Width;
            using var brush = new SolidBrush(rule.Value);
            e.Graphics.FillRectangle(brush, 0, Height - thickness, Math.Min(textWidth, Width), thickness);
        }
    }

    /// <summary>Paints every action state explicitly: rest, hover, pressed, keyboard focus, and disabled.</summary>
    private sealed class DarkButton : Button, IPointerState
    {
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] public bool Hover { get; set; }
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] public bool Pressed { get; set; }

        /// <summary>Starts pointer tracking for instant fill feedback, painted off-screen in one blit.</summary>
        public DarkButton()
        {
            DoubleBuffered = true;
            TrackPointer(this);
        }

        /// <summary>Measures real glyphs, then rounds the hit target to the monitor's spacing grid.</summary>
        public override Size GetPreferredSize(Size proposedSize) => GridSize(base.GetPreferredSize(proposedSize), DeviceDpi);

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(!Enabled ? BackColor : Pressed && Hover ? Border : Hover ? Surface : BackColor);
            Color outline = !Enabled ? Muted : Focused && ShowFocusCues ? DarkUi.Text
                : Hover && FlatAppearance.BorderColor == Border ? Muted : FlatAppearance.BorderColor;
            if (FlatAppearance.BorderSize > 0 || Focused && ShowFocusCues)
            {
                using var border = new Pen(outline, Math.Max(1, FlatAppearance.BorderSize));
                e.Graphics.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
            }
            Color foreground = Enabled ? ForeColor : Muted;
            if (IsIconFont(Font)) DrawIcon(e.Graphics, foreground);
            else Write(e.Graphics, Text.Replace("&", ""), Font, ClientRectangle, foreground, TextFormatFlags.HorizontalCenter);
        }

        /// <summary>Stacks each glyph in the same centered box with grayscale smoothing, so solid icon fills have no ClearType color fringes.</summary>
        private void DrawIcon(Graphics g, Color color)
        {
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using var brush = new SolidBrush(color);
            using var format = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center
            };
            foreach (char glyph in Text) g.DrawString(glyph.ToString(), Font, brush, ClientRectangle, format);
        }
    }
    /// <summary>Linear blend from <paramref name="a"/> to <paramref name="b"/>.</summary>
    public static Color Lerp(Color a, Color b, float t) => Color.FromArgb(
        (int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));

    /// <summary>Paints consistent single-line text with explicit ellipsis, never leaking outside its bounds.</summary>
    public static void Write(Graphics g, string text, Font font, Rectangle bounds, Color color,
        TextFormatFlags alignment = TextFormatFlags.Left) =>
        TextRenderer.DrawText(g, text, font, bounds, color,
            alignment | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter);

    /// <summary>Styles the tray menu and its dropdowns without white native chrome.</summary>
    public static void StyleMenu(ToolStrip menu, Font font)
    {
        menu.Font = font;
        menu.BackColor = Background;
        menu.ForeColor = Text;
        menu.Renderer = new ToolStripProfessionalRenderer(new MenuColors());
        foreach (ToolStripMenuItem item in menu.Items.OfType<ToolStripMenuItem>())
        {
            item.ForeColor = Text;
            if (item.HasDropDownItems) StyleMenu(item.DropDown, font);
        }
    }

    /// <summary>Overrides native menu gradients, selection, and separator colors.</summary>
    private sealed class MenuColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Background;
        public override Color ImageMarginGradientBegin => Background;
        public override Color ImageMarginGradientMiddle => Background;
        public override Color ImageMarginGradientEnd => Background;
        public override Color MenuItemSelected => Surface;
        public override Color MenuItemBorder => Border;
        public override Color MenuItemSelectedGradientBegin => Surface;
        public override Color MenuItemSelectedGradientEnd => Surface;
        public override Color MenuBorder => Border;
        public override Color SeparatorDark => Border;
        public override Color SeparatorLight => Background;
        public override Color CheckBackground => Surface;
        public override Color CheckSelectedBackground => Surface;
    }
}

/// <summary>Left-aligned text uses the same unpadded glyph origin as the custom graphs and incident rows.</summary>
internal sealed class DarkLabel : Label
{
    private readonly bool _compact;
    private int _suffixStart = -1;
    private Color _suffixColor;

    /// <summary>Paints background and text off-screen, so live text changes replace the old frame in one blit.</summary>
    public DarkLabel(bool compact = false)
    {
        _compact = compact;
        DoubleBuffered = true;
    }

    /// <summary>Colours a trailing part of the text while keeping the full label available to accessibility.</summary>
    internal void SetSuffixColor(int start, Color color)
    {
        if (_suffixStart == start && _suffixColor == color) return;
        _suffixStart = start;
        _suffixColor = color;
        Invalidate();
    }

    /// <summary>Never shorter than its padding plus one measured line, so a constant height can't clip text in another font, fallback face, or DPI.</summary>
    protected override void SetBoundsCore(int x, int y, int width, int height, BoundsSpecified specified) =>
        base.SetBoundsCore(x, y, width, Math.Max(height, Padding.Vertical +
            (_compact ? DarkUi.TextHeight(Font) : DarkUi.LineHeight(Font, DeviceDpi))), specified);

    /// <summary>Re-applies the measured minimum after padding, font, or DPI changes.</summary>
    protected override void OnPaddingChanged(EventArgs e) { base.OnPaddingChanged(e); FitLine(); }
    /// <inheritdoc cref="OnPaddingChanged"/>
    protected override void OnFontChanged(EventArgs e) { base.OnFontChanged(e); FitLine(); }
    /// <inheritdoc cref="OnPaddingChanged"/>
    protected override void OnDpiChangedAfterParent(EventArgs e) { base.OnDpiChangedAfterParent(e); FitLine(); }
    /// <summary>Routes the current bounds through the minimum; assigning an unchanged Height would skip it.</summary>
    private void FitLine() => SetBoundsCore(Left, Top, Width, Height, BoundsSpecified.Height);

    /// <summary>Avoids native font-dependent side bearings; one-line labels center like every painted row, so spacing is set by boxes, not hidden slack.</summary>
    protected override void OnPaint(PaintEventArgs e)
    {
        Rectangle bounds = new(Padding.Left, Padding.Top,
            Math.Max(0, Width - Padding.Horizontal), Math.Max(0, Height - Padding.Vertical));
        const TextFormatFlags common = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
        bool singleLine = bounds.Height < 2 * Font.Height;
        if (singleLine && _suffixStart > 0 && _suffixStart < Text.Length)
        {
            string prefix = Text[.._suffixStart];
            int width = TextRenderer.MeasureText(e.Graphics, prefix, Font, Size.Empty,
                TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine).Width;
            if (width < bounds.Width)
            {
                DarkUi.Write(e.Graphics, prefix, Font, bounds, ForeColor);
                bounds.X += width;
                bounds.Width -= width;
                DarkUi.Write(e.Graphics, Text[_suffixStart..], Font, bounds, _suffixColor);
                return;
            }
        }
        // TextBoxControl drops a partial last line, so wrapped text ends with an ellipsis instead of cut glyphs.
        TextRenderer.DrawText(e.Graphics, Text, Font, bounds, ForeColor,
            common | (singleLine ? TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter
                : TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl));
    }
}

/// <summary>Borderless, draggable dark window with a visible close action and native edge resizing.</summary>
internal class DarkWindow : Form
{
    private const int WmNcHitTest = 0x0084;
    private const int HtCaption = 2;
    private const int HtLeft = 10;
    private const int HtRight = 11;
    private const int HtTop = 12;
    private const int HtTopLeft = 13;
    private const int HtTopRight = 14;
    private const int HtBottom = 15;
    private const int HtBottomLeft = 16;
    private const int HtBottomRight = 17;
    private const int DwmwaTransitionsForceDisabled = 3;
    private const uint RdwInvalidate = 0x0001, RdwErase = 0x0004, RdwAllChildren = 0x0080, RdwUpdateNow = 0x0100;
    private const int DwmwaCloak = 13;
    private const int WmNcMouseMove = 0x00A0, WmNcMouseLeave = 0x02A2;
    private const uint TmeLeave = 0x00000002, TmeNonClient = 0x00000010;
    private const int TitleActionSize = 32;
    /// <summary>The installed release, without build metadata such as the commit hash.</summary>
    private static readonly string AppVersion = Application.ProductVersion.Split('+')[0];
    /// <summary>True while the pointer is over the title text, which then also shows the app version.</summary>
    private bool _titleHovered;
    /// <summary>Title-bar icon actions, right to left; Close is always first.</summary>
    private readonly List<Button> _titleActions = [];
    private readonly Font _mono;
    private readonly Font _meta = DarkUi.Mono(DarkUi.MetaPt);
    private readonly Font _iconFont = DarkUi.IconFont();

    /// <summary>Initializes a single visual system without an OS title bar or nested toolbars.</summary>
    protected DarkWindow(string title, Size size)
    {
        SuspendLayout();
        Text = title;
        FormBorderStyle = FormBorderStyle.None;
        BackColor = DarkUi.Background;
        ForeColor = DarkUi.Text;
        _mono = DarkUi.Mono();
        Font = _mono;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        Size = size;
        MinimumSize = new Size(384, 256);
        Padding = new Padding(24, 48, 24, 16);
        DoubleBuffered = true;
        // The perimeter is drawn at the edges, so any resize must repaint it; otherwise growing leaves the old bottom edge as a stray line.
        ResizeRedraw = true;
        AddTitleAction(DarkUi.CloseIcon, "Close", Close);
        // Derived windows resume only after their content exists, so DPI scaling happens once for the complete grid.
    }

    /// <summary>Adds a borderless icon action to the title bar, left of the existing ones, and last in tab order after content.</summary>
    protected Button AddTitleAction(string icon, string name, Action click)
    {
        Button action = DarkUi.Action(icon, click);
        action.Font = _iconFont;
        action.Padding = Padding.Empty;
        action.FlatAppearance.BorderSize = 0;
        action.AccessibleName = name;
        action.AutoSize = false;
        action.Size = new Size(TitleActionSize, TitleActionSize);
        action.TabStop = true;
        // Later actions sit further left, so they come earlier in tab order, matching reading order.
        action.TabIndex = int.MaxValue - _titleActions.Count;
        _titleActions.Add(action);
        Controls.Add(action);
        return action;
    }

    /// <summary>Right edge of the title-bar action at a position counted from the right.</summary>
    private int TitleActionRight(int index) => Width - Px(16) - index * Px(DarkUi.Grid + TitleActionSize);

    /// <summary>Left edge of the title-bar actions; the title and the drag area end here.</summary>
    private int TitleActionsLeft => TitleActionRight(_titleActions.Count - 1) - Px(TitleActionSize);

    /// <summary>Converts logical pixels consistently for custom layout.</summary>
    protected int Px(int value) => DarkUi.Scale(value, DeviceDpi);

    /// <summary>Keeps the window cloaked until it and every child have painted, so it never appears half-drawn.
    /// Each control double-buffers itself, so later hovers and live updates repaint only what changed, never the whole window.</summary>
    protected override void SetVisibleCore(bool value)
    {
        if (!value || Visible) { base.SetVisibleCore(value); return; }
        if (IsHandleCreated) Cloak(true);
        base.SetVisibleCore(true);
        OnBeforeReveal();
        RedrawWindow(Handle, IntPtr.Zero, IntPtr.Zero, RdwInvalidate | RdwErase | RdwAllChildren | RdwUpdateNow);
        Cloak(false);
    }

    /// <summary>Runs while shown but still cloaked, after any monitor DPI change, so final bounds never visibly jump.</summary>
    protected virtual void OnBeforeReveal() { }

    /// <summary>Paints every pending region of the window and its children immediately, so a resize and its new pixels reach the compositor together
    /// instead of each control repainting on its own later message.</summary>
    protected void PaintNow()
    {
        if (IsHandleCreated && Visible) RedrawWindow(Handle, IntPtr.Zero, IntPtr.Zero, RdwAllChildren | RdwUpdateNow);
    }

    /// <summary>Cloaks a new hidden window before its first show without forcing early handle creation, which would skip DPI scaling;
    /// DWM's show/hide animations are disabled so the window appears and disappears in one frame.</summary>
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int disabled = 1;
        _ = DwmSetWindowAttribute(Handle, DwmwaTransitionsForceDisabled, ref disabled, sizeof(int));
        if (!Visible) Cloak(true);
    }

    /// <summary>Hides or reveals the window in the compositor without changing its visible state or focus.</summary>
    private void Cloak(bool cloaked)
    {
        int value = cloaked ? 1 : 0;
        _ = DwmSetWindowAttribute(Handle, DwmwaCloak, ref value, sizeof(int));
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct TrackMouseEventInfo
    {
        public uint Size;
        public uint Flags;
        public IntPtr Window;
        public uint HoverTime;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool TrackMouseEvent(ref TrackMouseEventInfo track);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool RedrawWindow(IntPtr window, IntPtr update, IntPtr region, uint flags);

    /// <summary>Positions the title-bar actions right to left, one grid step apart, above the content.</summary>
    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        for (int i = 0; i < _titleActions.Count; i++)
        {
            _titleActions[i].Bounds = new Rectangle(TitleActionRight(i) - Px(TitleActionSize), Px(8), Px(TitleActionSize), Px(TitleActionSize));
            _titleActions[i].BringToFront();
        }
    }

    /// <summary>Paints a subtle perimeter and one compact draggable title.</summary>
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var border = new Pen(DarkUi.Border);
        e.Graphics.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
        DarkUi.Write(e.Graphics, TitleText, _meta, TitleArea, DarkUi.Muted);
    }

    /// <summary>The painted title: the window name, followed by the app version while the title is hovered.</summary>
    private string TitleText => _titleHovered ? $"{Text} / {AppVersion}" : Text;

    /// <summary>The title row left of the title-bar actions.</summary>
    private Rectangle TitleArea => new(Px(24), Px(8), Math.Max(0, TitleActionsLeft - Px(24 + DarkUi.Grid)), Px(32));

    /// <summary>True when a client point lies on the painted title text, not on the empty drag area beside it.</summary>
    private bool IsOverTitleText(Point point)
    {
        Rectangle area = TitleArea;
        int width = TextRenderer.MeasureText(TitleText, _meta, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width;
        return area.Contains(point) && point.X < area.Left + width;
    }

    /// <summary>Shows or hides the version beside the title, repainting only the title row.</summary>
    private void SetTitleHovered(bool hovered)
    {
        if (_titleHovered == hovered) return;
        _titleHovered = hovered;
        Invalidate(TitleArea);
    }

    /// <summary>Supports moving and resizing without adding the Windows nonclient frame.</summary>
    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        // The title is a drag area, so the pointer over it arrives as non-client messages rather than client mouse events.
        if (m.Msg == WmNcMouseMove)
        {
            long position = m.LParam.ToInt64();
            bool over = IsOverTitleText(PointToClient(new Point(unchecked((short)position), unchecked((short)(position >> 16)))));
            if (over && !_titleHovered)
            {
                var track = new TrackMouseEventInfo
                {
                    Size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<TrackMouseEventInfo>(),
                    Flags = TmeLeave | TmeNonClient, Window = Handle
                };
                _ = TrackMouseEvent(ref track);
            }
            SetTitleHovered(over);
            return;
        }
        if (m.Msg == WmNcMouseLeave) { SetTitleHovered(false); return; }
        if (m.Msg != WmNcHitTest || m.Result != (IntPtr)1) return;
        long packed = m.LParam.ToInt64();
        Point p = PointToClient(new Point(unchecked((short)packed), unchecked((short)(packed >> 16))));
        int grip = Px(8);
        bool left = p.X < grip, right = p.X >= Width - grip;
        bool top = p.Y < grip, bottom = p.Y >= Height - grip;
        int hit = top && left ? HtTopLeft : top && right ? HtTopRight
            : bottom && left ? HtBottomLeft : bottom && right ? HtBottomRight
            : left ? HtLeft : right ? HtRight : top ? HtTop : bottom ? HtBottom
            : p.Y < Padding.Top && p.X < TitleActionsLeft ? HtCaption : 1;
        m.Result = (IntPtr)hit;
    }

    /// <summary>Fits every window inside its monitor after DPI scaling.</summary>
    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Rectangle area = Screen.FromControl(this).WorkingArea;
        MinimumSize = new Size(Math.Min(MinimumSize.Width, area.Width), Math.Min(MinimumSize.Height, area.Height));
        Size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
        Location = new Point(Math.Clamp(Left, area.Left, area.Right - Width), Math.Clamp(Top, area.Top, area.Bottom - Height));
    }

    /// <summary>Escape closes a report or dismisses the reusable tray view.</summary>
    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (keyData == Keys.Escape) { Close(); return true; }
        return base.ProcessDialogKey(keyData);
    }

    /// <summary>Disposes the font owned by this window.</summary>
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) { _mono.Dispose(); _meta.Dispose(); _iconFont.Dispose(); }
    }
}

/// <summary>One painted row's four slots: identity and time on the first line, detail and age beneath, so times and ages share one right edge.</summary>
internal readonly record struct RowText(string Name, string Time, string Detail, string Age);

/// <summary>Small dark two-line index with no grid chrome or extra columns, shared by incidents and their ranked causes.</summary>
internal abstract class RowList<T> : ListBox where T : class
{
    private const int WsVScroll = 0x00200000;
    private const int RightSlot = 128;
    private const int RightSlotGap = 16;
    private readonly Font _meta = DarkUi.Mono(DarkUi.MetaPt);
    private readonly bool _showTime;
    private readonly bool _accentHighlight;
    private readonly Dictionary<int, string> _paintedAges = [];
    private int _nameLine;
    private int _metaLine;
    private int _hoverIndex = -1;
    private int _wheelDelta;

    /// <summary>Raised by clicking a row or pressing Enter.</summary>
    public event Action<T>? Activated;
    /// <summary>Number of rows currently visible to search.</summary>
    public int Count => Items.Count;
    /// <summary>Selected row, preserved across live updates.</summary>
    public T? Selected => SelectedItem as T;
    /// <summary>Height of one row's two measured text lines, without the gap that separates it from a following row.</summary>
    public int RowTextHeight => _nameLine + _metaLine;

    /// <summary>The four text slots painted for <paramref name="item"/>.</summary>
    protected abstract RowText Describe(T item);
    /// <summary>Whether two refreshed items denote the same row, so selection follows identity rather than position.</summary>
    protected abstract bool SameItem(T a, T b);
    /// <summary>The selected row read to assistive technology.</summary>
    protected abstract string Narrate(T item);

    /// <summary>Enables owner drawing, keyboard navigation, and screen-reader selection text.</summary>
    /// <param name="accessibleName">Name announced for this list.</param>
    /// <param name="showTime">Whether to paint each row's exact time in its right-hand slot.</param>
    /// <param name="accentHighlight">Whether to colour active row names instead of shading their backgrounds.</param>
    protected RowList(string accessibleName, bool showTime = true, bool accentHighlight = true)
    {
        _showTime = showTime;
        _accentHighlight = accentHighlight;
        TabStop = true;
        BackColor = DarkUi.Background;
        ForeColor = DarkUi.Text;
        BorderStyle = BorderStyle.None;
        DrawMode = DrawMode.OwnerDrawFixed;
        IntegralHeight = false;
        MeasureRows();
        FormattingEnabled = true;
        Format += (_, e) =>
        {
            if (e.ListItem is T item && Describe(item) is var row) e.Value = $"{row.Time}. {row.Name}. {row.Detail}";
        };
        Cursor = Cursors.Hand;
        AccessibleName = accessibleName;
        AccessibleRole = AccessibleRole.List;
        // Every visible row is composed off-screen and presented in one blit; the native control keeps items, scrolling, and accessibility.
        SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
    }

    /// <summary>Keeps native item accessibility and scrolling without the light nonclient scrollbar.</summary>
    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams parameters = base.CreateParams;
            parameters.Style &= ~WsVScroll;
            return parameters;
        }
    }

    /// <summary>Updates rows without losing the selected row's identity; unchanged rows only repaint ages that have ticked over.</summary>
    public void SetItems(IEnumerable<T> items)
    {
        T[] next = items.ToArray();
        if (Items.Cast<T>().SequenceEqual(next)) { RefreshAges(); return; }
        T? previous = Selected;
        _hoverIndex = -1;
        _paintedAges.Clear();
        int top = TopIndex;
        BeginUpdate();
        try
        {
            Items.Clear();
            Items.AddRange(next);
            SelectedIndex = next.Length == 0 ? -1 : previous is null ? 0 : Array.FindIndex(next, i => SameItem(i, previous));
            if (SelectedIndex < 0 && next.Length > 0) SelectedIndex = 0;
            if (Items.Count > 0) TopIndex = Math.Clamp(top, 0, Math.Max(0, Items.Count - Capacity));
        }
        finally { EndUpdate(); }
        Invalidate();
    }

    /// <summary>Visible row capacity at the current DPI.</summary>
    private int Capacity => Math.Max(1, Height / Math.Max(1, ItemHeight));

    /// <summary>Fits whole rows in the space available, adjusting the gap without changing the text height.</summary>
    public void FitRows(Rectangle available)
    {
        int preferred = RowTextHeight + Scale(DarkUi.SectionGap);
        int minimum = RowTextHeight + Scale(DarkUi.ItemGap);
        int capacity = Math.Clamp((available.Height + preferred / 2) / preferred, 1, Math.Max(1, available.Height / minimum));
        int rows = Math.Min(Count, capacity);
        int rowHeight = rows == capacity ? Math.Max(minimum, available.Height / capacity) : preferred;
        if (ItemHeight != rowHeight) ItemHeight = rowHeight;
        Bounds = available with { Height = Math.Min(available.Height, rows * rowHeight) };
    }

    /// <summary>Repaints only the visible rows whose relative age text changed since they were painted, so ages stay current without redrawing every refresh.</summary>
    public void RefreshAges()
    {
        for (int index = TopIndex; index < Math.Min(Items.Count, TopIndex + Capacity + 1); index++)
            if (_paintedAges.TryGetValue(index, out string? painted) && painted != Describe((T)Items[index]).Age)
                Invalidate(RowBounds(index));
    }

    /// <summary>Paints the visible rows and a narrow dark scroll-position marker into one back buffer.</summary>
    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(DarkUi.Background);
        bool scrollable = Items.Count > Capacity;
        int right = Width - (scrollable ? Scale(DarkUi.Grid) : 0);
        for (int index = TopIndex; index < Items.Count; index++)
        {
            Rectangle row = RowBounds(index);
            if (row.Top >= ClientSize.Height) break;
            // A partly visible row would be cut through its text; the next scroll step reveals it whole.
            if (scrollable && row.Bottom > ClientSize.Height) break;
            if (row.IntersectsWith(e.ClipRectangle)) DrawRow(e.Graphics, index, row.Top, right);
        }
        if (!scrollable) return;
        int height = Math.Max(Scale(16), Height * Capacity / Items.Count);
        int top = (Height - height) * TopIndex / Math.Max(1, Items.Count - Capacity);
        using var brush = new SolidBrush(DarkUi.Border);
        e.Graphics.FillRectangle(brush, Width - Scale(2), top, Scale(1), height);
    }

    /// <summary>Draws one row as two measured lines at the top of the row: name and time, then detail and age right-aligned under the time,
    /// so a changing age grows leftward and never moves its unit. The remaining height is the gap to the next row.</summary>
    private void DrawRow(Graphics g, int index, int y, int right)
    {
        RowText row = Describe((T)Items[index]);
        _paintedAges[index] = row.Age;
        bool focused = index == SelectedIndex && Focused;
        bool highlighted = index == _hoverIndex || focused;
        if (highlighted && !_accentHighlight)
        {
            using var shade = new SolidBrush(focused ? DarkUi.Border : DarkUi.Surface);
            g.FillRectangle(shade, 0, y, right, RowTextHeight);
        }
        Color meta = highlighted ? DarkUi.Text : DarkUi.Muted;
        int textRight = right - Scale(RightSlot + RightSlotGap);
        var slot = new Rectangle(right - Scale(RightSlot), y, Scale(RightSlot), _nameLine);
        DarkUi.Write(g, row.Name, Font, new Rectangle(0, y, textRight, _nameLine),
            highlighted && _accentHighlight ? DarkUi.Accent : DarkUi.Text);
        if (_showTime) DarkUi.Write(g, row.Time, _meta, slot, meta, TextFormatFlags.Right);
        DarkUi.Write(g, row.Detail, _meta, new Rectangle(0, y + _nameLine, row.Age.Length > 0 ? textRight : right, _metaLine), meta);
        if (row.Age.Length > 0)
            DarkUi.Write(g, row.Age, _meta, slot with { Y = y + _nameLine, Height = _metaLine }, DarkUi.Muted, TextFormatFlags.Right);
    }

    /// <summary>Row bounds from the fixed row height, without a native round trip per row.</summary>
    private Rectangle RowBounds(int index) => new(0, (index - TopIndex) * ItemHeight, Width, ItemHeight);

    /// <summary>Native selection and focus drawing would bypass the back buffer; route it through one buffered repaint instead.</summary>
    protected override void OnDrawItem(DrawItemEventArgs e) => Invalidate();

    /// <summary>Repaints only the rows whose hover cue changed.</summary>
    private void SetHover(int index)
    {
        if (_hoverIndex == index) return;
        if (_hoverIndex >= 0) Invalidate(RowBounds(_hoverIndex));
        _hoverIndex = index;
        if (index >= 0) Invalidate(RowBounds(index));
        Update();
    }

    /// <summary>Shows the action target immediately without changing the keyboard selection or waiting for a tooltip.</summary>
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int next = IndexFromPoint(e.Location);
        Cursor = next == NoMatches ? Cursors.Default : Cursors.Hand;
        SetHover(next);
    }

    /// <summary>Removes the hover cue immediately when the pointer leaves.</summary>
    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        SetHover(-1);
    }

    /// <summary>Clicking a row opens it immediately; the row under the pointer is resolved at click time.</summary>
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        int index = IndexFromPoint(e.Location);
        if (index == NoMatches) return;
        Focus();
        SelectedIndex = index;
        Invalidate();
        Activated?.Invoke((T)Items[index]);
    }

    /// <summary>Scrolls without the hidden native scrollbar, honoring system line counts and partial wheel deltas.</summary>
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (e is HandledMouseEventArgs handled) handled.Handled = true;
        base.OnMouseWheel(e);
        _wheelDelta += e.Delta;
        int notches = Math.DivRem(_wheelDelta, SystemInformation.MouseWheelScrollDelta, out _wheelDelta);
        int lines = SystemInformation.MouseWheelScrollLines;
        if (notches == 0 || lines == 0 || Items.Count == 0) return;
        int next = Math.Clamp(TopIndex - notches * (lines < 0 ? Capacity : lines), 0, Math.Max(0, Items.Count - Capacity));
        if (next == TopIndex) return;
        // The native list would draw every row itself while scrolling; suppress that and repaint once from the back buffer.
        BeginUpdate();
        TopIndex = next;
        _hoverIndex = -1;
        EndUpdate();
    }

    /// <summary>Reserves list navigation keys while leaving Tab available to reach actions.</summary>
    protected override bool IsInputKey(Keys keyData) =>
        (keyData & Keys.KeyCode) is Keys.Up or Keys.Down or Keys.Home or Keys.End or Keys.PageUp or Keys.PageDown || base.IsInputKey(keyData);

    /// <summary>Arrows select; Enter opens. Page navigation keeps long-term history efficient.</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (Items.Count == 0) return;
        if (e.KeyCode == Keys.Enter) { if (Selected is { } item) Activated?.Invoke(item); e.SuppressKeyPress = true; return; }
        if (e.KeyCode is not (Keys.Up or Keys.Down or Keys.Home or Keys.End or Keys.PageUp or Keys.PageDown)) return;
        int next = e.KeyCode switch
        {
            Keys.Up => SelectedIndex - 1, Keys.Down => SelectedIndex + 1, Keys.Home => 0, Keys.End => Items.Count - 1,
            Keys.PageUp => SelectedIndex - Capacity, Keys.PageDown => SelectedIndex + Capacity, _ => -1
        };
        SelectedIndex = Math.Clamp(next, 0, Items.Count - 1);
        e.SuppressKeyPress = true;
        Invalidate();
    }

    /// <summary>Exposes the selected row to assistive technology without visual helper paragraphs.</summary>
    protected override void OnSelectedIndexChanged(EventArgs e)
    {
        base.OnSelectedIndexChanged(e);
        Invalidate();
        AccessibleDescription = Selected is { } item ? $"{Narrate(item)}. Enter to open." : $"No {AccessibleName?.ToLowerInvariant()}";
    }

    /// <summary>Refreshes the selected-row cue when keyboard focus changes.</summary>
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    /// <summary>Removes the selected-row cue when the list loses focus.</summary>
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
    /// <summary>Keeps the visible range full and valid when the history window changes size.</summary>
    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (Items.Count > 0) TopIndex = Math.Clamp(TopIndex, 0, Math.Max(0, Items.Count - Capacity));
        Invalidate();
    }

    /// <summary>Keeps row baselines on the same grid when moving history between monitors.</summary>
    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        MeasureRows();
    }

    /// <summary>Re-measures rows when the identity font changes.</summary>
    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        MeasureRows();
    }

    /// <summary>Sizes each row's two lines from their fonts' rendered heights, then adds the section gap that separates rows.</summary>
    private void MeasureRows()
    {
        _nameLine = Math.Max(DarkUi.LineHeight(Font, DeviceDpi), DarkUi.LineHeight(_meta, DeviceDpi));
        _metaLine = DarkUi.LineHeight(_meta, DeviceDpi);
        ItemHeight = RowTextHeight + Scale(DarkUi.SectionGap);
    }

    /// <summary>Releases the owned metadata font after native rows are disposed.</summary>
    protected override void Dispose(bool disposing) { base.Dispose(disposing); if (disposing) _meta.Dispose(); }
    /// <summary>Scales custom rows to the monitor DPI.</summary>
    private int Scale(int value) => DarkUi.Scale(value, DeviceDpi);
}

/// <summary>Incident rows: culprit and start time, then mechanism, duration and how long ago it started.</summary>
internal sealed class IncidentList : RowList<ServiceMessage>
{
    /// <summary>Names the list for assistive technology and optionally moves time display to its parent.</summary>
    /// <param name="showTime">Whether the row paints its exact start time.</param>
    /// <param name="showAge">Whether the row paints its relative start time.</param>
    public IncidentList(bool showTime = true, bool showAge = true) : base("Incidents", showTime) => _showAge = showAge;

    private readonly bool _showAge;

    /// <summary>Raised by clicking a row or pressing Enter.</summary>
    public event Action<ServiceMessage>? OpenIncident { add => Activated += value; remove => Activated -= value; }

    /// <inheritdoc/>
    protected override RowText Describe(ServiceMessage incident) => new(
        IncidentPresentation.Who(incident), IncidentPresentation.When(incident.Start),
        $"{IncidentPresentation.What(incident)} / {IncidentPresentation.Duration(incident)}{(incident.Marked ? " / capture" : "")}",
        _showAge ? IncidentPresentation.Age(incident.Start, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) : "");

    /// <inheritdoc/>
    protected override bool SameItem(ServiceMessage a, ServiceMessage b) => a.IncidentKey == b.IncidentKey;

    /// <inheritdoc/>
    protected override string Narrate(ServiceMessage incident) =>
        $"{IncidentPresentation.When(incident.Start)}. {IncidentPresentation.Who(incident)}. {IncidentPresentation.Evidence(incident)}";
}
