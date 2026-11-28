using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.Text;
using SubEdit.Player.Core.Configuration;

namespace SubEdit.Player.WinForms.Playback.MPV;

internal sealed partial class MpvPlaybackEngine
{
    private const float SubtitleFontReferenceHeight = 768f;
    private const int OsdOuterMargin = 10;
    private const int OsdItemSpacing = 4;

    private bool _hasLastOverlayState;
    private NativeVideoOverlayState? _lastOverlayState;
    private string _lastAppliedAssOverlay = string.Empty;
    private int _lastOverlayResX;
    private int _lastOverlayResY;
    private long _gpuOverlayUploadCount;

    /// <summary>
    /// Liczba faktycznych przesłań komendy <c>osd-overlay</c> do potoku GPU <c>libmpv</c> (do celów testowych i diagnostycznych).
    /// </summary>
    internal long GpuOverlayUploadCount => Volatile.Read(ref _gpuOverlayUploadCount);

    /// <summary>
    /// Aktualizuje natywną nakładkę OSD i napisów w przebiegu renderowania GPU Direct3D 11 (<c>osd-overlay</c>, <c>ass-events</c>).
    /// Deduplikuje wywołania na poziomie struktury stanu oraz wynikowego skryptu ASS.
    /// </summary>
    public void UpdateNativeOverlay(NativeVideoOverlayState state)
    {
        if (_disposed || !_mpvInitialized || _mpv == IntPtr.Zero)
        {
            return;
        }

        if (_hasLastOverlayState && _lastOverlayState is not null && _lastOverlayState.Equals(state))
        {
            return;
        }

        _hasLastOverlayState = true;
        _lastOverlayState = state;

        var resX = Math.Max(320, state.CanvasSize.Width);
        var resY = Math.Max(200, state.CanvasSize.Height);
        var ass = BuildAssOverlayPayload(state);

        if (resX == _lastOverlayResX &&
            resY == _lastOverlayResY &&
            string.Equals(ass, _lastAppliedAssOverlay, StringComparison.Ordinal))
        {
            return;
        }

        _lastOverlayResX = resX;
        _lastOverlayResY = resY;
        _lastAppliedAssOverlay = ass;
        Interlocked.Increment(ref _gpuOverlayUploadCount);
        MpvNative.ExecuteOsdOverlayAss(_mpv, id: 1, ass, resX, resY);
    }

    /// <summary>
    /// Czyści natywną nakładkę GPU <c>osd-overlay</c> (np. przy przełączeniu w locie z Trybu B na Tryb A).
    /// </summary>
    public void ClearNativeOverlay()
    {
        _hasLastOverlayState = false;
        if (_disposed || !_mpvInitialized || _mpv == IntPtr.Zero)
        {
            return;
        }

        if (string.IsNullOrEmpty(_lastAppliedAssOverlay))
        {
            return;
        }

        _lastAppliedAssOverlay = string.Empty;
        Interlocked.Increment(ref _gpuOverlayUploadCount);
        MpvNative.ExecuteOsdOverlayAss(_mpv, id: 1, string.Empty, 1280, 720);
    }

    /// <summary>
    /// Buduje kompletny zestaw zdarzeń <c>ass-events</c> odwzorowujący wygląd OSD i napisów
    /// zgodnie ze wszystkimi ustawieniami <c>SubEdit-Player Next</c>.
    /// </summary>
    internal static string BuildAssOverlayPayload(NativeVideoOverlayState state)
    {
        var cue = state.SubtitleCue;
        bool hasOsd = !string.IsNullOrEmpty(state.OsdText) ||
                      !string.IsNullOrEmpty(state.PlaybackText) ||
                      !string.IsNullOrEmpty(state.VolumeText);
        bool hasSubtitles = cue is not null && cue.Lines.Count > 0;

        if (!hasOsd && !hasSubtitles)
        {
            return string.Empty;
        }

        var canvasWidth = Math.Max(320, state.CanvasSize.Width);
        var canvasHeight = Math.Max(200, state.CanvasSize.Height);
        var dpi = state.DeviceDpi > 0 ? state.DeviceDpi : 96;

        var sb = new StringBuilder(1024);
        using var measureBmp = new Bitmap(1, 1);
        measureBmp.SetResolution(dpi, dpi);
        using var graphics = Graphics.FromImage(measureBmp);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        if (hasOsd)
        {
            AppendOsdAssEvents(sb, graphics, state, canvasWidth, canvasHeight, dpi);
        }

        if (hasSubtitles && cue is not null)
        {
            AppendSubtitleAssEvents(sb, graphics, state, cue, canvasWidth, canvasHeight, dpi);
        }

        return sb.ToString();
    }

