using System.Runtime.InteropServices;
using FlyleafLib.MediaFramework.MediaFrame;
using FlyleafLib.MediaPlayer;
using SubEdit.Player.Core.Configuration;
using SubEdit.Player.Core.Playback;
using FlyleafPlayer = FlyleafLib.MediaPlayer.Player;
using FlyleafStatus = FlyleafLib.MediaPlayer.Status;

namespace SubEdit.Player.WinForms.Playback;

internal sealed partial class FlyleafPlaybackEngine : IPlaybackEngine, IEmbeddedTextSubtitleSource, IPlaybackEngineCapabilities
{
    public bool RequiresM2tsNearEndSeekGuard => true;

    public bool IsStatisticsOverlayVisible => _isStatisticsOverlayVisible;

    public bool TryApplyVideoDecodingModeInPlace() => false;

    public void ToggleStatisticsOverlay()
    {
        if (_disposed)
        {
            return;
        }

        _isStatisticsOverlayVisible = !_isStatisticsOverlayVisible;
        if (FlyleafLib.Engine.Config is not null)
        {
            FlyleafLib.Engine.Config.UIRefresh = _isStatisticsOverlayVisible;
        }
    }

    public void HideStatisticsOverlay()
    {
        if (_isStatisticsOverlayVisible)
        {
            ToggleStatisticsOverlay();
        }
    }

    public PlaybackDebugOverlayData? GetDebugOverlayData(bool isFullScreen)
    {
        if (_disposed || !_isStatisticsOverlayVisible)
        {
            return null;
        }

        uint framesDisplayed = _player.Video.FramesDisplayed;
        uint framesDropped = _player.Video.FramesDropped;
        if (_player.IsPlaying && _player.Renderer?.SwapChain is not null)
        {
            try
            {
                (framesDisplayed, framesDropped) = _player.FramesDisplayedDropped();
            }
            catch
            {
                // SwapChain frame statistics can be transiently unavailable during resize.
            }
        }

        var bufferedTicks = _player.MainDemuxer?.BufferedDuration ?? _player.BufferedDuration;
        var deinterlaceField = _player.Video.IsOpened && _player.Renderer is not null
            ? _player.Renderer.FieldType.ToString()
            : "Progressive";
        var subsText = (_player.Subtitles.SubsText ?? string.Empty)
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\n', ' ');

        return new PlaybackDebugOverlayData(
            Url: _mediaPath,
            PlayerSection: new PlaybackDebugOverlaySection(
                "Player",
                [
                    new("CurTime", FormatDebugTimeSpan(_player.CurTime)),
                    new("Duration", FormatDebugTimeSpan(_player.Duration)),
                    new("Buffer", FormatDebugTimeSpan(bufferedTicks)),
                    new("Status", _player.Status.ToString()),
                    new("Live", _player.IsLive.ToString()),
                    new("FullScreen", isFullScreen.ToString()),
                    new("Recording", _player.IsRecording.ToString()),
                    new("Reverse Playback", _player.ReversePlayback.ToString()),
                    new("Deinterlace", _player.Config.Video.DeInterlace.ToString()),
                    new("Speed", $"x{_player.Speed:0.##}"),
                    new("Pan Offsets", $"{_player.Config.Video.PanXOffset:0.##}|{_player.Config.Video.PanYOffset:0.##}"),
                    new("Rotation", _player.Config.Video.Rotation.ToString()),
                    new("Zoom", _player.Config.Video.Zoom.ToString())
                ]),
            AudioSection: new PlaybackDebugOverlaySection(
                "Audio",
                [
                    new("Enabled", _player.Config.Audio.Enabled.ToString()),
                    new("Opened", _player.Audio.IsOpened.ToString()),
                    new("Delay", $"{_player.Config.Audio.Delay / 10000} ms"),
                    new("Volume", $"{_player.Audio.Volume}%"),
                    new("Mute", _player.Audio.Mute.ToString()),
                    new("Device", _player.Audio.Device?.ToString() ?? string.Empty),
                    new("Codec", _player.Audio.Codec ?? string.Empty),
                    new("Channels", _player.Audio.Channels.ToString()),
                    new("Channel Layout", _player.Audio.ChannelLayout ?? string.Empty),
                    new("Sample Format", _player.Audio.SampleFormat ?? string.Empty),
                    new("Sample Rate", $"{_player.Audio.SampleRate:N0} Hz")
                ]),
            VideoSection: new PlaybackDebugOverlaySection(
                "Video",
                [
                    new("Enabled", _player.Config.Video.Enabled.ToString()),
                    new("Opened", _player.Video.IsOpened.ToString()),
                    new("Codec", _player.Video.Codec ?? string.Empty),
                    new("Size", $"{_player.Video.Width}x{_player.Video.Height}"),
                    new("Aspect Ratio", _player.Video.AspectRatio.ToString()),
                    new("Pixel Format", _player.Video.PixelFormat ?? string.Empty),
                    new("Color Format", _player.Video.ColorFormat ?? string.Empty),
                    new("Fps", $"{_player.Video.FPS:F2}"),
                    new("Total Frames", $"{_player.Video.FramesTotal:N0}"),
                    new("Deinterlace", deinterlaceField),
                    new("Super Resolution", (_player.Renderer?.SuperResolution ?? false).ToString()),
                    new("Acceleration", _player.Video.VideoAcceleration.ToString()),
                    new("Processor", _player.Renderer?.VideoProcessor.ToString() ?? string.Empty)
                ]),
            SubtitlesSection: new PlaybackDebugOverlaySection(
                "Subtitles",
                [
                    new("Enabled", _player.Config.Subtitles.Enabled.ToString()),
                    new("Opened", _player.Subtitles.IsOpened.ToString()),
                    new("Delay", $"{_player.Config.Subtitles.Delay / 10000} ms"),
                    new("Codec", _player.Subtitles.Codec ?? string.Empty),
                    new("Subs Text", subsText)
                ]),
            StatsSection: new PlaybackDebugOverlaySection(
                "Stats",
                [
                    new("Fps", $"{_player.Video.FPSCurrent:F2}"),
                    new("Frames Displayed", $"{framesDisplayed:N0}"),
                    new("Frames Dropped", $"{framesDropped:N0}"),
                    new("BitRate", $"{_player.BitRate:N0} Kbps"),
                    new("BitRate (Video)", $"{_player.Video.BitRate:N0} Kbps"),
                    new("BitRate (Audio)", $"{_player.Audio.BitRate:N0} Kbps")
                ]));
    }

