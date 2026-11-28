namespace SubEdit.Player.WinForms.Playback;

/// <summary>
/// Represents a single key-value row in the playback debug/statistics overlay.
/// </summary>
internal readonly record struct PlaybackDebugOverlayRow(string Label, string Value);

/// <summary>
/// Represents a titled table section (such as Player, Audio, Video, Subtitles, Stats) in the playback debug overlay.
/// </summary>
internal sealed record PlaybackDebugOverlaySection(
    string Title,
    IReadOnlyList<PlaybackDebugOverlayRow> Rows);

/// <summary>
/// Immutable snapshot of the Flyleaf "Show Debug" overlay rendered by <see cref="VideoOverlayForm"/>.
/// </summary>
internal sealed record PlaybackDebugOverlayData(
    string? Url,
    PlaybackDebugOverlaySection PlayerSection,
    PlaybackDebugOverlaySection AudioSection,
    PlaybackDebugOverlaySection VideoSection,
    PlaybackDebugOverlaySection SubtitlesSection,
    PlaybackDebugOverlaySection StatsSection);

/// <summary>
/// Optional capability interface allowing a playback engine to declare its near-EOF manual seek behavior,
/// in-place hardware/software decoder switching capability, and playback statistics/debug overlay support
/// without exposing concrete backend types to <see cref="Form1"/>.
/// </summary>
internal interface IPlaybackEngineCapabilities
{
    /// <summary>
    /// Gets a value indicating whether manual seeks within the final 1000 ms of <c>.m2ts</c> streams
    /// must be blocked to prevent demuxer lockups.
    /// <c>true</c> for Flyleaf; <c>false</c> for backends such as libmpv that handle near-EOF seeks natively.
    /// </summary>
    bool RequiresM2tsNearEndSeekGuard { get; }

    /// <summary>
    /// Gets a value indicating whether the engine's playback statistics / debug overlay (toggled with <c>I</c>)
    /// is currently visible.
    /// </summary>
    bool IsStatisticsOverlayVisible { get; }

    /// <summary>
    /// Attempts to apply the current <see cref="SubEdit.Player.Core.Configuration.VideoDecodingMode"/>
    /// in-place without reopening the media file. Returns <c>true</c> if supported and applied in-flight.
    /// </summary>
    bool TryApplyVideoDecodingModeInPlace();

    /// <summary>
    /// Toggles the engine's playback statistics / debug overlay (native <c>stats</c> in libmpv, "Show Debug" in Flyleaf).
    /// </summary>
    void ToggleStatisticsOverlay();

    /// <summary>
    /// Hides the engine's playback statistics / debug overlay if currently visible.
    /// </summary>
    void HideStatisticsOverlay();

    /// <summary>
    /// Returns the structured debug overlay snapshot when the engine delegates rendering to <see cref="VideoOverlayForm"/>
    /// (Flyleaf "Show Debug"), or <c>null</c> when hidden or when rendered natively inside the video output (libmpv).
    /// </summary>
    PlaybackDebugOverlayData? GetDebugOverlayData(bool isFullScreen);
}