    private static void AppendOsdAssEvents(
        StringBuilder sb,
        Graphics graphics,
        NativeVideoOverlayState state,
        int canvasWidth,
        int canvasHeight,
        int dpi)
    {
        var osdFontSizePt = Math.Clamp(state.OsdFontSize, 10, 30);
        using var osdFont = new Font("Segoe UI", osdFontSizePt * dpi / 72f, FontStyle.Regular, GraphicsUnit.Pixel);
        var osdFontAssSize = GetAssFontSize(osdFont).ToString("0.##", CultureInfo.InvariantCulture);
        using var textFormat = (StringFormat)StringFormat.GenericTypographic.Clone();
        textFormat.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap;

        var bgAlpha = OsdAppearanceRenderer.GetAlpha(state.OsdBackgroundTransparencyPercent);
        var bgAssAlpha = 255 - bgAlpha;
        var textColorAss = FormatAssBgr(state.OsdTextColor);
        var bgColorAss = FormatAssBgr(state.OsdBackgroundColor);
        var borderColorAss = FormatAssBgr(state.OsdBorderColor);
        var requestedBorder = Math.Clamp(state.OsdBorderThickness, 0, 100);

        // libass scales glyphs with the vertical resolution, while drawings use
        // separate X/Y scales. Compensate when clamping changes their ratio.
        var scaleX = Math.Max(1, state.CanvasSize.Width) / (float)canvasWidth;
        var scaleY = Math.Max(1, state.CanvasSize.Height) / (float)canvasHeight;
        var widthScale = scaleY / scaleX;
        var horizontalPadding = (int)Math.Round(OsdAppearanceRenderer.HorizontalPadding * widthScale);

        if (!string.IsNullOrEmpty(state.OsdText))
        {
            var layoutSize = TextRenderer.MeasureText(graphics, state.OsdText, osdFont);
            var textWidth = MeasureOverlayTextWidth(graphics, state.OsdText, osdFont, textFormat, widthScale);
            var timeBounds = new Rectangle(
                OsdOuterMargin,
                OsdOuterMargin,
                textWidth + (2 * horizontalPadding),
                layoutSize.Height + (2 * OsdAppearanceRenderer.VerticalPadding));

            AppendOsdBoxAndText(
                sb,
                timeBounds,
                state.OsdText,
                osdFontAssSize,
                textColorAss,
                bgColorAss,
                bgAssAlpha,
                borderColorAss,
                requestedBorder,
                horizontalPadding);
        }

        var rightTop = OsdOuterMargin;
        if (!string.IsNullOrEmpty(state.PlaybackText))
        {
            var playbackLayoutSize = TextRenderer.MeasureText(graphics, state.PlaybackText, osdFont);
            var playbackTextWidth = MeasureOverlayTextWidth(graphics, state.PlaybackText, osdFont, textFormat, widthScale);
            var playbackBounds = new Rectangle(
                canvasWidth - OsdOuterMargin - playbackTextWidth - (2 * horizontalPadding),
                rightTop,
                playbackTextWidth + (2 * horizontalPadding),
                playbackLayoutSize.Height + (2 * OsdAppearanceRenderer.VerticalPadding));

            AppendOsdBoxAndText(
                sb,
                playbackBounds,
                state.PlaybackText,
                osdFontAssSize,
                textColorAss,
                bgColorAss,
                bgAssAlpha,
                borderColorAss,
                requestedBorder,
                horizontalPadding);
            rightTop = playbackBounds.Bottom + OsdItemSpacing;
        }

        if (!string.IsNullOrEmpty(state.VolumeText))
        {
            var volumeLayoutSize = TextRenderer.MeasureText(graphics, state.VolumeText, osdFont);
            var volumeTextWidth = MeasureOverlayTextWidth(graphics, state.VolumeText, osdFont, textFormat, widthScale);
            var volumeBounds = new Rectangle(
                canvasWidth - OsdOuterMargin - volumeTextWidth - (2 * horizontalPadding),
                rightTop,
                volumeTextWidth + (2 * horizontalPadding),
                volumeLayoutSize.Height + (2 * OsdAppearanceRenderer.VerticalPadding));

            AppendOsdBoxAndText(
                sb,
                volumeBounds,
                state.VolumeText,
                osdFontAssSize,
                textColorAss,
                bgColorAss,
                bgAssAlpha,
                borderColorAss,
                requestedBorder,
                horizontalPadding);
        }
    }

