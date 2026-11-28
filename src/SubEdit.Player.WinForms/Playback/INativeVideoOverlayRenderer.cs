using SubEdit.Player.Core.Configuration;

namespace SubEdit.Player.WinForms.Playback;

/// <summary>
///Immutable snapshot of all OSD and subtitle visual state and user appearance preferences
/// passed from <see cref="Form1"/> to a backend implementing <see cref="INativeVideoOverlayRenderer"/>.
/// Keeping this contract engine-neutral ensures <see cref="Form1"/> never references backend-specific classes.
/// </summary>
internal sealed record NativeVideoOverlayState(
    Size CanvasSize,
    Size VideoSourceSize,
    int DeviceDpi,
    string OsdText,
    string PlaybackText,
    string VolumeText,
    int OsdFontSize,
    Color OsdTextColor,
    Color OsdBackgroundColor,
    int OsdBackgroundTransparencyPercent,
    Color OsdBorderColor,
    int OsdBorderThickness,
    SubtitleCue? SubtitleCue,
    bool TransparentSubtitles,
    string SubtitleFontName,
    int SubtitleFontSize,
    bool SubtitleFontBold,
    SubtitleFontSizeMode SubtitleFontSizeMode,
    int MinimumSubtitleFontSize,
    Color SubtitleTextColor,
    Color SubtitleBackgroundColor,
    int SubtitleBackgroundTransparencyPercent,
    Color SubtitleOutlineColor,
    int SubtitleOutlineThickness,
    SubtitleAlignment SubtitleAlignment,
    int SubtitleMarginLeft,
    int SubtitleMarginRight,
    int SubtitleMarginTop,
    int SubtitleMarginBottom,
    bool PositionSubtitlesRelativeToVideoFrame,
    int VideoVerticalOffset,
    bool AdjustLineWidthToScreen);

/// <summary>
/// Optional capability interface for playback engines that can render OSD and subtitles
/// directly inside their native GPU video pipeline (Mode B), avoiding WinForms <see cref="VideoOverlayForm"/>
/// <c>UpdateLayeredWindow</c> bitmap allocations when enabled.
/// </summary>
internal interface INativeVideoOverlayRenderer
{
    /// <summary>
    /// Updates the native GPU overlay with the current OSD and subtitle state.
    /// Implementations should deduplicate unchanged payloads to avoid redundant GPU uploads.
    /// </summary>
    void UpdateNativeOverlay(NativeVideoOverlayState state);

    /// <summary>
    /// Clears any active native GPU overlay (e.g., when switching to WinForms Mode A or hiding overlays).
    /// </summary>
    void ClearNativeOverlay();
}
