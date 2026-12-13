using SubEdit.Player.Core.Configuration;
using SubEdit.Player.Core.Playback;
using SubEdit.Player.WinForms.Playback;

namespace SubEdit.Player.WinForms;

public partial class Form1
{
    private bool IsPlaybackStatisticsOverlayVisible =>
        (_playback as IPlaybackEngineCapabilities)?.IsStatisticsOverlayVisible == true;

    private void TogglePlaybackStatisticsOverlay()
    {
        if (_playback is not IPlaybackEngineCapabilities capabilities)
        {
            return;
        }

        capabilities.ToggleStatisticsOverlay();
        UpdateDebugOverlay(force: true);
    }

    private void HidePlaybackStatisticsOverlay()
    {
        if (_playback is not IPlaybackEngineCapabilities capabilities || !capabilities.IsStatisticsOverlayVisible)
        {
            return;
        }

        capabilities.HideStatisticsOverlay();
        _videoOverlay.DebugOverlayData = null;
        UpdateOverlayVisibility();
    }

    private void UpdateDebugOverlay(bool force = false)
    {
        if (_playback is not IPlaybackEngineCapabilities capabilities || !capabilities.IsStatisticsOverlayVisible)
        {
            if (_videoOverlay.DebugOverlayData is not null)
            {
                _videoOverlay.DebugOverlayData = null;
                UpdateOverlayVisibility();
            }

            return;
        }

        var now = DateTime.UtcNow;
        if (!force && now - _lastDebugOverlayUpdateAt < TimeSpan.FromMilliseconds(250))
        {
            return;
        }

        _lastDebugOverlayUpdateAt = now;
        _videoOverlay.DebugOverlayData = capabilities.GetDebugOverlayData(_isFullScreen);
        UpdateOverlayVisibility();
    }
    private void ShowVolumeOsd()
    {
        if (!CanShowInformationOsd())
        {
            ClearInformationOsd();
            return;
        }

        _playbackOsdExpiresAt = default;
        _videoOverlay.SetVolumeOsd($"Głośność: {_volumeSlider.Value}%");
        _volumeOsdExpiresAt = GetInformationOsdExpiration();
        UpdateOverlayVisibility();
    }

    private void ShowPlaybackOsd(string text)
    {
        if (!CanShowInformationOsd())
        {
            ClearInformationOsd();
            return;
        }

        _seekOsdVisible = false;
        _videoOverlay.VolumeText = string.Empty;
        _volumeOsdExpiresAt = default;
        _videoOverlay.PlaybackText = text;
        _playbackOsdExpiresAt = GetInformationOsdExpiration();
        UpdateOverlayVisibility();
    }

    private void ShowAccumulatedSeekOsd(long offset)
    {
        if (!CanShowInformationOsd())
        {
            ClearInformationOsd();
            return;
        }

        if (!_seekOsdVisible || DateTime.UtcNow >= _playbackOsdExpiresAt)
        {
            _seekOsdOffsetMilliseconds = 0;
        }

        _seekOsdOffsetMilliseconds += offset;
        _seekOsdVisible = true;
        _videoOverlay.VolumeText = string.Empty;
        _volumeOsdExpiresAt = default;
        _videoOverlay.PlaybackText = FormatSeekOsdText(_seekOsdOffsetMilliseconds);
        _playbackOsdExpiresAt = GetInformationOsdExpiration();
        UpdateOverlayVisibility();
    }

    private bool CanShowInformationOsd() =>
        _settings.InformationOsd.Position == InformationOsdPosition.TopRight &&
        (_isFullScreen || _settings.InformationOsd.ShowInWindowedMode);

    private DateTime GetInformationOsdExpiration() =>
        DateTime.UtcNow.AddSeconds(_settings.InformationOsd.DisplayDurationSeconds);

    private void ClearInformationOsd()
    {
        _seekOsdVisible = false;
        _seekOsdOffsetMilliseconds = 0;
        _videoOverlay.PlaybackText = string.Empty;
        _videoOverlay.VolumeText = string.Empty;
        _playbackOsdExpiresAt = default;
        _volumeOsdExpiresAt = default;
        UpdateOverlayVisibility();
    }

    private static string FormatSeekOsdText(long offsetMilliseconds)
    {
        if (offsetMilliseconds == 0)
        {
            return "Pozycja bez zmian";
        }

        var totalSeconds = Math.Abs(offsetMilliseconds) / 1000;
        var hours = totalSeconds / 3600;
        var minutes = totalSeconds % 3600 / 60;
        var seconds = totalSeconds % 60;
        var time = hours > 0
            ? $"{hours}h {minutes}m {seconds}s"
            : minutes > 0
                ? $"{minutes}m {seconds}s"
                : $"{seconds}s";
        return $"{(offsetMilliseconds > 0 ? "W przód" : "Wstecz")} o {time}";
    }

    private void ShowSubtitlePreviewOsd(string firstLine)
    {
        var preview = SubtitleMarkup.ParseCue(
            $"{firstLine}\nNastępna linia\n01234567890",
            default);
        _videoOverlay.SubtitlePreviewCue = new SubtitleCue(
            0,
            long.MaxValue,
            preview.Lines,
            preview.Position);
        _subtitleFontOsdExpiresAt = DateTime.UtcNow.AddMilliseconds(1500);
        UpdateOverlayVisibility();
    }

    private void ToggleTimeCounterVisibility()
    {
        _settings.TimeDisplayMode = GetNextTimeDisplayMode(_settings.TimeDisplayMode);
        UpdateTimeCounterMenuChecks();

        var duration = _playback.DurationMilliseconds;
        UpdateTimeCounterOsd(_playback.State == PlaybackState.Ended ? duration : _playback.PositionMilliseconds,
            duration, force: true);
        SaveSettingsOrShowWarning();
    }

    private void UpdateTimeCounterMenuChecks()
    {
        var visible = _settings.TimeDisplayMode != TimeDisplayMode.Hidden;
        _timeCounterMenuItem?.Checked = visible;
        _videoTimeCounterMenuItem?.Checked = visible;
    }

    internal static TimeDisplayMode GetNextTimeDisplayMode(TimeDisplayMode mode) => mode switch
    {
        TimeDisplayMode.Elapsed => TimeDisplayMode.Remaining,
        TimeDisplayMode.Remaining => TimeDisplayMode.Hidden,
        _ => TimeDisplayMode.Elapsed
    };

    internal static string FormatTimeCounterText(TimeDisplayMode mode, long position, long length) => mode switch
    {
        TimeDisplayMode.Hidden => string.Empty,
        TimeDisplayMode.Remaining => $"-{FormatTime(Math.Max(0, length - position))} / {FormatTime(length)}",
        _ => $"{FormatTime(position)} / {FormatTime(length)}"
    };

    private void UpdateTimeCounterOsd(long position, long length, bool force = false)
    {
        var now = DateTime.UtcNow;
        if (!force && now - _lastTimeCounterOsdUpdateAt < TimeSpan.FromMilliseconds(50))
        {
            return;
        }

        _lastTimeCounterOsdUpdateAt = now;
        _videoOverlay.OsdText = FormatTimeCounterText(_settings.TimeDisplayMode, position, length);
        UpdateOverlayVisibility();
    }
}