    private static void AppendOsdBoxAndText(
        StringBuilder sb,
        Rectangle bounds,
        string text,
        string osdFontAssSize,
        string textColorAss,
        string bgColorAss,
        int bgAssAlpha,
        string borderColorAss,
        int requestedBorderThickness,
        int horizontalPadding)
    {
        var borderThickness = Math.Min(
            requestedBorderThickness,
            Math.Min(bounds.Width / 2, bounds.Height / 2));

        if (borderThickness > 0)
        {
            var x0 = bounds.X;
            var y0 = bounds.Y;
            var x1 = bounds.Right;
            var y1 = bounds.Bottom;
            var ix0 = x0 + borderThickness;
            var iy0 = y0 + borderThickness;
            var ix1 = x1 - borderThickness;
            var iy1 = y1 - borderThickness;

            // Ramka jako rozłączne 4 prostokąty (zgodnie z OsdAppearanceRenderer.DrawBackground),
            // aby półprzezroczyste tło nie mieszało się z kolorem ramki.
            sb.Append(@"{\an7\pos(0,0)\bord0\shad0\1c").Append(borderColorAss).Append(@"\1a&H00&\p1}")
              .AppendFormat(CultureInfo.InvariantCulture, "m {0} {1} l {2} {1} {2} {3} {0} {3} ", x0, y0, x1, iy0)
              .AppendFormat(CultureInfo.InvariantCulture, "m {0} {1} l {2} {1} {2} {3} {0} {3} ", x0, iy1, x1, y1)
              .AppendFormat(CultureInfo.InvariantCulture, "m {0} {1} l {2} {1} {2} {3} {0} {3} ", x0, iy0, ix0, iy1)
              .AppendFormat(CultureInfo.InvariantCulture, "m {0} {1} l {2} {1} {2} {3} {0} {3}", ix1, iy0, x1, iy1)
              .Append(@"{\p0}").Append('\n');

            if (bgAssAlpha < 255 && ix1 > ix0 && iy1 > iy0)
            {
                sb.Append(@"{\an7\pos(0,0)\bord0\shad0\1c").Append(bgColorAss)
                  .Append(@"\1a&H").Append(bgAssAlpha.ToString("X2", CultureInfo.InvariantCulture)).Append(@"&\p1}")
                  .AppendFormat(CultureInfo.InvariantCulture, "m {0} {1} l {2} {1} {2} {3} {0} {3}", ix0, iy0, ix1, iy1)
                  .Append(@"{\p0}").Append('\n');
            }
        }
        else if (bgAssAlpha < 255)
        {
            sb.Append(@"{\an7\pos(0,0)\bord0\shad0\1c").Append(bgColorAss)
              .Append(@"\1a&H").Append(bgAssAlpha.ToString("X2", CultureInfo.InvariantCulture)).Append(@"&\p1}")
              .AppendFormat(CultureInfo.InvariantCulture, "m {0} {1} l {2} {1} {2} {3} {0} {3}", bounds.X, bounds.Y, bounds.Right, bounds.Bottom)
              .Append(@"{\p0}").Append('\n');
        }

        var textX = bounds.X + horizontalPadding;
        var textY = bounds.Y + OsdAppearanceRenderer.VerticalPadding;
        sb.Append(@"{\an7\pos(").Append(textX.ToString(CultureInfo.InvariantCulture)).Append(',')
          .Append(textY.ToString(CultureInfo.InvariantCulture))
          .Append(@")\fnSegoe UI\fs").Append(osdFontAssSize)
          .Append(@"\b0\i0\u0\s0\bord0\shad0\1c").Append(textColorAss).Append(@"\1a&H00&}")
          .Append(EscapeAssText(text))
          .Append('\n');
    }