    private static string FormatDebugTimeSpan(long ticks) =>
        TimeSpan.FromTicks(Math.Max(0, ticks)).ToString(@"hh\:mm\:ss\.fff");

    static FlyleafPlaybackEngine()
    {
        FixRendererSubtitleBlendState();
    }

    private readonly Control? _dispatcher;
    private readonly FlyleafPlayer _player;
    private string? _mediaPath;
    private IReadOnlyDictionary<int, BluRayClipStreamInfo>? _clipInfoStreams;
    private PlaybackState _state = PlaybackState.Stopped;
    private long _stoppedPosition;
    private bool _isStopped = true;
    private bool _isActionInProgress;
    private bool _playPendingAfterEndedReset;
    private volatile EndSeek? _endSeek;

    private sealed record EndSeek(int Position, PlaybackState State, bool NotifyEnd);
    private int _volumePercent = 100;
    private double _speed = 1.0;
    private readonly Func<VideoDecodingMode> _videoDecodingModeProvider;
    private bool _tracksReady;
    private bool _isStatisticsOverlayVisible;
    private bool _disposed;
    private long _nextSessionId;
    private long _currentSessionId;

    public FlyleafPlaybackEngine(
        Control? dispatcher = null,
        int initialVolume = 100,
        Func<VideoDecodingMode>? videoDecodingModeProvider = null)
    {
        FlyleafBootstrap.EnsureInitialized();
        _dispatcher = dispatcher;
        _videoDecodingModeProvider = videoDecodingModeProvider ?? (() => VideoDecodingMode.Automatic);
        _player = new FlyleafPlayer();
        _player.Config.Player.AutoPlay = false;
        _player.Config.Player.Stats = true;
        _player.Config.Subtitles.SearchLocal = false;
        _player.Config.Subtitles.SearchOnline = false;
        _player.Config.Subtitles.Parser = ParseEmbeddedSubtitle;
        _volumePercent = Math.Clamp(initialVolume, 0, 100);
        ApplyVolume();

        _player.PlaybackStopped += OnPlayerPlaybackStopped;
        _player.SeekCompleted += OnPlayerSeekCompleted;
        _player.Subtitles.PropertyChanged += OnSubtitlesPropertyChanged;
    }

    internal FlyleafPlayer Player => _player;

    private static void ParseEmbeddedSubtitle(SubtitlesFrame frame)
    {
        // FFmpeg delivers the ASS Text field after the eight packet fields.
        var fields = frame.text.Split(',', 9);
        if (fields.Length != 9)
        {
            ParseSubtitles.Parse(frame);
            return;
        }

        frame.text = EmbeddedSubtitleMarkup.FromAssEvents(fields[8].Trim());
    }

    public bool IsMediaOpen => _mediaPath is not null;

    public long SessionId => Volatile.Read(ref _currentSessionId);

    public PlaybackState State => _state;

    public long PositionMilliseconds
    {
        get
        {
            if (_mediaPath is null)
            {
                return 0;
            }

            if (_isStopped)
            {
                return _stoppedPosition;
            }

            return Math.Max(0, _player.CurTime / 10000);
        }
    }

    public long DurationMilliseconds
    {
        get
        {
            if (_mediaPath is null)
            {
                return 0;
            }

            return Math.Max(0, _player.Duration / 10000);
        }
    }

    public SeekAccurateMode CurrentSeekAccurateMode => _player.SeekAccurateMode;

    public double? MediaFramesPerSecond
    {
        get
        {
            if (_mediaPath is null || _player.Video.Streams.Count == 0)
            {
                return null;
            }

            var stream = _player.Video.Streams.FirstOrDefault(s => s.StreamIndex == _player.Video.StreamIndex)
                ?? _player.Video.Streams.FirstOrDefault();

            if (stream is null || stream.FPS <= 0)
            {
                return null;
            }

            return stream.FPS;
        }
    }

