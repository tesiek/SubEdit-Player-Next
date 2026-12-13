using SubEdit.Player.Core.Playback;

namespace SubEdit.Player.WinForms;

internal sealed class SeekBarHoverCard : Form
{
    private const int WsExTransparent = 0x00000020;
    private const int WsExNoActivate = 0x08000000;
    private const int WmNcHitTest = 0x0084;
    private const int HtTransparent = -1;
    private const TextFormatFlags DrawFlags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
        TextFormatFlags.HorizontalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;

    private string _caption = string.Empty;
    private Font? _captionFont;
    private Size _measured;
    private int _dpi;

    internal SeekBarHoverCard()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = SystemColors.Control;
        ForeColor = SystemColors.ControlText;
        // WinForms enables layering for a color key. Layered + transparent
        // passes mouse input through to the underlying video and controls.
        TransparencyKey = Color.Fuchsia;
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw, true);
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= WsExTransparent | WsExNoActivate;
            return parameters;
        }
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == WmNcHitTest)
        {
            message.Result = HtTransparent;
            return;
        }

        base.WndProc(ref message);
    }

    internal static string FormatCaption(long position, IReadOnlyList<PlaybackChapter> chapters)
    {
        PlaybackChapter? current = null;
        foreach (var chapter in chapters)
        {
            if (chapter.PositionMilliseconds <= position &&
                (current is null || chapter.PositionMilliseconds >= current.PositionMilliseconds))
            {
                current = chapter;
            }
        }

        var time = TimeSpan.FromMilliseconds(position);
        var caption = FormattableString.Invariant($"{(long)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}");
        return string.IsNullOrWhiteSpace(current?.Name) ? caption : $"{caption}  ·  {current.Name}";
    }

    internal static Rectangle Place(Size size, int x, int above, int below, Rectangle area, int gap)
    {
        var width = Math.Min(size.Width, area.Width);
        var height = Math.Min(size.Height, area.Height);
        var top = above - gap - height;
        if (top < area.Top) top = below + gap;

        return new Rectangle(
            Math.Clamp(x - width / 2, area.Left, area.Right - width),
            Math.Clamp(top, area.Top, area.Bottom - height),
            width, height);
    }

    internal void UpdatePreview(Form owner, string caption, int x, int above, int below, Rectangle area, int dpi)
    {
        if (area.Width <= 0 || area.Height <= 0)
        {
            Hide();
            return;
        }

        var changed = caption != _caption || _dpi != dpi;
        if (changed)
        {
            if (_dpi != dpi)
            {
                _captionFont?.Dispose();
                using var systemFont = SystemFonts.MessageBoxFont!;
                _captionFont = new Font(systemFont.FontFamily, systemFont.SizeInPoints * dpi / 72f,
                    GraphicsUnit.Pixel);
                _dpi = dpi;
            }

            _caption = caption;
            var textSize = TextRenderer.MeasureText(caption, _captionFont, new Size(int.MaxValue, int.MaxValue), DrawFlags);
            _measured = new Size(Math.Min(textSize.Width + 2 * Scale(8), Scale(360)), textSize.Height + 2 * Scale(4));
        }

        var bounds = Place(_measured, x, above, below, area, Scale(4));
        if (Bounds != bounds) Bounds = bounds;
        if (changed) Invalidate();
        if (!Visible)
        {
            Show(owner);
            // The first show can apply WinForms' DPI placement to the new HWND.
            // These bounds already use physical pixels at the seekbar's DPI.
            if (Bounds != bounds) Bounds = bounds;
        }
    }

    private int Scale(int pixels) => PlaybackSliderStyle.Scale(pixels, _dpi);

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var border = new Pen(SystemColors.ControlDark);
        e.Graphics.DrawRectangle(border, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
        var textBounds = Rectangle.Inflate(ClientRectangle, -Scale(8), 0);
        if (textBounds.Width > 0) TextRenderer.DrawText(e.Graphics, _caption, _captionFont, textBounds, ForeColor, DrawFlags);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _captionFont?.Dispose();
        base.Dispose(disposing);
    }
}