    private static void AppendSubtitleAssEvents(
        StringBuilder sb,
        Graphics graphics,
        NativeVideoOverlayState state,
        SubtitleCue cue,
        int canvasWidth,
        int canvasHeight,
        int dpi)
    {
        using var textFormat = new StringFormat(StringFormat.GenericTypographic)
        {
            FormatFlags = StringFormatFlags.MeasureTrailingSpaces
        };

        var baseFontName = string.IsNullOrWhiteSpace(state.SubtitleFontName) ? "Arial" : state.SubtitleFontName;
        var clampedFontSize = Math.Clamp(state.SubtitleFontSize, 8, 72);
        var clampedMinFontSize = Math.Clamp(state.MinimumSubtitleFontSize, 2, 50);

        var fontSizePoints = state.SubtitleFontSizeMode == SubtitleFontSizeMode.Constant
            ? clampedFontSize
            : Math.Max(
                clampedMinFontSize,
                (float)Math.Floor(canvasHeight * clampedFontSize / SubtitleFontReferenceHeight + 0.5f));
        var fontSizePx = fontSizePoints * dpi / 72f;
        var minimumLineHeight = fontSizePx * 1.1f;
        var lineSpacing = Math.Max(1f, fontSizePx * 0.03f);
        var outlineWidth = Math.Clamp(state.SubtitleOutlineThickness, 0, 100) * dpi / 96f;

        var positionedCue = cue.Position.HasValue;
        var placementBounds = positionedCue
            ? new RectangleF(12f, 0f, Math.Max(1f, canvasWidth - 24f), canvasHeight)
            : GetSubtitlePlacementBounds(state, canvasWidth, canvasHeight);

        var lines = state.AdjustLineWidthToScreen
            ? WrapSubtitleLines(cue.Lines, graphics, textFormat, baseFontName, state.SubtitleFontBold, fontSizePx, dpi, Math.Max(1f, placementBounds.Width))
            : cue.Lines;

        var lineWidths = new float[lines.Count];
        var lineHeights = new float[lines.Count];
        var totalHeight = 0f;
        for (var i = 0; i < lines.Count; i++)
        {
            foreach (var run in lines[i].Runs)
            {
                using var font = CreateSubtitleFont(run, baseFontName, state.SubtitleFontBold, fontSizePx, dpi);
                var size = graphics.MeasureString(run.Text, font, int.MaxValue, textFormat);
                lineWidths[i] += size.Width;
                lineHeights[i] = Math.Max(lineHeights[i], size.Height);
            }

            totalHeight += Math.Max(lineHeights[i], minimumLineHeight) + lineSpacing;
        }

        var contentHeight = Math.Max(0f, totalHeight - lineSpacing);
        var anchor = positionedCue
            ? ScaleSubtitlePosition(cue.Position.GetValueOrDefault(), state.VideoSourceSize, canvasWidth, canvasHeight)
            : PointF.Empty;
        var y = positionedCue
            ? anchor.Y
            : GetAlignedSubtitleY(state.SubtitleAlignment, placementBounds, contentHeight);
        if (!positionedCue && IsTopSubtitleAlignment(state.SubtitleAlignment))
        {
            y -= GetVisibleSubtitleTopOffset(
                lines[0],
                textFormat,
                baseFontName,
                state.SubtitleFontBold,
                fontSizePx,
                dpi,
                outlineWidth);
        }
        else if (!positionedCue && IsBottomSubtitleAlignment(state.SubtitleAlignment))
        {
            y += contentHeight - GetVisibleSubtitleBottomOffset(
                lines,
                lineHeights,
                textFormat,
                baseFontName,
                state.SubtitleFontBold,
                fontSizePx,
                dpi,
                minimumLineHeight,
                lineSpacing,
                outlineWidth);
        }

        var lineXs = new float[lines.Count];
        var lineYs = new float[lines.Count];
        var lineEffectiveHeights = new float[lines.Count];
        var currentY = y;
        for (var lineIndex = 0; lineIndex < lines.Count; lineIndex++)
        {
            lineXs[lineIndex] = positionedCue
                ? Math.Clamp(anchor.X, 12f, Math.Max(12f, canvasWidth - lineWidths[lineIndex] - 12f))
                : GetAlignedSubtitleX(state.SubtitleAlignment, placementBounds, lineWidths[lineIndex]);
            lineYs[lineIndex] = currentY;
            lineEffectiveHeights[lineIndex] = Math.Max(lineHeights[lineIndex], minimumLineHeight);
            currentY += lineEffectiveHeights[lineIndex] + lineSpacing;
        }

        var backgroundTransparencyPercent = state.TransparentSubtitles
            ? 100
            : Math.Clamp(state.SubtitleBackgroundTransparencyPercent, 0, 100);
        if (backgroundTransparencyPercent < 100)
        {
            var horizontalPadding = Math.Max(4f, fontSizePx * 0.14f);
            var verticalPadding = Math.Max(2f, fontSizePx * 0.07f);
            var alpha = OsdAppearanceRenderer.GetAlpha(backgroundTransparencyPercent);
            var bgAssAlpha = 255 - alpha;
            var bgColorAss = FormatAssBgr(state.SubtitleBackgroundColor);

            sb.Append(@"{\an7\pos(0,0)\bord0\shad0\1c").Append(bgColorAss)
              .Append(@"\1a&H").Append(bgAssAlpha.ToString("X2", CultureInfo.InvariantCulture)).Append(@"&\p1}");
            for (var lineIndex = 0; lineIndex < lines.Count; lineIndex++)
            {
                var bx0 = (int)Math.Round(lineXs[lineIndex] - horizontalPadding);
                var by0 = (int)Math.Round(lineYs[lineIndex] - verticalPadding);
                var bx1 = (int)Math.Round(lineXs[lineIndex] + lineWidths[lineIndex] + horizontalPadding);
                var by1 = (int)Math.Round(lineYs[lineIndex] + lineEffectiveHeights[lineIndex] + verticalPadding);
                if (lineIndex > 0) sb.Append(' ');
                sb.AppendFormat(CultureInfo.InvariantCulture, "m {0} {1} l {2} {1} {2} {3} {0} {3}", bx0, by0, bx1, by1);
            }
            sb.Append(@"{\p0}").Append('\n');
        }

        var baseTextColorAss = FormatAssBgr(state.SubtitleTextColor);
        var outlineColorAss = FormatAssBgr(state.SubtitleOutlineColor);
        var bordStr = (outlineWidth * 0.5f).ToString("0.##", CultureInfo.InvariantCulture);
        using var baseFont = CreateSubtitleFont(
            new SubtitleTextRun(string.Empty, SubtitleTextStyle.None, null),
            baseFontName,
            state.SubtitleFontBold,
            fontSizePx,
            dpi);
        var baseFontAssSize = GetAssFontSize(baseFont).ToString("0.##", CultureInfo.InvariantCulture);

        for (var lineIndex = 0; lineIndex < lines.Count; lineIndex++)
        {
            var line = lines[lineIndex];
            if (line.Runs.Count == 0)
            {
                continue;
            }

            var lineX = lineXs[lineIndex].ToString("0.##", CultureInfo.InvariantCulture);
            var lineY = lineYs[lineIndex].ToString("0.##", CultureInfo.InvariantCulture);

            sb.Append(@"{\an7\pos(").Append(lineX).Append(',')
              .Append(lineY)
              .Append(@")\fn").Append(EscapeAssTagValue(baseFontName))
              .Append(@"\fs").Append(baseFontAssSize)
              .Append(state.SubtitleFontBold ? @"\b1" : @"\b0")
              .Append(@"\i0\u0\s0\bord").Append(bordStr)
              .Append(@"\shad0\1c").Append(baseTextColorAss)
              .Append(@"\3c").Append(outlineColorAss)
              .Append(@"\1a&H00&\3a&H00&}");

            foreach (var run in line.Runs)
            {
                if (string.IsNullOrEmpty(run.Text))
                {
                    continue;
                }

                bool bold = state.SubtitleFontBold || run.Style.HasFlag(SubtitleTextStyle.Bold);
                bool italic = run.Style.HasFlag(SubtitleTextStyle.Italic);
                bool underline = run.Style.HasFlag(SubtitleTextStyle.Underline);
                bool strikeout = run.Style.HasFlag(SubtitleTextStyle.Strikeout);
                var runFontName = string.IsNullOrWhiteSpace(run.FontName) ? baseFontName : run.FontName;
                using var runFont = CreateSubtitleFont(run, baseFontName, state.SubtitleFontBold, fontSizePx, dpi);
                var runFontAssSize = GetAssFontSize(runFont).ToString("0.##", CultureInfo.InvariantCulture);
                var runColorAss = run.Color is { } c ? FormatAssBgr(c) : baseTextColorAss;

                sb.Append(@"{\fn").Append(EscapeAssTagValue(runFontName))
                  .Append(@"\fs").Append(runFontAssSize)
                  .Append(bold ? @"\b1" : @"\b0")
                  .Append(italic ? @"\i1" : @"\i0")
                  .Append(underline ? @"\u1" : @"\u0")
                  .Append(strikeout ? @"\s1" : @"\s0")
                  .Append(@"\1c").Append(runColorAss)
                  .Append('}');

                sb.Append(EscapeAssText(run.Text));
            }

            sb.Append('\n');
        }
    }