    public PlaybackMediaInfo? MediaInfo
    {
        get
        {
            if (_mediaPath is null)
            {
                return null;
            }

            if (_player.Video.Streams.Count == 0)
            {
                return new PlaybackMediaInfo(
                    HasVideo: false,
                    Width: 0,
                    Height: 0,
                    DisplayWidth: 0,
                    DisplayHeight: 0,
                    VideoCodecName: string.Empty,
                    VideoFourCc: string.Empty,
                    IsHardwareAccelerated: null);
            }

            var stream = _player.Video.Streams.FirstOrDefault(s => s.StreamIndex == _player.Video.StreamIndex)
                ?? _player.Video.Streams[0];

            var width = (int)stream.Width;
            var height = (int)stream.Height;
            var displayWidth = width;
            var displayHeight = height;

            if (stream.SAR.Num > 0 && stream.SAR.Den > 0 && stream.SAR.Num != stream.SAR.Den)
            {
                displayWidth = (int)Math.Round(width * (double)stream.SAR.Num / stream.SAR.Den);
            }

            var codecDescription = stream.Codec ?? string.Empty;
            var fourCc = ReadVideoFourCc(stream);
            var codecName = MediaCodecDisplay.VideoName(codecDescription, detailed: false) ?? string.Empty;

            return new PlaybackMediaInfo(
                HasVideo: true,
                Width: width,
                Height: height,
                DisplayWidth: displayWidth,
                DisplayHeight: displayHeight,
                VideoCodecName: codecName,
                VideoFourCc: fourCc,
                IsHardwareAccelerated: _player.Video.VideoAcceleration)
            {
                AviCodecId = GetAviCodecId(stream.Demuxer.Name, fourCc)
            };
        }
    }

    public IReadOnlyList<PlaybackAudioTrack> AudioTracks
    {
        get
        {
            if (_mediaPath is null || !_tracksReady || _player.Audio.Streams.Count == 0)
            {
                return [];
            }

            return _player.Audio.Streams.Select(stream =>
            {
                var lang = ResolveStreamLanguage(stream, _player.Audio.Streams, _clipInfoStreams);
                var title = !string.IsNullOrWhiteSpace(stream.Title) ? stream.Title : null;
                var name = title ?? lang ?? "Język nieznany";

                return new PlaybackAudioTrack(
                    Id: stream.StreamIndex,
                    Name: name,
                    HasDetails: true,
                    Description: title,
                    Language: lang,
                    CodecDescription: stream.Codec,
                    SampleRate: (uint)Math.Max(0, stream.SampleRate),
                    Channels: (uint)Math.Max(0, stream.Channels),
                    Bitrate: (uint)Math.Max(0, stream.BitRate),
                    CodecVariant: GetAudioCodecVariant(stream),
                    EffectiveChannelLayout: GetEffectiveAudioLayout(stream));
            }).ToArray();
        }
    }

    public int? ActiveAudioTrackId => _tracksReady && _player.Audio.StreamIndex >= 0
        ? _player.Audio.StreamIndex
        : null;

    public IReadOnlyList<PlaybackVideoTrack> VideoTracks
    {
        get
        {
            if (_mediaPath is null || !_tracksReady || _player.Video.Streams.Count == 0)
            {
                return [];
            }

            return _player.Video.Streams.Select(stream =>
            {
                var lang = ResolveStreamLanguage(stream, _player.Video.Streams, _clipInfoStreams);
                var title = !string.IsNullOrWhiteSpace(stream.Title) ? stream.Title : null;
                var name = title ?? lang ?? "Język nieznany";
                double? fps = stream.FPS > 0 ? stream.FPS : null;

                return new PlaybackVideoTrack(
                    Id: stream.StreamIndex,
                    Name: name,
                    HasDetails: true,
                    Description: title,
                    Language: lang,
                    CodecDescription: stream.Codec,
                    Width: stream.Width,
                    Height: stream.Height,
                    FramesPerSecond: fps,
                    Bitrate: (uint)Math.Max(0, stream.BitRate));
            }).ToArray();
        }
    }

    public int? ActiveVideoTrackId => _tracksReady && _player.Video.StreamIndex >= 0
        ? _player.Video.StreamIndex
        : null;

    public IReadOnlyList<PlaybackSubtitleTrack> EmbeddedSubtitleTracks
    {
        get
        {
            if (_mediaPath is null || !_tracksReady)
            {
                return [];
            }

            return _player.Subtitles.Streams.Select((stream, index) =>
            {
                var lang = ResolveStreamLanguage(stream, _player.Subtitles.Streams, _clipInfoStreams);
                var title = !string.IsNullOrWhiteSpace(stream.Title) ? stream.Title : null;
                var fallbackName = $"Język nieznany #{index + 1}";
                var name = title ?? lang ?? fallbackName;

                return new PlaybackSubtitleTrack(
                    Id: stream.StreamIndex,
                    Name: name,
                    HasDetails: true,
                    Description: title,
                    Language: lang);
            }).ToArray();
        }
    }

    public int? ActiveEmbeddedSubtitleTrackId => _tracksReady && _player.Config.Subtitles.Enabled && _player.Subtitles.StreamIndex >= 0
        ? _player.Subtitles.StreamIndex
        : null;

    public string? CurrentEmbeddedSubtitleText
    {
        get
        {
            if (_mediaPath is null || !_tracksReady || !_player.Config.Subtitles.Enabled || _player.Subtitles.StreamIndex < 0)
            {
                return null;
            }

            var activeStream = _player.Subtitles.Streams.FirstOrDefault(s => s.StreamIndex == _player.Subtitles.StreamIndex);
            if (activeStream != null && activeStream.IsBitmap)
            {
                return null;
            }

            var text = _player.Subtitles.SubsText;
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
    }

    public bool AreTracksReady => _tracksReady;

    public IReadOnlyList<PlaybackChapter> Chapters
    {
        get
        {
            if (_mediaPath is null || _player.Chapters is null || _player.Chapters.Count == 0)
            {
                return [];
            }

            var chapters = new PlaybackChapter[_player.Chapters.Count];
            for (var i = 0; i < _player.Chapters.Count; i++)
            {
                var ch = _player.Chapters[i];
                chapters[i] = new PlaybackChapter(
                    i,
                    ch.Title,
                    ch.StartTime / 10000);
            }

            return chapters;
        }
    }

    public int? ActiveChapterIndex
    {
        get
        {
            if (_mediaPath is null || _player.Chapters is null || _player.Chapters.Count == 0)
            {
                return null;
            }

            var curTimeTicks = _player.CurTime;
            var activeIndex = -1;
            for (var i = 0; i < _player.Chapters.Count; i++)
            {
                var ch = _player.Chapters[i];
                if (curTimeTicks >= ch.StartTime)
                {
                    if (ch.EndTime > ch.StartTime && curTimeTicks < ch.EndTime)
                    {
                        return i;
                    }

                    activeIndex = i;
                }
            }

            return activeIndex >= 0 ? activeIndex : 0;
        }
    }

    public int VolumePercent
    {
        get => _volumePercent;
        set
        {
            _volumePercent = Math.Clamp(value, 0, 100);
            ApplyVolume();
        }
    }

    public double Speed
    {
        get => _player.Speed;
        set
        {
            ThrowIfDisposed();
            _speed = value;
            _player.Speed = value;
        }
    }

    public event EventHandler? StateChanged;

    public event EventHandler<PlaybackEndedEventArgs>? PlaybackEnded;

    public event EventHandler? MediaInfoChanged;

    public event EventHandler? TracksReady;

    public event EventHandler? EmbeddedSubtitleTextChanged;

    public void Open(string mediaPath)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaPath);

        bool replacingMedia = IsMediaOpen;