    /// <summary>
    /// Przelicza wysokość EM czcionki GDI+ (<see cref="GraphicsUnit.Pixel"/>) na wartość tagu <c>\fs</c> w specyfikacji ASS / <c>libass</c>.
    /// Zgodnie ze specyfikacją <c>libass</c> (<c>ass_font.c</c>), tag <c>\fs</c> określa wysokość komórki Windows
    /// (<c>usWinAscent + usWinDescent</c> z tabeli TrueType <c>OS/2</c>), a nie wysokość typograficzną EM (<c>unitsPerEm</c>).
    /// </summary>
    internal static float GetAssFontSize(Font font)
    {
        var family = font.FontFamily;
        var style = font.Style;
        var emHeight = family.GetEmHeight(style);
        if (emHeight <= 0)
        {
            return font.Size;
        }

        var cellHeight = family.GetCellAscent(style) + family.GetCellDescent(style);
        return font.Size * cellHeight / emHeight;
    }

    private static bool IsTopSubtitleAlignment(SubtitleAlignment alignment) => alignment is
        SubtitleAlignment.TopLeft or SubtitleAlignment.TopCenter or SubtitleAlignment.TopRight;

    private static bool IsBottomSubtitleAlignment(SubtitleAlignment alignment) => alignment is
        SubtitleAlignment.BottomLeft or SubtitleAlignment.BottomCenter or SubtitleAlignment.BottomRight;