        _isActionInProgress = true;
        try
        {
            Interlocked.Exchange(ref _currentSessionId, 0);
            // Preserve application state cleanup while Player.Open replaces the media.
            _tracksReady = false;
            if (replacingMedia) SetState(PlaybackState.Stopped);
            _endSeek = null;
            _playPendingAfterEndedReset = false;
            _mediaPath = mediaPath;
            _isStopped = true;
            _stoppedPosition = 0;

            var clpiPath = BluRayClipInfoReader.FindMatchingClpiPath(mediaPath);
            _clipInfoStreams = clpiPath != null ? BluRayClipInfoReader.ReadClipInfo(clpiPath) : null;

            _player.Config.Subtitles.Enabled = true;

            var decodingMode = _videoDecodingModeProvider();
            _player.Config.Video.VideoAcceleration = decodingMode != VideoDecodingMode.Software;

            ConfigureDemuxerProbing(mediaPath);

            var openResult = _player.Open(mediaPath);
            if (!openResult.Success)
            {
                _mediaPath = null;
                _tracksReady = false;
                SetState(PlaybackState.Stopped);
                throw new InvalidOperationException($"Failed to open media '{mediaPath}': {openResult.Error}");
            }

            var newSessionId = Interlocked.Increment(ref _nextSessionId);
            Interlocked.Exchange(ref _currentSessionId, newSessionId);

            var demuxerName = _player.VideoDemuxer?.Name ?? _player.AudioDemuxer?.Name;
            var policy = SeekAccuratePolicySelector.Select(demuxerName);
            _player.SeekAccurateMode = policy;
            System.Diagnostics.Debug.WriteLine($"[Playback] Demuxer: '{demuxerName}', SeekAccuratePolicy: {policy}");

            ApplyVolume();
            _player.Speed = _speed;
            _tracksReady = true;
            SetState(PlaybackState.Stopped);

            PostToDispatcher(() =>
            {
                if (_disposed || _mediaPath is null)
                {
                    return;
                }

                if (replacingMedia) EmbeddedSubtitleTextChanged?.Invoke(this, EventArgs.Empty);
                MediaInfoChanged?.Invoke(this, EventArgs.Empty);
                TracksReady?.Invoke(this, EventArgs.Empty);
            });
        }
        finally
        {
            _isActionInProgress = false;
        }
    }

    public void Close()
    {
        ThrowIfDisposed();
        if (_mediaPath is null && _player.Status == FlyleafStatus.Stopped)
        {
            return;
        }

        _isActionInProgress = true;
        try
        {
            Interlocked.Exchange(ref _currentSessionId, 0);
            _endSeek = null;
            _playPendingAfterEndedReset = false;
            _tracksReady = false;
            _mediaPath = null;
            _clipInfoStreams = null;
            _isStopped = true;
            _stoppedPosition = 0;
            _player.CloseMedia();
            SetState(PlaybackState.Stopped);
            PostToDispatcher(() => EmbeddedSubtitleTextChanged?.Invoke(this, EventArgs.Empty));
        }
        finally
        {
            _isActionInProgress = false;
        }
    }

    public void Play()
    {
        ThrowIfDisposed();
        if (_mediaPath is null)
        {
            return;
        }

        _isActionInProgress = true;
        try
        {
            var pendingSeek = _endSeek;
            _endSeek = null;
            if (_state == PlaybackState.Ended || _player.Status == FlyleafStatus.Ended ||
                pendingSeek is { State: PlaybackState.Ended })
            {
                _playPendingAfterEndedReset = true;
                if (pendingSeek is { State: PlaybackState.Paused } seek)
                {
                    _player.SeekAccurate(seek.Position);
                }
                else if (!_isStopped || _stoppedPosition != 0)
                {
                    _player.SeekAccurate(0);
                }
                _isStopped = false;
                return;
            }

            _playPendingAfterEndedReset = false;
            _isStopped = false;
            _player.Play();
            SetState(PlaybackState.Playing);
        }
        finally
        {
            _isActionInProgress = false;
        }
    }

    public void Pause()
    {
        ThrowIfDisposed();
        if (_mediaPath is null)
        {
            return;
        }

        _isActionInProgress = true;
        try
        {
            _playPendingAfterEndedReset = false;
            _isStopped = false;
            _player.Pause();
            if (_state != PlaybackState.Ended)
            {
                SetState(PlaybackState.Paused);
            }
        }
        finally
        {
            _isActionInProgress = false;
        }
    }

    public void Stop()
    {
        ThrowIfDisposed();
        if (_mediaPath is null)
        {
            return;
        }

        _isActionInProgress = true;
        try
        {
            _endSeek = null;
            _playPendingAfterEndedReset = false;

            if (_player.Status != FlyleafStatus.Ended)
            {
                _player.Pause();
            }

            _player.SeekAccurate(0);
            _isStopped = true;
            _stoppedPosition = 0;
            SetState(PlaybackState.Stopped);
            PostToDispatcher(() => EmbeddedSubtitleTextChanged?.Invoke(this, EventArgs.Empty));
        }
        finally
        {
            _isActionInProgress = false;
        }
    }

    public void Seek(long positionMilliseconds, bool forward = false) =>
        SeekCore(positionMilliseconds, forward, precise: false);

    public void SeekPrecise(long positionMilliseconds) =>
        SeekCore(positionMilliseconds, forward: false, precise: true);

    public void SeekToEnd(long safePositionMilliseconds)
    {
        if (_player.MainDemuxer?.VideoStream is { Duration: > 0 } stream)
        {
            // The container can outlast the video stream. A precise seek into the audio tail
            // cannot decode a frame in Flyleaf.
            var start = stream.StartTime - stream.Demuxer.StartTime;
            var margin = Math.Max(1_000_000L, stream.FrameDuration);
            var safeVideoPosition = Math.Max(0, Math.Max(start, start + stream.Duration - margin) / 10_000);
            safePositionMilliseconds = Math.Min(safePositionMilliseconds, safeVideoPosition);
        }

        SeekCore(safePositionMilliseconds, forward: true, precise: true, toEnd: true);
    }

    private void SeekCore(long positionMilliseconds, bool forward, bool precise, bool toEnd = false)
    {
        ThrowIfDisposed();
        if (_mediaPath is null)
        {
            return;
        }

        _playPendingAfterEndedReset = false;
        var target = (int)Math.Max(0, positionMilliseconds);
        var notifyEnd = toEnd && _state == PlaybackState.Playing;
        if (toEnd)
        {
            Pause();
        }

        _endSeek = toEnd ? new EndSeek(target, PlaybackState.Ended, notifyEnd)
            : _state == PlaybackState.Ended ? new EndSeek(target, PlaybackState.Paused, false)
            : null;
        if (_isStopped)
        {
            _stoppedPosition = target;
        }

        if (precise)
        {
            _player.SeekAccurate(target);
        }
        else
        {
            _player.Seek(target, forward);
        }
    }

    public void StepFrameForward()
    {
        ThrowIfDisposed();
        if (_mediaPath is null)
        {
            return;
        }

        _isActionInProgress = true;
        try
        {
            _endSeek = null;
            _playPendingAfterEndedReset = false;
            _isStopped = false;
            _player.ShowFrameNext();
            SetState(PlaybackState.Paused);
        }
        finally
        {
            _isActionInProgress = false;
        }
    }

    public void StepFrameBackward()
    {
        ThrowIfDisposed();
        if (_mediaPath is null)
        {
            return;
        }

        _isActionInProgress = true;
        try
        {
            _endSeek = null;
            _playPendingAfterEndedReset = false;
            _isStopped = false;
            _player.ShowFramePrev();
            SetState(PlaybackState.Paused);
        }
        finally
        {
            _isActionInProgress = false;
        }
    }

    public bool SelectAudioTrack(int trackId)
    {
        ThrowIfDisposed();
        if (_mediaPath is null || !_tracksReady)
        {
            return false;
        }

        if (_player.Audio.StreamIndex == trackId)
        {
            return true;
        }

        var stream = _player.Audio.Streams.FirstOrDefault(s => s.StreamIndex == trackId);
        if (stream is null)
        {
            return false;
        }

        _isActionInProgress = true;
        try
        {
            var openResult = _player.Open(stream);
            return openResult.Success;
        }
        finally
        {
            _isActionInProgress = false;
        }
    }

    public bool SelectVideoTrack(int trackId)
    {
        ThrowIfDisposed();
        if (_mediaPath is null || !_tracksReady)
        {
            return false;
        }

        if (_player.Video.StreamIndex == trackId)
        {
            return true;
        }

        var stream = _player.Video.Streams.FirstOrDefault(s => s.StreamIndex == trackId);
        if (stream is null)
        {
            return false;
        }

        _isActionInProgress = true;
        try
        {
            var openResult = _player.Open(stream);
            return openResult.Success;
        }
        finally
        {
            _isActionInProgress = false;
        }
    }

    public bool SelectEmbeddedSubtitleTrack(int? trackId)
    {
        ThrowIfDisposed();
        if (_mediaPath is null || !_tracksReady)
        {
            return false;
        }

        if (trackId is null)
        {
            if (!_player.Config.Subtitles.Enabled || _player.Subtitles.StreamIndex < 0)
            {
                return true;
            }

            _isActionInProgress = true;
            try
            {
                _player.Config.Subtitles.Enabled = false;
                PostToDispatcher(() => EmbeddedSubtitleTextChanged?.Invoke(this, EventArgs.Empty));
                return true;
            }
            finally
            {
                _isActionInProgress = false;
            }
        }

        if (_player.Config.Subtitles.Enabled && _player.Subtitles.StreamIndex == trackId.Value)
        {
            return true;
        }

        var stream = _player.Subtitles.Streams.FirstOrDefault(s => s.StreamIndex == trackId.Value);
        if (stream is null)
        {
            return false;
        }

        _isActionInProgress = true;
        try
        {
            _player.Config.Subtitles.Enabled = true;
            var openResult = _player.Open(stream);
            PostToDispatcher(() => EmbeddedSubtitleTextChanged?.Invoke(this, EventArgs.Empty));
            return openResult.Success;
        }
        finally
        {
            _isActionInProgress = false;
        }
    }

    public void SelectChapter(int chapterIndex)
    {
        ThrowIfDisposed();
        if (_mediaPath is null || _player.Chapters is null || chapterIndex < 0 || chapterIndex >= _player.Chapters.Count)
        {
            return;
        }

        var chapter = _player.Chapters[chapterIndex];
        var positionMs = (int)(chapter.StartTime / 10000);

        _isActionInProgress = true;
        try
        {
            SeekPrecise(positionMs);
        }
        finally
        {
            _isActionInProgress = false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        HideStatisticsOverlay();
        _disposed = true;
        Interlocked.Exchange(ref _currentSessionId, 0);
        _playPendingAfterEndedReset = false;
        _tracksReady = false;
        _mediaPath = null;
        _clipInfoStreams = null;
        _player.PlaybackStopped -= OnPlayerPlaybackStopped;
        _endSeek = null;
        _player.SeekCompleted -= OnPlayerSeekCompleted;
        _player.Subtitles.PropertyChanged -= OnSubtitlesPropertyChanged;
        _player.Dispose();

        StateChanged = null;
        PlaybackEnded = null;
        MediaInfoChanged = null;
        TracksReady = null;
        EmbeddedSubtitleTextChanged = null;
    }

    private void OnPlayerSeekCompleted(object? sender, int e)
    {
        if (_disposed || _mediaPath is null)
        {
            return;
        }

        var sessionId = SessionId;
        if (_endSeek is { } seek && (e == seek.Position || e < 0))
        {
            PostToDispatcher(() =>
            {
                if (_disposed || sessionId != SessionId || !ReferenceEquals(_endSeek, seek))
                {
                    return;
                }

                _endSeek = null;
                if (e >= 0)
                {
                    SetState(seek.State);
                    if (seek.NotifyEnd)
                    {
                        PlaybackEnded?.Invoke(this, new PlaybackEndedEventArgs(sessionId));
                    }
                }
            });
            return;
        }

        if (!_playPendingAfterEndedReset)
        {
            return;
        }

        PostToDispatcher(() =>
        {
            if (_disposed || sessionId != SessionId || _mediaPath is null ||
                _isStopped || !_playPendingAfterEndedReset)
            {
                return;
            }

            _playPendingAfterEndedReset = false;
            if (e < 0)
            {
                return;
            }

            _isActionInProgress = true;
            try
            {
                _isStopped = false;
                _player.Play();
                SetState(PlaybackState.Playing);
            }
            finally
            {
                _isActionInProgress = false;
            }
        });
    }

    private void OnSubtitlesPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Subtitles.SubsText))
        {
            PostToDispatcher(() => EmbeddedSubtitleTextChanged?.Invoke(this, EventArgs.Empty));
        }
    }

    private void ConfigureDemuxerProbing(string mediaPath)
    {
        if (IsMpegProgramStream(mediaPath))
        {
            // MPEG-PS / VOB wymaga głębszego probingu (10MB / 15s), aby wykryć późne pakiety DVD Subpicture (0x20, 0x21, 0x22)
            _player.Config.Demuxer.FormatOpt["probesize"] = "10000000";
            _player.Config.Demuxer.FormatOpt["analyzeduration"] = "15000000";
        }
        else
        {
            _player.Config.Demuxer.FormatOpt.Remove("probesize");
            _player.Config.Demuxer.FormatOpt.Remove("analyzeduration");
        }
    }

    internal static bool IsMpegProgramStream(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return false;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> header = stackalloc byte[4];
            int read = stream.Read(header);
            if (read == 4 && header[0] == 0x00 && header[1] == 0x00 && header[2] == 0x01 && header[3] == 0xBA)
            {
                return true;
            }

            var ext = Path.GetExtension(path);
            if (string.Equals(ext, ".vob", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(ext, ".mpg", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(ext, ".mpeg", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(ext, ".m2p", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        catch
        {
            // Fallback w razie wyjątku wejścia-wyjścia
        }

        return false;
    }

    private static string? ResolveStreamLanguage<TStream>(
        TStream targetStream,
        IReadOnlyList<TStream> allStreamsOfSameType,
        IReadOnlyDictionary<int, BluRayClipStreamInfo>? clipInfoStreams)
        where TStream : FlyleafLib.MediaFramework.MediaStream.StreamBase
    {
        var pid = GetStreamPid(targetStream);
        var clpiLanguage = clipInfoStreams != null && pid >= 0 && clipInfoStreams.TryGetValue(pid, out var clpiStream)
            ? clpiStream.LanguageCode
            : null;

        // 1. Bezpośredni język z CLPI lub metadanych Flyleaf danego streamu
        var directLang = FormatLanguage(targetStream.Language, targetStream.Metadata, clpiLanguage);
        if (!string.IsNullOrWhiteSpace(directLang))
        {
            return directLang;
        }

        // 2. Bezpośrednie natywne AVStream->metadata dla danego streamu
        var nativeLang = GetNativeStreamLanguage(targetStream);
        if (!string.IsNullOrWhiteSpace(nativeLang))
        {
            return nativeLang;
        }

        // 3. Sprawdź inne streamy tego samego typu o identycznym MPEG-TS PID (np. podstrumień AC3 Core dla TrueHD o PID 0x1100)
        if (pid >= 0 && allStreamsOfSameType != null && allStreamsOfSameType.Count > 1)
        {
            string? candidateLang = null;
            bool conflict = false;

            foreach (var other in allStreamsOfSameType)
            {
                if (ReferenceEquals(other, targetStream))
                {
                    continue;
                }

                if (GetStreamPid(other) != pid)
                {
                    continue;
                }

                var otherClpiLang = clipInfoStreams != null && clipInfoStreams.TryGetValue(pid, out var otherClpi)
                    ? otherClpi.LanguageCode
                    : null;

                var otherLang = FormatLanguage(other.Language, other.Metadata, otherClpiLang)
                    ?? GetNativeStreamLanguage(other);

                if (!string.IsNullOrWhiteSpace(otherLang))
                {
                    if (candidateLang == null)
                    {
                        candidateLang = otherLang;
                    }
                    else if (!string.Equals(candidateLang, otherLang, StringComparison.OrdinalIgnoreCase))
                    {
                        // Sprzeczność w danych językowych dla tego samego PID
                        conflict = true;
                        break;
                    }
                }
            }

            if (!conflict && !string.IsNullOrWhiteSpace(candidateLang))
            {
                return candidateLang;
            }
        }

        // 4. Brak wiarygodnego źródła -> null (co da etykietę "Język nieznany")
        return null;
    }

    private static string? GetNativeStreamLanguage(FlyleafLib.MediaFramework.MediaStream.StreamBase stream)
    {
        try
        {
            unsafe
            {
                var avStream = stream.AVStream;
                if (avStream != null && avStream->metadata != null)
                {
                    var entry = Flyleaf.FFmpeg.Raw.av_dict_get(avStream->metadata, "language", null, (Flyleaf.FFmpeg.DictReadFlags)0);
                    if (entry == null)
                    {
                        entry = Flyleaf.FFmpeg.Raw.av_dict_get(avStream->metadata, "lang", null, (Flyleaf.FFmpeg.DictReadFlags)0);
                    }

                    if (entry != null && entry->value != null)
                    {
                        var val = Marshal.PtrToStringAnsi((IntPtr)entry->value)?.Trim();
                        if (!string.IsNullOrWhiteSpace(val) && !string.Equals(val, "und", StringComparison.OrdinalIgnoreCase))
                        {
                            var parsed = FlyleafLib.Language.Get(val);
                            if (parsed is not null && !string.IsNullOrWhiteSpace(parsed.TopEnglishName) && !string.Equals(parsed.TopEnglishName, "Unknown", StringComparison.OrdinalIgnoreCase))
                            {
                                return parsed.TopEnglishName;
                            }
                            if (parsed is not null && !string.IsNullOrWhiteSpace(parsed.CultureName))
                            {
                                return parsed.CultureName;
                            }
                            return val;
                        }
                    }
                }
            }
        }
        catch
        {
        }

        return null;
    }

    internal static string? FormatLanguage(FlyleafLib.Language? language, Dictionary<string, string>? metadata, string? clpiLanguageCode = null)
    {
        // 1. Jeśli przekazano wiarygodny kod języka z pliku Blu-ray .clpi (np. "pol", "eng", "spa")
        if (!string.IsNullOrWhiteSpace(clpiLanguageCode) && !string.Equals(clpiLanguageCode, "und", StringComparison.OrdinalIgnoreCase))
        {
            var parsed = FlyleafLib.Language.Get(clpiLanguageCode.Trim());
            if (parsed is not null && !string.IsNullOrWhiteSpace(parsed.TopEnglishName) && !string.Equals(parsed.TopEnglishName, "Unknown", StringComparison.OrdinalIgnoreCase))
            {
                return parsed.TopEnglishName;
            }

            if (parsed is not null && !string.IsNullOrWhiteSpace(parsed.CultureName))
            {
                return parsed.CultureName;
            }

            return clpiLanguageCode.Trim();
        }

        // 2. Sprawdź bezpośredni tag języka w Metadata strumienia (np. MKV/MP4 "language" => "eng", "pol")
        if (metadata is not null)
        {
            foreach (var kvp in metadata)
            {
                if (string.Equals(kvp.Key, "language", StringComparison.OrdinalIgnoreCase))
                {
                    var rawTag = kvp.Value?.Trim();
                    if (!string.IsNullOrWhiteSpace(rawTag) && !string.Equals(rawTag, "und", StringComparison.OrdinalIgnoreCase))
                    {
                        var parsed = FlyleafLib.Language.Get(rawTag);
                        if (parsed is not null && !string.IsNullOrWhiteSpace(parsed.TopEnglishName) && !string.Equals(parsed.TopEnglishName, "Unknown", StringComparison.OrdinalIgnoreCase))
                        {
                            return parsed.TopEnglishName;
                        }
                        if (parsed is not null && !string.IsNullOrWhiteSpace(parsed.CultureName))
                        {
                            return parsed.CultureName;
                        }
                        return rawTag;
                    }
                }
            }
        }

        // 3. Sprawdź, czy Language posiada rzeczywisty OriginalInput
        if (language is not null && !string.IsNullOrWhiteSpace(language.OriginalInput) && !string.Equals(language.OriginalInput, "und", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(language.TopEnglishName) &&
                !string.Equals(language.TopEnglishName, "Unknown", StringComparison.OrdinalIgnoreCase))
            {
                return language.TopEnglishName;
            }

            if (!string.IsNullOrWhiteSpace(language.CultureName))
            {
                return language.CultureName;
            }

            return language.OriginalInput.Trim();
        }

        // 4. Brak wiarygodnego źródła języka -> null (nie zgadujemy domyślnego English)
        return null;
    }

    private static int GetStreamPid(FlyleafLib.MediaFramework.MediaStream.StreamBase stream)
    {
        try
        {
            unsafe
            {
                var avStream = stream.AVStream;
                if (avStream != null)
                {
                    return avStream->id;
                }
            }
        }
        catch
        {
        }

        return -1;
    }

    private void ApplyVolume()
    {
        if (_volumePercent <= 0)
        {
            _player.Audio.Mute = true;
            _player.Audio.Volume = 0;
            return;
        }

        _player.Audio.Mute = false;
        double normalized = _volumePercent / 100.0;
        // Cubic audio curve matching LibVLC perceptual loudness (aout_VolumeSoft / vlc_audio_volume)
        double gain = Math.Pow(normalized, 3.0);
        int flyleafVolume = Math.Clamp((int)Math.Round(100.0 * gain), 1, 100);
        _player.Audio.Volume = flyleafVolume;
    }

    private void OnPlayerPlaybackStopped(object? sender, PlaybackStoppedArgs e)
    {
        if (_disposed || _mediaPath is null)
        {
            return;
        }

        if (_isActionInProgress || _player.Status == FlyleafStatus.Paused || _state == PlaybackState.Paused)
        {
            return;
        }

        if (_state == PlaybackState.Playing)
        {
            var capturedSessionId = Volatile.Read(ref _currentSessionId);
            if (capturedSessionId == 0)
            {
                return;
            }

            _endSeek = null;
            var ended = _player.Status == FlyleafStatus.Ended;
            _isStopped = !ended;
            _stoppedPosition = Math.Max(0, _player.Duration / 10000);
            SetState(ended ? PlaybackState.Ended : PlaybackState.Stopped);
            PostToDispatcher(() =>
            {
                if (_disposed || Volatile.Read(ref _currentSessionId) != capturedSessionId)
                {
                    return;
                }

                PlaybackEnded?.Invoke(this, new PlaybackEndedEventArgs(capturedSessionId));
            });
        }
    }

    private void SetState(PlaybackState state)
    {
        if (_state == state)
        {
            return;
        }

        _state = state;
        PostToDispatcher(() => StateChanged?.Invoke(this, EventArgs.Empty));
    }

    private void PostToDispatcher(Action action)
    {
        if (_disposed)
        {
            return;
        }

        if (_dispatcher is null)
        {
            action();
            return;
        }

        if (_dispatcher is { IsDisposed: false, IsHandleCreated: true })
        {
            try
            {
                _dispatcher.BeginInvoke(action);
                return;
            }
            catch (InvalidOperationException)
            {
                // The WinForms dispatcher is unavailable; discard the callback.
            }
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    /// <summary>
    /// Workaround dla FlyleafLib 3.11.3:
    /// Domyślny stan mieszania napisów (Renderer.blendDesc) definiuje SourceBlendAlpha=Zero i DestinationBlendAlpha=Zero.
    /// W rezultacie rasteryzacja bitmapowych napisów (np. PGS) zeruje kanał alfa w BackBufferze w obszarze napisu.
    /// Ponieważ FlyleafHost pod WinForms używa DirectComposition (AlphaMode.Premultiplied), kompozytor DWM
    /// traktuje ten obszar jako przezroczysty na tło okna WinForms, powodując białe prostokąty w trybie okienkowym.
    /// Ustawienie DestinationBlendAlpha=Blend.One zachowuje nieprzezroczystość bufora wideo (Alpha=1.0)
    /// i eliminuje białe prostokąty bez wpływu na jakość ani blending RGB grafiki PGS.
    /// </summary>
    private static void FixRendererSubtitleBlendState()
    {
        try
        {
            var rendererType = typeof(FlyleafPlayer).Assembly.GetType("FlyleafLib.MediaFramework.MediaRenderer.Renderer");
            var blendDescField = rendererType?.GetField("blendDesc", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            if (blendDescField?.GetValue(null) is Vortice.Direct3D11.BlendDescription desc)
            {
                desc.RenderTarget[0].SourceBlendAlpha = Vortice.Direct3D11.Blend.Zero;
                desc.RenderTarget[0].DestinationBlendAlpha = Vortice.Direct3D11.Blend.One;
                blendDescField.SetValue(null, desc);
            }
        }
        catch
        {
            // Fail-safe: jeśli w przyszłej wersji FlyleafLib pole zmieni nazwę, typ lub strukturę,
            // nie rzucaj wyjątku i pozwól aplikacji działać normalnie.
        }
    }
}