    private static float GetVisibleSubtitleTopOffset(
        SubtitleLine line,
        StringFormat textFormat,
        string defaultFontName,
        bool defaultBold,
        float fontSizePx,
        int dpi,
        float outlineWidth)
    {
        float? visibleTop = null;
        foreach (var run in line.Runs)
        {
            if (string.IsNullOrEmpty(run.Text))
            {
                continue;
            }

            using var font = CreateSubtitleFont(run, defaultFontName, defaultBold, fontSizePx, dpi);
            using var glyphs = new GraphicsPath();
            glyphs.AddString(run.Text, font.FontFamily, (int)font.Style, font.Size, PointF.Empty, textFormat);
            if (glyphs.PointCount == 0)
            {
                continue;
            }

            var runVisibleTop = GetOutlinedGlyphBounds(glyphs, outlineWidth).Top;
            visibleTop = visibleTop.HasValue
                ? Math.Min(visibleTop.Value, runVisibleTop)
                : runVisibleTop;
        }

        return visibleTop ?? 0f;
    }

    private static float GetVisibleSubtitleBottomOffset(
        IReadOnlyList<SubtitleLine> lines,
        IReadOnlyList<float> lineHeights,
        StringFormat textFormat,
        string defaultFontName,
        bool defaultBold,
        float fontSizePx,
        int dpi,
        float minimumLineHeight,
        float lineSpacing,
        float outlineWidth)
    {
        float? visibleBottom = null;
        var lineY = 0f;
        for (var lineIndex = 0; lineIndex < lines.Count; lineIndex++)
        {
            foreach (var run in lines[lineIndex].Runs)
            {
                if (string.IsNullOrEmpty(run.Text))
                {
                    continue;
                }

                using var font = CreateSubtitleFont(run, defaultFontName, defaultBold, fontSizePx, dpi);
                using var glyphs = new GraphicsPath();
                glyphs.AddString(run.Text, font.FontFamily, (int)font.Style, font.Size, PointF.Empty, textFormat);
                if (glyphs.PointCount == 0)
                {
                    continue;
                }

                var runVisibleBottom = lineY + GetOutlinedGlyphBounds(glyphs, outlineWidth).Bottom;
                visibleBottom = visibleBottom.HasValue
                    ? Math.Max(visibleBottom.Value, runVisibleBottom)
                    : runVisibleBottom;
            }

            lineY += Math.Max(lineHeights[lineIndex], minimumLineHeight) + lineSpacing;
        }

        return visibleBottom ?? Math.Max(0f, lineY - lineSpacing);
    }

    private static RectangleF GetOutlinedGlyphBounds(GraphicsPath glyphs, float outlineWidth)
    {
        if (outlineWidth <= 0f)
        {
            return glyphs.GetBounds();
        }

        using var outline = new Pen(Color.Black, outlineWidth) { LineJoin = LineJoin.Round };
        return glyphs.GetBounds(matrix: null, pen: outline);
    }

    private static RectangleF GetSubtitlePlacementBounds(
        NativeVideoOverlayState state,
        int canvasWidth,
        int canvasHeight)
    {
        var target = new RectangleF(0f, 0f, canvasWidth, canvasHeight);
        if (state.PositionSubtitlesRelativeToVideoFrame &&
            state.VideoSourceSize.Width > 0 &&
            state.VideoSourceSize.Height > 0)
        {
            var scale = Math.Min(
                canvasWidth / (float)state.VideoSourceSize.Width,
                canvasHeight / (float)state.VideoSourceSize.Height);
            var width = state.VideoSourceSize.Width * scale;
            var height = state.VideoSourceSize.Height * scale;
            target = new RectangleF(
                (canvasWidth - width) / 2f,
                ((canvasHeight - height) / 2f) - state.VideoVerticalOffset,
                width,
                height);
        }

        var left = target.Left + Math.Clamp(state.SubtitleMarginLeft, -10000, 10000);
        var top = target.Top + Math.Clamp(state.SubtitleMarginTop, -10000, 10000);
        var right = target.Right - Math.Clamp(state.SubtitleMarginRight, -10000, 10000);
        var bottom = target.Bottom - Math.Clamp(state.SubtitleMarginBottom, -10000, 10000);
        if (right <= left) right = left + 1f;
        if (bottom <= top) bottom = top + 1f;

        return RectangleF.FromLTRB(left, top, right, bottom);
    }

    private static float GetAlignedSubtitleX(SubtitleAlignment alignment, RectangleF bounds, float lineWidth) => alignment switch
    {
        SubtitleAlignment.TopLeft or SubtitleAlignment.MiddleLeft or SubtitleAlignment.BottomLeft => bounds.Left,
        SubtitleAlignment.TopRight or SubtitleAlignment.MiddleRight or SubtitleAlignment.BottomRight => bounds.Right - lineWidth,
        _ => bounds.Left + ((bounds.Width - lineWidth) / 2f)
    };

    private static float GetAlignedSubtitleY(SubtitleAlignment alignment, RectangleF bounds, float contentHeight) => alignment switch
    {
        SubtitleAlignment.TopLeft or SubtitleAlignment.TopCenter or SubtitleAlignment.TopRight => bounds.Top,
        SubtitleAlignment.MiddleLeft or SubtitleAlignment.MiddleCenter or SubtitleAlignment.MiddleRight =>
            bounds.Top + ((bounds.Height - contentHeight) / 2f),
        _ => bounds.Bottom - contentHeight
    };

    private static PointF ScaleSubtitlePosition(Point position, Size videoSourceSize, int canvasWidth, int canvasHeight)
    {
        if (videoSourceSize.Width <= 0 || videoSourceSize.Height <= 0)
        {
            return position;
        }

        return new PointF(
            position.X * canvasWidth / (float)videoSourceSize.Width,
            position.Y * canvasHeight / (float)videoSourceSize.Height);
    }

    private static IReadOnlyList<SubtitleLine> WrapSubtitleLines(
        IReadOnlyList<SubtitleLine> sourceLines,
        Graphics graphics,
        StringFormat textFormat,
        string defaultFontName,
        bool defaultBold,
        float defaultFontSizePx,
        int dpi,
        float maximumWidth)
    {
        var wrapped = new List<SubtitleLine>();
        foreach (var sourceLine in sourceLines)
        {
            var wrappedLineCountBefore = wrapped.Count;
            var currentRuns = new List<SubtitleTextRun>();
            var currentWidth = 0f;

            void FinishLine()
            {
                if (currentRuns.Count > 0)
                {
                    wrapped.Add(new SubtitleLine(currentRuns.ToArray()));
                    currentRuns.Clear();
                    currentWidth = 0f;
                }
            }

            foreach (var run in sourceLine.Runs)
            {
                for (var index = 0; index < run.Text.Length;)
                {
                    var whitespace = char.IsWhiteSpace(run.Text[index]);
                    var segmentStart = index;
                    while (index < run.Text.Length && char.IsWhiteSpace(run.Text[index]) == whitespace)
                    {
                        index++;
                    }

                    var segment = run.Text[segmentStart..index];
                    using var font = CreateSubtitleFont(run, defaultFontName, defaultBold, defaultFontSizePx, dpi);
                    var segmentWidth = graphics.MeasureString(segment, font, int.MaxValue, textFormat).Width;
                    if (whitespace && currentRuns.Count == 0)
                    {
                        continue;
                    }

                    if (!whitespace && currentRuns.Count > 0 && currentWidth + segmentWidth > maximumWidth)
                    {
                        FinishLine();
                    }

                    if (whitespace && currentWidth + segmentWidth > maximumWidth)
                    {
                        FinishLine();
                        continue;
                    }

                    AppendRun(currentRuns, run with { Text = segment });
                    currentWidth += segmentWidth;
                }
            }

            FinishLine();
            if (wrapped.Count == wrappedLineCountBefore)
            {
                wrapped.Add(sourceLine);
            }
        }

        return wrapped;
    }

    private static void AppendRun(List<SubtitleTextRun> runs, SubtitleTextRun run)
    {
        if (runs.Count > 0)
        {
            var previous = runs[^1];
            if (previous.Style == run.Style &&
                previous.Color == run.Color &&
                previous.FontName == run.FontName &&
                previous.FontSize == run.FontSize)
            {
                runs[^1] = previous with { Text = previous.Text + run.Text };
                return;
            }
        }

        runs.Add(run);
    }

    private static Font CreateSubtitleFont(
        SubtitleTextRun run,
        string defaultFontName,
        bool defaultBold,
        float defaultSizePx,
        int dpi)
    {
        var fontStyle = defaultBold ? FontStyle.Bold : FontStyle.Regular;
        if (run.Style.HasFlag(SubtitleTextStyle.Bold)) fontStyle |= FontStyle.Bold;
        if (run.Style.HasFlag(SubtitleTextStyle.Italic)) fontStyle |= FontStyle.Italic;
        if (run.Style.HasFlag(SubtitleTextStyle.Underline)) fontStyle |= FontStyle.Underline;
        if (run.Style.HasFlag(SubtitleTextStyle.Strikeout)) fontStyle |= FontStyle.Strikeout;
        var size = run.FontSize is { } specifiedSize
            ? specifiedSize * dpi / 72f
            : defaultSizePx;
        try
        {
            return new Font(string.IsNullOrWhiteSpace(run.FontName) ? defaultFontName : run.FontName, size, fontStyle, GraphicsUnit.Pixel);
        }
        catch (ArgumentException)
        {
            return new Font("Arial", size, fontStyle, GraphicsUnit.Pixel);
        }
    }

    private static int MeasureOverlayTextWidth(Graphics graphics, string text, Font font, StringFormat format, float widthScale)
    {
        var measured = graphics.MeasureString(text, font, PointF.Empty, format);
        return Math.Max(1, (int)Math.Ceiling(measured.Width * widthScale));
    }

    private static string FormatAssBgr(Color c) =>
        $"&H{c.B:X2}{c.G:X2}{c.R:X2}&";

    private static string EscapeAssTagValue(string value) =>
        value.Replace(@"\", string.Empty, StringComparison.Ordinal)
             .Replace("{", string.Empty, StringComparison.Ordinal)
             .Replace("}", string.Empty, StringComparison.Ordinal);

    private static string EscapeAssText(string text) =>
        text.Replace(@"\", @"\\", StringComparison.Ordinal)
            .Replace("{", @"\{", StringComparison.Ordinal)
            .Replace("}", @"\}", StringComparison.Ordinal);
}
