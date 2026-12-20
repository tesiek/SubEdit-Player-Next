using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using SubEdit.Player.Core.Configuration;
using SubEdit.Player.Core.Playback;

namespace SubEdit.Player.WinForms.Playback.MPV;

/// <summary>
/// Produkcyjna implementacja silnika odtwarzania wideo oparta na natywnej bibliotece <c>libmpv-2.dll</c> (x64).
/// Realizuje neutralne kontrakty <see cref="IPlaybackEngine"/>, <see cref="IEmbeddedTextSubtitleSource"/>,
/// <see cref="IPlaybackEngineCapabilities"/> oraz <see cref="INativeVideoOverlayRenderer"/> bez wycieku typów
/// specyficznych dla MPV do warstwy formularza głównego (<c>Form1</c>).
/// </summary>
internal sealed partial class MpvPlaybackEngine :
    IPlaybackEngine,
    IEmbeddedTextSubtitleSource,
    IPlaybackEngineCapabilities,
    ISeekBarPlayback,
    INativeVideoOverlayRenderer,
    IVideoRenderingProfileControl,
    IAsyncMediaOpen
{
    private const ulong PropTimePos = 1;
    private const ulong PropDuration = 2;
    private const ulong PropPause = 3;
    private const ulong PropEofReached = 4;
    private const ulong PropSubText = 5;
    private const ulong PropHwdecCurrent = 6;

    private readonly Control? _dispatcher;
    private readonly Func<VideoDecodingMode> _videoDecodingModeProvider;
    private readonly object _syncLock = new();
    private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(8);
    private readonly object _loadLock = new();
    private PendingLoad? _pendingLoad;
    private long _startedEntryId;
    private long _activeEntryId;

    private sealed class PendingLoad(CancellationTokenSource deadline)
    {
        public long EntryId { get; set; }
        public volatile bool Cancelled;
        public void Cancel()
        {
            Cancelled = true;
            deadline.Cancel();
            Completion.TrySetCanceled();
        }
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private IntPtr _mpv;
    private IntPtr _attachedHwnd;
    private bool _mpvInitialized;
    private Thread? _eventThread;
    private volatile bool _disposed;

    private string? _mediaPath;
    private IReadOnlyDictionary<int, BluRayClipStreamInfo>? _clipInfoStreams;
    private FFmpegMediaMetadata? _ffmpegMetadata;
    private Dictionary<int, int> _mpvAudioIdToFfIndex = [];
    private Dictionary<int, int> _mpvVideoIdToFfIndex = [];
    private string? _lastTrackListJson;
    private PlaybackState _state = PlaybackState.Stopped;
    private bool _isStopped = true;
    private long _stoppedPosition;
    private long _positionMs;
    private long _durationMs;
    private double? _fps;
    private PlaybackMediaInfo? _mediaInfo;
    private IReadOnlyList<PlaybackAudioTrack> _audioTracks = [];
    private IReadOnlyList<PlaybackVideoTrack> _videoTracks = [];
    private IReadOnlyList<PlaybackSubtitleTrack> _subtitleTracks = [];
    private IReadOnlyList<PlaybackChapter> _chapters = [];
    private Dictionary<int, bool> _subtitleTrackIsBitmap = [];
    private int? _activeAudioTrackId;
    private int? _activeVideoTrackId;
    private int? _activeSubtitleTrackId;
    private bool _subtitlesEnabled = true;
    private string? _currentEmbeddedSubtitleText;
    private bool _tracksReady;

    private int _volumePercent = 100;
    private double _speed = 1.0;
    private double _panX;
    private double _panY;
    private double _zoomLog2;
    private bool _isStatisticsOverlayVisible;

    private MpvGpuProfile _gpuProfile;
    private MpvGpuRenderingProfiles? _gpuRenderingProfiles;
    private long _nextSessionId;
    private long _currentSessionId;
    private ulong _nextSeekRequestId;
    private ulong _seekRequestId;
    private bool _seekWaitingForRestart;
    private bool _seekStarted;
    private SeekRequest? _queuedSeek;
    private SeekRequest? _activeSeek;
    private readonly record struct SeekRequest(long Position, string Flags, bool ToEnd, bool NotifyEnd,
        CancellationToken CancellationToken, Action? Completed);
    private readonly Queue<string> _deferredFrameSteps = new();

    public MpvPlaybackEngine(
        Control? dispatcher = null,
        int initialVolume = 100,
        Func<VideoDecodingMode>? videoDecodingModeProvider = null,
        MpvGpuProfile gpuProfile = MpvGpuProfile.Fast)
    {
        _dispatcher = dispatcher;
        _videoDecodingModeProvider = videoDecodingModeProvider ?? (() => VideoDecodingMode.Automatic);
        _volumePercent = Math.Clamp(initialVolume, 0, 100);
        _gpuProfile = gpuProfile;

        MpvBootstrap.EnsureInitialized();
        _mpv = MpvNative.mpv_create();
        if (_mpv == IntPtr.Zero)
        {
            throw new InvalidOperationException("mpv_create() zwróciło NULL.");
        }

        ConfigurePreInitOptions();
    }

    /// <summary>
    /// Silnik <c>libmpv</c> używa flagi <c>keep-open=always</c> i natywnie obsługuje strumienie MPEG-TS / Blu-ray <c>.m2ts</c>
    /// przy samym końcu pliku bez zawieszania demuxera, dlatego nie wymaga sztucznej blokady seekowania 1000 ms przed EOF.
    /// </summary>
    public bool RequiresM2tsNearEndSeekGuard => false;

    public bool IsStatisticsOverlayVisible => _isStatisticsOverlayVisible;

    public bool TryApplyRenderingProfile(MpvGpuProfile profile)
    {
        lock (_syncLock)
        {
            if (_disposed || !Enum.IsDefined(profile))
            {
                return false;
            }
            if (profile == _gpuProfile)
            {
                return true;
            }
            if (_gpuRenderingProfiles is not null && !_gpuRenderingProfiles.TryApply(profile))
            {
                return false;
            }

            _gpuProfile = profile;
            return true;
        }
    }

    /// <summary>
    /// Przełącza właściwość <c>hwdec</c> (<c>d3d11va</c> / <c>no</c>) w locie na aktywnej sesji bez zamykania pliku wideo.
    /// </summary>
    public bool TryApplyVideoDecodingModeInPlace()
    {
        if (_disposed || !_mpvInitialized || _mpv == IntPtr.Zero)
        {
            return false;
        }

        var decodingMode = _videoDecodingModeProvider();
        var hwdecValue = decodingMode == VideoDecodingMode.Software ? "no" : "d3d11va";
        return MpvNative.SetPropertyString(_mpv, "hwdec", hwdecValue) >= 0;
    }

    /// <summary>
    /// Przełącza wbudowaną nakładkę statystyk <c>stats.lua</c> w <c>libmpv</c> przez oficjalne polecenie
    /// <c>script-binding stats/display-stats-toggle</c>.
    /// </summary>
    public void ToggleStatisticsOverlay()
    {
        if (_disposed || _mpv == IntPtr.Zero)
        {
            return;
        }

        lock (_syncLock)
        {
            EnsureMpvInitializedLocked();
        }

        _isStatisticsOverlayVisible = !_isStatisticsOverlayVisible;
        MpvNative.SetPropertyString(_mpv, "osd-level", _isStatisticsOverlayVisible ? "1" : "0");
        MpvNative.Command(_mpv, "script-binding", "stats/display-stats-toggle");
    }

    public void HideStatisticsOverlay()
    {
        if (_isStatisticsOverlayVisible)
        {
            ToggleStatisticsOverlay();
        }
    }

    public PlaybackDebugOverlayData? GetDebugOverlayData(bool isFullScreen) => null;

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
                return Volatile.Read(ref _stoppedPosition);
            }

            return Math.Max(0, Volatile.Read(ref _positionMs));
        }
    }

    public long DurationMilliseconds => _mediaPath is null ? 0 : Math.Max(0, Volatile.Read(ref _durationMs));

    public double? MediaFramesPerSecond => _mediaPath is null ? null : _fps;

    public PlaybackMediaInfo? MediaInfo => _mediaPath is null ? null : _mediaInfo;

    public IReadOnlyList<PlaybackAudioTrack> AudioTracks => _mediaPath is null || !_tracksReady ? [] : _audioTracks;

    public int? ActiveAudioTrackId => _tracksReady ? _activeAudioTrackId : null;

    public IReadOnlyList<PlaybackVideoTrack> VideoTracks => _mediaPath is null || !_tracksReady ? [] : _videoTracks;

    public int? ActiveVideoTrackId => _tracksReady ? _activeVideoTrackId : null;

    public IReadOnlyList<PlaybackSubtitleTrack> EmbeddedSubtitleTracks => _mediaPath is null || !_tracksReady ? [] : _subtitleTracks;

    public int? ActiveEmbeddedSubtitleTrackId => _tracksReady && _subtitlesEnabled ? _activeSubtitleTrackId : null;

    public string? CurrentEmbeddedSubtitleText =>
        _mediaPath is null || !_tracksReady || !_subtitlesEnabled || _activeSubtitleTrackId is null
            ? null
            : _currentEmbeddedSubtitleText;

    public bool AreTracksReady => _tracksReady;

    public IReadOnlyList<PlaybackChapter> Chapters => _mediaPath is null ? [] : _chapters;

    public int? ActiveChapterIndex
    {
        get
        {
            if (_mediaPath is null || _chapters.Count == 0)
            {
                return null;
            }

            var pos = PositionMilliseconds;
            var active = 0;
            for (var i = 0; i < _chapters.Count; i++)
            {
                if (pos >= _chapters[i].PositionMilliseconds)
                {
                    active = i;
                }
                else
                {
                    break;
                }
            }

            return active;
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
        get => _speed;
        set
        {
            ThrowIfDisposed();
            _speed = Math.Clamp(value, 0.1, 10.0);
            if (_mpvInitialized && _mpv != IntPtr.Zero)
            {
                MpvNative.SetPropertyDouble(_mpv, "speed", _speed);
            }
        }
    }

    public event EventHandler? StateChanged;
    public event EventHandler<PlaybackEndedEventArgs>? PlaybackEnded;
    public event EventHandler? MediaInfoChanged;
    public event EventHandler? TracksReady;
    public event EventHandler? EmbeddedSubtitleTextChanged;

    internal void AttachWindowHandle(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        lock (_syncLock)
        {
            if (_disposed)
            {
                return;
            }

            _attachedHwnd = hwnd;
            if (!_mpvInitialized)
            {
                MpvNative.SetOptionString(_mpv, "wid", hwnd.ToInt64().ToString(CultureInfo.InvariantCulture));
                EnsureMpvInitializedLocked();
            }
            else
            {
                MpvNative.SetPropertyInt64(_mpv, "wid", hwnd.ToInt64());
            }
        }
    }

    internal void SetVideoPanX(double panX)
    {
        _panX = panX;
        if (_mpvInitialized && _mpv != IntPtr.Zero)
        {
            MpvNative.SetPropertyDouble(_mpv, "video-pan-x", panX);
        }
    }

    internal void SetVideoPanY(double panY)
    {
        _panY = panY;
        if (_mpvInitialized && _mpv != IntPtr.Zero)
        {
            MpvNative.SetPropertyDouble(_mpv, "video-pan-y", panY);
        }
    }

    internal void SetVideoZoom(double zoomLog2)
    {
        _zoomLog2 = zoomLog2;
        if (_mpvInitialized && _mpv != IntPtr.Zero)
        {
            MpvNative.SetPropertyDouble(_mpv, "video-zoom", zoomLog2);
        }
    }

    public void Open(string mediaPath) =>
        OpenCoreAsync(mediaPath, 0, CancellationToken.None, continueOnCapturedContext: false).GetAwaiter().GetResult();

    public Task OpenAsync(string mediaPath, CancellationToken cancellationToken, long initialPositionMilliseconds = 0) =>
        OpenCoreAsync(mediaPath, initialPositionMilliseconds, cancellationToken, continueOnCapturedContext: true);

    private async Task OpenCoreAsync(string mediaPath, long initialPositionMilliseconds, CancellationToken cancellationToken, bool continueOnCapturedContext)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaPath);
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(OpenTimeout);
        var load = new PendingLoad(deadline);
        bool replacingMedia;
        lock (_syncLock)
        {
            ThrowIfDisposed();
            EnsureMpvInitializedLocked();
            lock (_loadLock)
            {
                CancelPendingLoad();
                _pendingLoad = load;
                replacingMedia = IsMediaOpen;
                ResetMediaState();
            }
        }
        PostToDispatcher(() => StateChanged?.Invoke(this, EventArgs.Empty));

        var probeToken = deadline.Token;
        var metadataTask = Task.Run(() =>
        {
            probeToken.ThrowIfCancellationRequested();
            var clip = BluRayClipInfoReader.ReadClipInfo(BluRayClipInfoReader.FindMatchingClpiPath(mediaPath));
            return (clip, FFmpegMediaMetadata.TryCapture(mediaPath, clip, probeToken));
        }, probeToken);
        try
        {
            lock (_syncLock)
            {
                ThrowIfDisposed();
                lock (_loadLock)
                {
                    EnsurePendingLoad(load, cancellationToken);
                    var hwdec = _videoDecodingModeProvider() == VideoDecodingMode.Software ? "no" : "d3d11va";
                    MpvNative.SetPropertyString(_mpv, "hwdec", hwdec);
                    ConfigureDemuxerProbing(mediaPath);
                    MpvNative.SetPropertyFlag(_mpv, "pause", true);
                    load.EntryId = MpvNative.LoadFile(_mpv, mediaPath, initialPositionMilliseconds);
                }
            }

            try
            {
                await load.Completion.Task.WaitAsync(probeToken).ConfigureAwait(continueOnCapturedContext);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested &&
                probeToken.IsCancellationRequested && !load.Cancelled)
            {
                throw new TimeoutException("Przekroczono limit czasu otwierania pliku.");
            }

            IReadOnlyDictionary<int, BluRayClipStreamInfo>? clipInfo = null;
            FFmpegMediaMetadata? metadata = null;
            try
            {
                (clipInfo, metadata) = await metadataTask.WaitAsync(probeToken).ConfigureAwait(continueOnCapturedContext);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The movie is ready. Use mpv's metadata if the optional probe reached the deadline.
            }

            long session;
            lock (_syncLock)
            {
                lock (_loadLock)
                {
                    EnsurePendingLoad(load, cancellationToken);
                    if (_startedEntryId != load.EntryId)
                    {
                        throw new InvalidOperationException("libmpv zakończył ładowanie przed otwarciem pliku.");
                    }

                    _clipInfoStreams = clipInfo;
                    _ffmpegMetadata = metadata;
                    RefreshMediaMetadataAndTracks();
                    ApplyVolume();
                    MpvNative.SetPropertyDouble(_mpv, "speed", _speed);
                    _mediaPath = mediaPath;
                    _tracksReady = true;
                    _activeEntryId = load.EntryId;
                    _pendingLoad = null;
                    session = Interlocked.Increment(ref _nextSessionId);
                    Interlocked.Exchange(ref _currentSessionId, session);
                }
            }

            PostToDispatcher(() =>
            {
                if (_disposed || SessionId != session)
                {
                    return;
                }
                if (replacingMedia)
                {
                    EmbeddedSubtitleTextChanged?.Invoke(this, EventArgs.Empty);
                }
                MediaInfoChanged?.Invoke(this, EventArgs.Empty);
                TracksReady?.Invoke(this, EventArgs.Empty);
            });
        }
        catch
        {
            lock (_syncLock)
            {
                lock (_loadLock)
                {
                    if (ReferenceEquals(load, _pendingLoad))
                    {
                        CancelPendingLoad();
                        ResetMediaState();
                        StopNativeFile();
                    }
                }
            }
            throw;
        }
        finally
        {
            deadline.Cancel();
        }
    }

    // Call only while holding _loadLock.
    private void EnsurePendingLoad(PendingLoad load, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ReferenceEquals(_pendingLoad, load) || _disposed)
        {
            throw new OperationCanceledException();
        }
    }

    private void CancelPendingLoad()
    {
        var pending = _pendingLoad;
        _pendingLoad = null;
        pending?.Cancel();
    }

    public void Close()
    {
        lock (_syncLock)
        {
            ThrowIfDisposed();
            lock (_loadLock)
            {
                if (_pendingLoad is null && _mediaPath is null && _state == PlaybackState.Stopped)
                {
                    return;
                }
                CancelPendingLoad();
                ResetMediaState();
                StopNativeFile();
            }
        }
        PostToDispatcher(() => StateChanged?.Invoke(this, EventArgs.Empty));
        PostToDispatcher(() => EmbeddedSubtitleTextChanged?.Invoke(this, EventArgs.Empty));
    }

    private void StopNativeFile()
    {
        if (_mpvInitialized && _mpv != IntPtr.Zero)
        {
            var error = MpvNative.Command(_mpv, "stop");
            if (error < 0)
            {
                Debug.WriteLine($"libmpv stop: {MpvNative.GetErrorString(error)}");
            }
        }
    }

    private void ResetMediaState()
    {
        Interlocked.Exchange(ref _currentSessionId, 0);
        _activeEntryId = 0;
        ResetSeekRequests();
        _tracksReady = false;
        _mediaPath = null;
        _clipInfoStreams = null;
        _ffmpegMetadata = null;
        _mpvAudioIdToFfIndex = [];
        _mpvVideoIdToFfIndex = [];
        _lastTrackListJson = null;
        _isStopped = true;
        Volatile.Write(ref _stoppedPosition, 0);
        Volatile.Write(ref _positionMs, 0);
        Volatile.Write(ref _durationMs, 0);
        _fps = null;
        _mediaInfo = null;
        _audioTracks = [];
        _videoTracks = [];
        _subtitleTracks = [];
        _chapters = [];
        _subtitleTrackIsBitmap = [];
        _activeAudioTrackId = null;
        _activeVideoTrackId = null;
        _activeSubtitleTrackId = null;
        _currentEmbeddedSubtitleText = null;
        _state = PlaybackState.Stopped;
    }

    public void Play()
    {
        ThrowIfDisposed();
        if (_mediaPath is null || !_mpvInitialized)
        {
            return;
        }

        lock (_syncLock)
        {
            var stoppedPos = Volatile.Read(ref _stoppedPosition);
            var pendingSeek = _queuedSeek ?? _activeSeek;
            if ((_state == PlaybackState.Ended && pendingSeek is not { ToEnd: false }) ||
                pendingSeek is { ToEnd: true })
            {
                ResetSeekRequests();
                MpvNative.Command(_mpv, "seek", "0", "absolute+exact");
                Volatile.Write(ref _positionMs, 0);
            }
            else if (_isStopped && stoppedPos > 0)
            {
                var targetSec = (stoppedPos / 1000.0).ToString("F6", CultureInfo.InvariantCulture);
                MpvNative.Command(_mpv, "seek", targetSec, "absolute+exact");
            }

            _isStopped = false;
            MpvNative.SetPropertyFlag(_mpv, "pause", false);
            SetState(PlaybackState.Playing);
        }
    }

    public void Pause()
    {
        ThrowIfDisposed();
        if (_mediaPath is null || !_mpvInitialized)
        {
            return;
        }

        _isStopped = false;
        MpvNative.SetPropertyFlag(_mpv, "pause", true);
        if (_state != PlaybackState.Ended)
        {
            SetState(PlaybackState.Paused);
        }
    }

    public void Stop()
    {
        ThrowIfDisposed();
        if (_mediaPath is null || !_mpvInitialized)
        {
            return;
        }

        lock (_syncLock)
        {
            ResetSeekRequests();
        }
        MpvNative.SetPropertyFlag(_mpv, "pause", true);
        MpvNative.Command(_mpv, "seek", "0", "absolute+exact");
        _isStopped = true;
        Volatile.Write(ref _stoppedPosition, 0);
        Volatile.Write(ref _positionMs, 0);
        SetState(PlaybackState.Stopped);
        PostToDispatcher(() => EmbeddedSubtitleTextChanged?.Invoke(this, EventArgs.Empty));
    }

    public void Seek(long positionMilliseconds, bool forward = false) =>
        QueueSeek(positionMilliseconds, "absolute+keyframes");

    public bool TrySeek(long positionMilliseconds, bool forward) =>
        QueueSeek(positionMilliseconds, "absolute+keyframes");

    public void SeekPrecise(long positionMilliseconds) =>
        QueueSeek(positionMilliseconds, "absolute+exact");

    public void SeekPrecise(long positionMilliseconds, CancellationToken cancellationToken, Action completed) =>
        QueueSeek(positionMilliseconds, "absolute+exact", cancellationToken: cancellationToken, completed: completed);

    public void SeekToEnd(long safePositionMilliseconds) =>
        QueueSeek(safePositionMilliseconds, "absolute+exact", toEnd: true);

    private bool QueueSeek(long positionMilliseconds, string flags, bool toEnd = false,
        CancellationToken cancellationToken = default, Action? completed = null)
    {
        lock (_syncLock)
        {
            ThrowIfDisposed();
            if (_mediaPath is null || !_mpvInitialized || cancellationToken.IsCancellationRequested)
            {
                return false;
            }

            var seek = new SeekRequest(Math.Max(0, positionMilliseconds), flags, toEnd,
                toEnd && _state == PlaybackState.Playing, cancellationToken, completed);
            if (toEnd)
            {
                Pause();
            }

            _deferredFrameSteps.Clear();
            if (_seekRequestId != 0 || (completed is not null && _seekWaitingForRestart))
            {
                // A seek with a completion callback must get its own PlaybackRestart.
                _queuedSeek = seek;
            }
            else
            {
                _queuedSeek = null;
                if (!SendSeek(seek))
                {
                    return false;
                }
            }

            if (_isStopped)
            {
                Volatile.Write(ref _stoppedPosition, seek.Position);
            }
            if (_state != PlaybackState.Ended && !toEnd)
            {
                Volatile.Write(ref _positionMs, seek.Position);
            }

            return true;
        }
    }

    // All pending transport state is owned by _syncLock.
    private bool SendSeek(SeekRequest seek)
    {
        if (seek.CancellationToken.IsCancellationRequested)
        {
            return false;
        }

        var target = (seek.Position / 1000d).ToString("F3", CultureInfo.InvariantCulture);
        var id = ++_nextSeekRequestId;
        var error = MpvNative.CommandAsync(_mpv, id, "seek", target, seek.Flags);
        if (error < 0)
        {
            Debug.WriteLine($"libmpv seek: {MpvNative.GetErrorString(error)}");
            return false;
        }

        _activeSeek = seek;
        _seekRequestId = id;
        _seekWaitingForRestart = true;
        _seekStarted = false;
        return true;
    }

    private void OnSeekReply(ulong id, int error)
    {
        if (id == 0 || id != _seekRequestId)
        {
            return;
        }

        _seekRequestId = 0;
        if (error < 0)
        {
            _activeSeek = null;
            _seekWaitingForRestart = false;
            Debug.WriteLine($"libmpv seek: {MpvNative.GetErrorString(error)}");
        }

        if (_queuedSeek is { } seek && (seek.Completed is null || !_seekWaitingForRestart))
        {
            _queuedSeek = null;
            if (SendSeek(seek))
            {
                return;
            }
        }

        if (!_seekWaitingForRestart)
        {
            FinishSeek();
        }
    }

    private void ResetSeekRequests()
    {
        _seekRequestId = 0;
        _queuedSeek = null;
        _activeSeek = null;
        _seekWaitingForRestart = false;
        _seekStarted = false;
        _deferredFrameSteps.Clear();
    }

    private void FinishSeek()
    {
        _seekWaitingForRestart = false;
        _seekStarted = false;
        var completed = _activeSeek;
        _activeSeek = null;
        if (_queuedSeek is { } next)
        {
            _queuedSeek = null;
            if (SendSeek(next))
            {
                return;
            }
        }

        if (completed is { Completed: { } notify } finalSeek)
        {
            var session = SessionId;
            PostToDispatcher(() =>
            {
                if (!_disposed && session == SessionId && !finalSeek.CancellationToken.IsCancellationRequested)
                {
                    notify();
                }
            });
        }

        if (completed is { ToEnd: true } endSeek && _deferredFrameSteps.Count == 0)
        {
            SetState(PlaybackState.Ended);
            if (endSeek.NotifyEnd)
            {
                NotifyPlaybackEnded();
            }
        }
        else if (completed is { ToEnd: false } && _state == PlaybackState.Ended)
        {
            SetState(PlaybackState.Paused);
        }

        while (_deferredFrameSteps.TryDequeue(out var command))
        {
            var error = MpvNative.CommandAsync(_mpv, 0, command);
            if (error < 0)
            {
                Debug.WriteLine($"libmpv {command}: {MpvNative.GetErrorString(error)}");
            }
        }
    }

    public void StepFrameForward() => StepFrame("frame-step");

    public void StepFrameBackward() => StepFrame("frame-back-step");

    private void StepFrame(string command)
    {
        lock (_syncLock)
        {
            ThrowIfDisposed();
            if (_mediaPath is null || !_mpvInitialized)
            {
                return;
            }

            _isStopped = false;
            if (_seekWaitingForRestart || _seekRequestId != 0)
            {
                _deferredFrameSteps.Enqueue(command);
            }
            else
            {
                RunFrameStep(command);
            }
        }
        SetState(PlaybackState.Paused);
    }

    private void RunFrameStep(string command)
    {
        var error = MpvNative.Command(_mpv, command);
        if (error < 0)
        {
            Debug.WriteLine($"libmpv {command}: {MpvNative.GetErrorString(error)}");
        }
        if (MpvNative.TryGetPropertyDouble(_mpv, "time-pos", out var timePos))
        {
            Volatile.Write(ref _positionMs, Math.Max(0, (long)Math.Round(timePos * 1000d)));
        }
    }

    public bool SelectAudioTrack(int trackId)
    {
        ThrowIfDisposed();
        if (_mediaPath is null || !_tracksReady || !_mpvInitialized)
        {
            return false;
        }

        if (_audioTracks.All(t => t.Id != trackId))
        {
            return false;
        }

        var err = MpvNative.SetPropertyInt64(_mpv, "aid", trackId);
        if (err >= 0)
        {
            _activeAudioTrackId = trackId;
            return true;
        }

        return false;
    }

    public bool SelectVideoTrack(int trackId)
    {
        ThrowIfDisposed();
        if (_mediaPath is null || !_tracksReady || !_mpvInitialized)
        {
            return false;
        }

        if (_videoTracks.All(t => t.Id != trackId))
        {
            return false;
        }

        var err = MpvNative.SetPropertyInt64(_mpv, "vid", trackId);
        if (err >= 0)
        {
            _activeVideoTrackId = trackId;
            UpdateActiveVideoMetadata();
            PostToDispatcher(() => MediaInfoChanged?.Invoke(this, EventArgs.Empty));
            return true;
        }

        return false;
    }

    public bool SelectEmbeddedSubtitleTrack(int? trackId)
    {
        ThrowIfDisposed();
        if (_mediaPath is null || !_tracksReady || !_mpvInitialized)
        {
            return false;
        }

        if (trackId is null)
        {
            _subtitlesEnabled = false;
            _activeSubtitleTrackId = null;
            _currentEmbeddedSubtitleText = null;
            MpvNative.SetPropertyString(_mpv, "sid", "no");
            MpvNative.SetPropertyFlag(_mpv, "sub-visibility", false);
            PostToDispatcher(() => EmbeddedSubtitleTextChanged?.Invoke(this, EventArgs.Empty));
            return true;
        }

        if (_subtitleTracks.All(t => t.Id != trackId.Value))
        {
            return false;
        }

        _subtitlesEnabled = true;
        _activeSubtitleTrackId = trackId.Value;
        var isBitmap = _subtitleTrackIsBitmap.TryGetValue(trackId.Value, out var bmp) && bmp;
        // Napisy tekstowe są renderowane przez warstwę nakładki SubEdit (Tryb A lub Tryb B);
        // napisy bitmapowe (np. PGS / VobSub) są renderowane bezpośrednio przez dekoder napisów libmpv.
        MpvNative.SetPropertyFlag(_mpv, "sub-visibility", isBitmap);
        var err = MpvNative.SetPropertyInt64(_mpv, "sid", trackId.Value);
        PostToDispatcher(() => EmbeddedSubtitleTextChanged?.Invoke(this, EventArgs.Empty));
        return err >= 0;
    }

    public void SelectChapter(int chapterIndex)
    {
        ThrowIfDisposed();
        if (_mediaPath is null || chapterIndex < 0 || chapterIndex >= _chapters.Count)
        {
            return;
        }

        SeekPrecise(_chapters[chapterIndex].PositionMilliseconds);
    }

    public void Dispose()
    {
        IntPtr handle;
        Thread? eventThread;
        lock (_syncLock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            Interlocked.Exchange(ref _currentSessionId, 0);
            lock (_loadLock)
            {
                CancelPendingLoad();
            }
            handle = _mpv;
            _mpv = IntPtr.Zero;
            eventThread = _eventThread;
        }

        StateChanged = null;
        PlaybackEnded = null;
        MediaInfoChanged = null;
        TracksReady = null;
        EmbeddedSubtitleTextChanged = null;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        // mpv_wakeup interrupts the wait, but the event buffer is owned by the handle
        // until the reader has stopped. The client API forbids destroying it concurrently.
        MpvNative.mpv_wakeup(handle);
        eventThread?.Join();
        MpvNative.mpv_terminate_destroy(handle);
    }

    private void ConfigurePreInitOptions()
    {
        MpvNative.SetOptionString(_mpv, "config", "no");
        MpvNative.SetOptionString(_mpv, "terminal", "no");
        MpvNative.SetOptionString(_mpv, "idle", "yes");
        MpvNative.SetOptionString(_mpv, "keep-open", "always");
        MpvNative.SetOptionString(_mpv, "keep-open-pause", "yes");
        MpvNative.SetOptionString(_mpv, "hr-seek-framedrop", "no");
        MpvNative.SetOptionString(_mpv, "osc", "no");
        MpvNative.SetOptionString(_mpv, "load-stats-overlay", "yes");
        MpvNative.SetOptionString(_mpv, "osd-margin-y", "65");
        MpvNative.SetOptionString(_mpv, "osd-level", "0");
        MpvNative.SetOptionString(_mpv, "osd-on-seek", "no");
        MpvNative.SetOptionString(_mpv, "osd-bar", "no");
        MpvNative.SetOptionString(_mpv, "input-default-bindings", "no");
        MpvNative.SetOptionString(_mpv, "input-vo-keyboard", "no");
        MpvNative.SetOptionString(_mpv, "input-cursor", "no");
        MpvNative.SetOptionString(_mpv, "input-cursor-passthrough", "yes");
        MpvNative.SetOptionString(_mpv, "vo", "gpu-next");
        MpvNative.SetOptionString(_mpv, "gpu-api", "d3d11");
        MpvNative.SetOptionString(_mpv, "gpu-context", "d3d11");
        MpvNative.SetOptionString(_mpv, "sub-visibility", "no");
        MpvNative.SetOptionString(_mpv, "sub-auto", "no");
        MpvNative.SetOptionString(_mpv, "sub-ass-vsfilter-color-compat", "no");
    }

    private void EnsureMpvInitializedLocked()
    {
        if (_mpvInitialized || _mpv == IntPtr.Zero)
        {
            return;
        }

        if (_attachedHwnd == IntPtr.Zero)
        {
            MpvNative.SetOptionString(_mpv, "vo", "null");
        }

        var err = MpvNative.mpv_initialize(_mpv);
        if (err < 0)
        {
            throw new InvalidOperationException($"mpv_initialize() nie powiodło się: {MpvNative.GetErrorString(err)}");
        }

        _gpuRenderingProfiles = new MpvGpuRenderingProfiles(_mpv);
        if (!_gpuRenderingProfiles.TryApply(_gpuProfile))
        {
            throw new InvalidOperationException("Nie udało się ustawić początkowego profilu renderowania libmpv.");
        }
        _mpvInitialized = true;

        MpvNative.ObserveProperty(_mpv, PropTimePos, "time-pos", MpvFormat.Double);
        MpvNative.ObserveProperty(_mpv, PropDuration, "duration", MpvFormat.Double);
        MpvNative.ObserveProperty(_mpv, PropPause, "pause", MpvFormat.Flag);
        MpvNative.ObserveProperty(_mpv, PropEofReached, "eof-reached", MpvFormat.Flag);
        MpvNative.ObserveProperty(_mpv, PropSubText, "sub-text/ass", MpvFormat.String);
        MpvNative.ObserveProperty(_mpv, PropHwdecCurrent, "hwdec-current", MpvFormat.String);

        ApplyVolume();
        MpvNative.SetPropertyDouble(_mpv, "speed", _speed);
        MpvNative.SetPropertyDouble(_mpv, "video-pan-x", _panX);
        MpvNative.SetPropertyDouble(_mpv, "video-pan-y", _panY);
        MpvNative.SetPropertyDouble(_mpv, "video-zoom", _zoomLog2);

        _eventThread = new Thread(EventLoop)
        {
            Name = "SubEdit.MpvEventLoop",
            IsBackground = true
        };
        _eventThread.Start();
    }

    private unsafe void EventLoop()
    {
        while (!_disposed)
        {
            var handle = _mpv;
            if (handle == IntPtr.Zero)
            {
                break;
            }

            var ev = MpvNative.mpv_wait_event(handle, 0.5);
            if (ev is null || _disposed)
            {
                break;
            }

            switch (ev->EventId)
            {
                case MpvEventId.None:
                    break;

                case MpvEventId.Shutdown:
                    return;

                case MpvEventId.StartFile when ev->Data is not null:
                    lock (_loadLock)
                    {
                        _startedEntryId = ((MpvEventStartFile*)ev->Data)->PlaylistEntryId;
                    }
                    break;

                case MpvEventId.FileLoaded:
                    lock (_loadLock)
                    {
                        if (_pendingLoad is { } load && load.EntryId == _startedEntryId)
                        {
                            load.Completion.TrySetResult();
                        }
                    }
                    break;

                case MpvEventId.EndFile when ev->Data is not null:
                    HandleEndFile(*(MpvEventEndFile*)ev->Data);
                    break;

                case MpvEventId.CommandReply:
                    lock (_syncLock)
                    {
                        if (!_disposed && _activeEntryId != 0 && _activeEntryId == _startedEntryId)
                        {
                            OnSeekReply(ev->ReplyUserdata, ev->Error);
                        }
                    }
                    break;

                case MpvEventId.Seek:
                    lock (_syncLock)
                    {
                        if (!_disposed && _activeEntryId != 0 && _activeEntryId == _startedEntryId)
                        {
                            // mpv acknowledges the seek command before starting the queued seek.
                            // Events already queued for a superseded target belong to the previous seek.
                            _seekStarted = _seekWaitingForRestart && _seekRequestId == 0;
                        }
                    }
                    break;

                case MpvEventId.PlaybackRestart:
                    lock (_syncLock)
                    {
                        if (!_disposed && _activeEntryId != 0 && _activeEntryId == _startedEntryId)
                        {
                            if (_seekStarted && _seekWaitingForRestart)
                            {
                                FinishSeek();
                            }
                        }
                    }
                    break;

                case MpvEventId.PropertyChange when ev->ReplyUserdata == PropEofReached:
                    lock (_syncLock)
                    {
                        lock (_loadLock)
                        {
                            if (ev->Data is not null && _activeEntryId != 0 && _activeEntryId == _startedEntryId)
                            {
                                var property = (MpvEventProperty*)ev->Data;
                                if (property->Format == MpvFormat.Flag && property->Data is not null &&
                                    *(int*)property->Data != 0 && _state == PlaybackState.Playing)
                                {
                                    ResetSeekRequests();
                                    SetState(PlaybackState.Ended);
                                    NotifyPlaybackEnded();
                                }
                            }
                        }
                    }
                    break;

                case MpvEventId.PropertyChange:
                    if (ev->Data is not null)
                    {
                        lock (_loadLock)
                        {
                            if (_activeEntryId != 0 && _activeEntryId == _startedEntryId)
                            {
                                HandlePropertyChange(ev->ReplyUserdata, (MpvEventProperty*)ev->Data);
                            }
                        }
                    }
                    break;
            }
        }
    }

    private void HandleEndFile(MpvEventEndFile endFile)
    {
        lock (_syncLock)
        {
            lock (_loadLock)
            {
                if (_disposed)
                {
                    return;
                }
                if (_startedEntryId == endFile.PlaylistEntryId)
                {
                    _startedEntryId = 0;
                }
                if (_pendingLoad is { } load && load.EntryId == endFile.PlaylistEntryId)
                {
                    if (endFile.Reason == MpvEndFileReason.Redirect && endFile.PlaylistInsertId > 0)
                    {
                        load.EntryId = endFile.PlaylistInsertId;
                    }
                    else
                    {
                        load.Completion.TrySetException(new InvalidOperationException(endFile.Error < 0
                            ? MpvNative.GetErrorString(endFile.Error)
                            : "libmpv zakończył ładowanie pliku."));
                    }
                    return;
                }
                if (endFile.Reason != MpvEndFileReason.Error ||
                    _activeEntryId == 0 || _activeEntryId != endFile.PlaylistEntryId)
                {
                    return;
                }

                Debug.WriteLine($"libmpv playback failed: {MpvNative.GetErrorString(endFile.Error)}");
                ResetMediaState();
            }
        }

        PostToDispatcher(() => StateChanged?.Invoke(this, EventArgs.Empty));
    }

    private unsafe void HandlePropertyChange(ulong userdata, MpvEventProperty* prop)
    {
        switch (userdata)
        {
            case PropTimePos:
                if (prop->Format == MpvFormat.Double && prop->Data is not null)
                {
                    var sec = *(double*)prop->Data;
                    var ms = Math.Max(0, (long)Math.Round(sec * 1000.0));
                    Volatile.Write(ref _positionMs, ms);
                }
                break;

            case PropDuration:
                if (prop->Format == MpvFormat.Double && prop->Data is not null)
                {
                    var sec = *(double*)prop->Data;
                    var ms = Math.Max(0, (long)Math.Round(sec * 1000.0));
                    Volatile.Write(ref _durationMs, ms);
                }
                break;

            case PropSubText:
                {
                    string? text = null;
                    if (prop->Format == MpvFormat.String && prop->Data is not null)
                    {
                        var strPtr = *(byte**)prop->Data;
                        if (strPtr is not null && Marshal.PtrToStringUTF8((IntPtr)strPtr) is { } assText)
                        {
                            text = EmbeddedSubtitleMarkup.FromAssEvents(assText);
                        }
                    }

                    _currentEmbeddedSubtitleText = string.IsNullOrWhiteSpace(text) ? null : text;
                    PostToDispatcher(() => EmbeddedSubtitleTextChanged?.Invoke(this, EventArgs.Empty));
                    break;
                }

            case PropHwdecCurrent:
                if (_mediaInfo is not null && prop->Format == MpvFormat.String && prop->Data is not null)
                {
                    var strPtr = *(byte**)prop->Data;
                    var hwdec = strPtr is not null ? Marshal.PtrToStringUTF8((IntPtr)strPtr) : null;
                    bool isHw = !string.IsNullOrWhiteSpace(hwdec) &&
                                !string.Equals(hwdec, "no", StringComparison.OrdinalIgnoreCase);
                    if (_mediaInfo.IsHardwareAccelerated != isHw)
                    {
                        _mediaInfo = _mediaInfo with { IsHardwareAccelerated = isHw };
                        PostToDispatcher(() => MediaInfoChanged?.Invoke(this, EventArgs.Empty));
                    }
                }
                break;
        }
    }

    private void ConfigureDemuxerProbing(string mediaPath)
    {
        if (_mpv == IntPtr.Zero)
        {
            return;
        }

        if (FFmpegMediaMetadata.IsMpegProgramStream(mediaPath))
        {
            MpvNative.SetPropertyString(_mpv, "demuxer-lavf-probesize", "10000000");
            MpvNative.SetPropertyString(_mpv, "demuxer-lavf-analyzeduration", "15");
        }
        else
        {
            MpvNative.SetPropertyString(_mpv, "demuxer-lavf-probesize", "0");
            MpvNative.SetPropertyString(_mpv, "demuxer-lavf-analyzeduration", "0");
        }
    }

    private void RefreshMediaMetadataAndTracks()
    {
        if (_mpv == IntPtr.Zero)
        {
            return;
        }

        if (_ffmpegMetadata?.DurationMilliseconds is > 0)
        {
            Volatile.Write(ref _durationMs, _ffmpegMetadata.DurationMilliseconds.Value);
        }
        else if (MpvNative.TryGetPropertyDouble(_mpv, "duration", out var durSec))
        {
            Volatile.Write(ref _durationMs, Math.Max(0, (long)Math.Round(durSec * 1000.0)));
        }

        if (MpvNative.TryGetPropertyDouble(_mpv, "container-fps", out var fps) && fps > 0)
        {
            _fps = fps;
        }
        else if (MpvNative.TryGetPropertyDouble(_mpv, "estimated-vf-fps", out var vfFps) && vfFps > 0)
        {
            _fps = vfFps;
        }

        MpvNative.TryGetPropertyInt64(_mpv, "video-params/w", out var width);
        MpvNative.TryGetPropertyInt64(_mpv, "video-params/h", out var height);
        MpvNative.TryGetPropertyInt64(_mpv, "video-params/dw", out var dWidth);
        MpvNative.TryGetPropertyInt64(_mpv, "video-params/dh", out var dHeight);
        var videoFormat = MpvNative.GetPropertyString(_mpv, "video-format") ??
                          MpvNative.GetPropertyString(_mpv, "video-codec") ?? string.Empty;
        var hwdecCurrent = MpvNative.GetPropertyString(_mpv, "hwdec-current");
        bool isHw = !string.IsNullOrWhiteSpace(hwdecCurrent) &&
                    !string.Equals(hwdecCurrent, "no", StringComparison.OrdinalIgnoreCase);

        ParseTrackList(ref width, ref height, ref videoFormat);
        if (_ffmpegMetadata is { Chapters.Count: > 0 })
        {
            _chapters = _ffmpegMetadata.Chapters;
        }
        else
        {
            ParseChapterList();
        }

        var activeFfVideo = GetActiveFfVideoStream();
        if (activeFfVideo is not null)
        {
            if (activeFfVideo.FramesPerSecond is > 0)
            {
                _fps = activeFfVideo.FramesPerSecond;
            }

            _mediaInfo = new PlaybackMediaInfo(
                HasVideo: activeFfVideo.Width > 0 && activeFfVideo.Height > 0,
                Width: activeFfVideo.Width,
                Height: activeFfVideo.Height,
                DisplayWidth: activeFfVideo.DisplayWidth,
                DisplayHeight: activeFfVideo.DisplayHeight,
                VideoCodecName: activeFfVideo.CodecName,
                VideoFourCc: activeFfVideo.FourCc,
                IsHardwareAccelerated: isHw)
            {
                AviCodecId = activeFfVideo.AviCodecId
            };
            return;
        }

        var dispW = dWidth > 0 ? (int)dWidth : (int)width;
        var dispH = dHeight > 0 ? (int)dHeight : (int)height;
        var codecDisplay = MediaCodecDisplay.VideoName(videoFormat, detailed: false);
        if (string.IsNullOrWhiteSpace(codecDisplay))
        {
            codecDisplay = (videoFormat ?? string.Empty).ToUpperInvariant();
        }

        _mediaInfo = new PlaybackMediaInfo(
            HasVideo: width > 0 && height > 0,
            Width: (int)width,
            Height: (int)height,
            DisplayWidth: dispW,
            DisplayHeight: dispH,
            VideoCodecName: codecDisplay,
            VideoFourCc: string.Empty,
            IsHardwareAccelerated: isHw);
    }

    private FFmpegVideoStreamInfo? GetActiveFfVideoStream()
    {
        if (_ffmpegMetadata is null || _ffmpegMetadata.VideoStreams.Count == 0)
        {
            return null;
        }

        if (_activeVideoTrackId is int activeVid &&
            _mpvVideoIdToFfIndex.TryGetValue(activeVid, out var ffIndex))
        {
            var matched = _ffmpegMetadata.VideoStreams.FirstOrDefault(v => v.StreamIndex == ffIndex);
            if (matched is not null)
            {
                return matched;
            }
        }

        return _ffmpegMetadata.VideoStreams[0];
    }

    private void UpdateActiveVideoMetadata()
    {
        var activeFfVideo = GetActiveFfVideoStream();
        if (activeFfVideo is null)
        {
            return;
        }

        if (activeFfVideo.FramesPerSecond is > 0)
        {
            _fps = activeFfVideo.FramesPerSecond;
        }

        var isHw = _mediaInfo?.IsHardwareAccelerated;
        _mediaInfo = new PlaybackMediaInfo(
            HasVideo: activeFfVideo.Width > 0 && activeFfVideo.Height > 0,
            Width: activeFfVideo.Width,
            Height: activeFfVideo.Height,
            DisplayWidth: activeFfVideo.DisplayWidth,
            DisplayHeight: activeFfVideo.DisplayHeight,
            VideoCodecName: activeFfVideo.CodecName,
            VideoFourCc: activeFfVideo.FourCc,
            IsHardwareAccelerated: isHw)
        {
            AviCodecId = activeFfVideo.AviCodecId
        };
    }

    private void ParseTrackList(ref long width, ref long height, ref string videoFormat)
    {
        var json = MpvNative.GetPropertyString(_mpv, "track-list");
        _lastTrackListJson = json;
        if (string.IsNullOrWhiteSpace(json))
        {
            _audioTracks = [];
            _videoTracks = [];
            _subtitleTracks = [];
            _mpvAudioIdToFfIndex = [];
            _mpvVideoIdToFfIndex = [];
            return;
        }

        var audios = new List<PlaybackAudioTrack>();
        var videos = new List<PlaybackVideoTrack>();
        var subs = new List<PlaybackSubtitleTrack>();
        var subBitmaps = new Dictionary<int, bool>();
        var audioIdToFf = new Dictionary<int, int>();
        var videoIdToFf = new Dictionary<int, int>();
        int? activeAid = null;
        int? activeVid = null;
        int? activeSid = null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    var type = el.TryGetProperty("type", out var tProp) ? tProp.GetString() : null;
                    var id = el.TryGetProperty("id", out var idProp) && idProp.TryGetInt32(out var parsedId) ? parsedId : -1;
                    if (id < 0 || string.IsNullOrEmpty(type))
                    {
                        continue;
                    }

                    if (el.TryGetProperty("external", out var extProp) && extProp.ValueKind == JsonValueKind.True)
                    {
                        continue;
                    }

                    if ((el.TryGetProperty("image", out var imgProp) && imgProp.ValueKind == JsonValueKind.True) ||
                        (el.TryGetProperty("albumart", out var artProp) && artProp.ValueKind == JsonValueKind.True))
                    {
                        continue;
                    }

                    var ffIndex = el.TryGetProperty("ff-index", out var ffProp) && ffProp.TryGetInt32(out var parsedFf)
                        ? (int?)parsedFf
                        : null;
                    var srcId = el.TryGetProperty("src-id", out var srcIdProp) && srcIdProp.TryGetInt32(out var parsedSrcId)
                        ? (int?)parsedSrcId
                        : null;
                    var rawLang = el.TryGetProperty("lang", out var langProp) ? langProp.GetString() : null;
                    var lang = ResolveTrackLanguage(rawLang, srcId, _clipInfoStreams);
                    var title = el.TryGetProperty("title", out var titleProp) && !string.IsNullOrWhiteSpace(titleProp.GetString())
                        ? titleProp.GetString()
                        : null;
                    var codec = el.TryGetProperty("codec", out var codecProp) ? codecProp.GetString() : null;
                    var decoder = el.TryGetProperty("decoder", out var decProp) ? decProp.GetString() : null;
                    var codecDesc = el.TryGetProperty("codec-desc", out var codecDescProp) ? codecDescProp.GetString() : null;
                    var codecProfile = el.TryGetProperty("codec-profile", out var profileProp) ? profileProp.GetString() : null;
                    var selected = el.TryGetProperty("selected", out var selProp) && selProp.ValueKind == JsonValueKind.True;

                    if (string.Equals(type, "audio", StringComparison.OrdinalIgnoreCase))
                    {
                        var ffAudio = MatchFfAudioStream(ffIndex, srcId, audios.Count);
                        if (ffAudio is not null)
                        {
                            audioIdToFf[id] = ffAudio.StreamIndex;
                            var ffTitle = !string.IsNullOrWhiteSpace(ffAudio.Title) ? ffAudio.Title : null;
                            var ffName = ffTitle ?? ffAudio.Language ?? "Język nieznany";
                            audios.Add(new PlaybackAudioTrack(
                                Id: id,
                                Name: ffName,
                                HasDetails: true,
                                Description: ffTitle,
                                Language: ffAudio.Language,
                                CodecDescription: ffAudio.Codec,
                                SampleRate: (uint)Math.Max(0, ffAudio.SampleRate ?? 0),
                                Channels: (uint)Math.Max(0, ffAudio.Channels ?? 0),
                                Bitrate: (uint)Math.Max(0, ffAudio.CodecBitrate),
                                CodecVariant: ffAudio.CodecVariant,
                                EffectiveChannelLayout: ffAudio.NativeChannelLayout));
                        }
                        else
                        {
                            var sampleRate = el.TryGetProperty("demux-samplerate", out var srProp) && srProp.TryGetUInt32(out var sr) ? sr : 0u;
                            var channels = el.TryGetProperty("demux-channel-count", out var chProp) && chProp.TryGetUInt32(out var ch) ? ch : 0u;
                            var bitrate = el.TryGetProperty("demux-bitrate", out var brProp) && brProp.TryGetUInt32(out var br) ? br : 0u;
                            var demuxChannels = el.TryGetProperty("demux-channels", out var dchProp) ? dchProp.GetString() : null;
                            var effectiveLayout = ResolveEffectiveChannelLayout(demuxChannels, (int)channels);
                            var variant = DetectAudioCodecVariant(codec, codecProfile, codecDesc);
                            var name = title ?? lang ?? "Język nieznany";

                            audios.Add(new PlaybackAudioTrack(
                                Id: id,
                                Name: name,
                                HasDetails: true,
                                Description: title,
                                Language: lang,
                                CodecDescription: codec ?? codecDesc,
                                SampleRate: sampleRate,
                                Channels: channels,
                                Bitrate: bitrate,
                                CodecVariant: variant,
                                EffectiveChannelLayout: effectiveLayout));
                        }

                        if (selected) activeAid = id;
                    }
                    else if (string.Equals(type, "video", StringComparison.OrdinalIgnoreCase))
                    {
                        var ffVideo = MatchFfVideoStream(ffIndex, srcId, videos.Count);
                        if (ffVideo is not null)
                        {
                            videoIdToFf[id] = ffVideo.StreamIndex;
                            var ffTitle = !string.IsNullOrWhiteSpace(ffVideo.Title) ? ffVideo.Title : null;
                            var ffName = ffTitle ?? ffVideo.Language ?? "Język nieznany";
                            videos.Add(new PlaybackVideoTrack(
                                Id: id,
                                Name: ffName,
                                HasDetails: true,
                                Description: ffTitle,
                                Language: ffVideo.Language,
                                CodecDescription: ffVideo.Codec,
                                Width: (uint)Math.Max(0, ffVideo.Width),
                                Height: (uint)Math.Max(0, ffVideo.Height),
                                FramesPerSecond: ffVideo.FramesPerSecond,
                                Bitrate: (uint)Math.Max(0, ffVideo.CodecBitrate)));

                            if (selected)
                            {
                                activeVid = id;
                                width = ffVideo.Width;
                                height = ffVideo.Height;
                                if (!string.IsNullOrEmpty(ffVideo.Codec)) videoFormat = ffVideo.Codec;
                                if (ffVideo.FramesPerSecond is > 0) _fps = ffVideo.FramesPerSecond;
                            }
                        }
                        else
                        {
                            var w = el.TryGetProperty("demux-w", out var wProp) && wProp.TryGetInt32(out var pw) ? pw : 0;
                            var h = el.TryGetProperty("demux-h", out var hProp) && hProp.TryGetInt32(out var ph) ? ph : 0;
                            var fps = el.TryGetProperty("demux-fps", out var fpsProp) && fpsProp.TryGetDouble(out var pfps) ? (double?)pfps : null;
                            var bitrate = el.TryGetProperty("demux-bitrate", out var brProp) && brProp.TryGetUInt32(out var br) ? br : 0u;
                            var name = title ?? lang ?? "Język nieznany";

                            videos.Add(new PlaybackVideoTrack(
                                Id: id,
                                Name: name,
                                HasDetails: true,
                                Description: title,
                                Language: lang,
                                CodecDescription: codec ?? codecDesc,
                                Width: (uint)Math.Max(0, w),
                                Height: (uint)Math.Max(0, h),
                                FramesPerSecond: fps,
                                Bitrate: bitrate));
                            if (selected)
                            {
                                activeVid = id;
                                if (width <= 0 && w > 0) width = w;
                                if (height <= 0 && h > 0) height = h;
                                if (string.IsNullOrEmpty(videoFormat) && !string.IsNullOrEmpty(codec)) videoFormat = codec;
                                if (_fps is null && fps is > 0) _fps = fps;
                            }
                        }
                    }
                    else if (string.Equals(type, "sub", StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.Equals(codec, "eia_608", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(decoder, "cc_dec", StringComparison.OrdinalIgnoreCase) ||
                            (_ffmpegMetadata is not null && ffIndex is null))
                        {
                            continue;
                        }

                        var ffSub = MatchFfSubtitleStream(ffIndex, srcId, subs.Count);
                        if (ffSub is not null)
                        {
                            subBitmaps[id] = ffSub.IsBitmap;
                            var ffTitle = !string.IsNullOrWhiteSpace(ffSub.Title) ? ffSub.Title : null;
                            var ffName = ffTitle ?? ffSub.Language ?? $"Język nieznany #{subs.Count + 1}";
                            subs.Add(new PlaybackSubtitleTrack(
                                Id: id,
                                Name: ffName,
                                HasDetails: true,
                                Description: ffTitle,
                                Language: ffSub.Language));
                        }
                        else
                        {
                            var isBitmap = codec is not null &&
                                (codec.Contains("pgs", StringComparison.OrdinalIgnoreCase) ||
                                 codec.Contains("dvd_subtitle", StringComparison.OrdinalIgnoreCase) ||
                                 codec.Contains("dvb_subtitle", StringComparison.OrdinalIgnoreCase) ||
                                 codec.Contains("vobsub", StringComparison.OrdinalIgnoreCase));
                            subBitmaps[id] = isBitmap;
                            var name = title ?? lang ?? $"Język nieznany #{subs.Count + 1}";
                            subs.Add(new PlaybackSubtitleTrack(
                                Id: id,
                                Name: name,
                                HasDetails: true,
                                Description: title,
                                Language: lang));
                        }

                        if (selected) activeSid = id;
                    }
                }
            }
        }
        catch
        {
            // Zachowujemy częściowe lub puste listy ścieżek w przypadku błędu parsowania JSON.
        }

        _audioTracks = audios;
        _videoTracks = videos;
        _subtitleTracks = subs;
        _subtitleTrackIsBitmap = subBitmaps;
        _mpvAudioIdToFfIndex = audioIdToFf;
        _mpvVideoIdToFfIndex = videoIdToFf;
        _activeAudioTrackId = activeAid;
        _activeVideoTrackId = activeVid;
        _activeSubtitleTrackId = activeSid;
    }

    private FFmpegAudioStreamInfo? MatchFfAudioStream(int? ffIndex, int? srcId, int ordinal)
    {
        if (_ffmpegMetadata is null || _ffmpegMetadata.AudioStreams.Count == 0)
        {
            return null;
        }

        if (ffIndex is int idx)
        {
            var byIndex = _ffmpegMetadata.AudioStreams.FirstOrDefault(a => a.StreamIndex == idx);
            if (byIndex is not null) return byIndex;
        }

        if (srcId is > 0)
        {
            var byPid = _ffmpegMetadata.AudioStreams.FirstOrDefault(a => a.NativeId == srcId.Value);
            if (byPid is not null) return byPid;
        }

        return ordinal >= 0 && ordinal < _ffmpegMetadata.AudioStreams.Count
            ? _ffmpegMetadata.AudioStreams[ordinal]
            : null;
    }

    private FFmpegVideoStreamInfo? MatchFfVideoStream(int? ffIndex, int? srcId, int ordinal)
    {
        if (_ffmpegMetadata is null || _ffmpegMetadata.VideoStreams.Count == 0)
        {
            return null;
        }

        if (ffIndex is int idx)
        {
            var byIndex = _ffmpegMetadata.VideoStreams.FirstOrDefault(v => v.StreamIndex == idx);
            if (byIndex is not null) return byIndex;
        }

        if (srcId is > 0)
        {
            var byPid = _ffmpegMetadata.VideoStreams.FirstOrDefault(v => v.NativeId == srcId.Value);
            if (byPid is not null) return byPid;
        }

        return ordinal >= 0 && ordinal < _ffmpegMetadata.VideoStreams.Count
            ? _ffmpegMetadata.VideoStreams[ordinal]
            : null;
    }

    private FFmpegSubtitleStreamInfo? MatchFfSubtitleStream(int? ffIndex, int? srcId, int ordinal)
    {
        if (_ffmpegMetadata is null || _ffmpegMetadata.SubtitleStreams.Count == 0)
        {
            return null;
        }

        if (ffIndex is int idx)
        {
            var byIndex = _ffmpegMetadata.SubtitleStreams.FirstOrDefault(s => s.StreamIndex == idx);
            if (byIndex is not null) return byIndex;
        }

        if (srcId is > 0)
        {
            var byPid = _ffmpegMetadata.SubtitleStreams.FirstOrDefault(s => s.NativeId == srcId.Value);
            if (byPid is not null) return byPid;
        }

        return ordinal >= 0 && ordinal < _ffmpegMetadata.SubtitleStreams.Count
            ? _ffmpegMetadata.SubtitleStreams[ordinal]
            : null;
    }

    private void ParseChapterList()
    {
        var json = MpvNative.GetPropertyString(_mpv, "chapter-list");
        if (string.IsNullOrWhiteSpace(json))
        {
            _chapters = [];
            return;
        }

        var list = new List<PlaybackChapter>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                var idx = 0;
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    var title = el.TryGetProperty("title", out var tProp) && !string.IsNullOrWhiteSpace(tProp.GetString())
                        ? tProp.GetString()!
                        : $"Rozdział {idx + 1}";
                    var timeSec = el.TryGetProperty("time", out var timeProp) && timeProp.TryGetDouble(out var sec) ? sec : 0.0;
                    list.Add(new PlaybackChapter(idx, title, Math.Max(0, (long)Math.Round(timeSec * 1000.0))));
                    idx++;
                }
            }
        }
        catch
        {
        }

        _chapters = list;
    }

    internal static string? ResolveTrackLanguage(
        string? rawLanguage,
        int? streamPid,
        IReadOnlyDictionary<int, BluRayClipStreamInfo>? clipInfoStreams)
    {
        var clpiLang = streamPid is > 0 && clipInfoStreams is not null && clipInfoStreams.TryGetValue(streamPid.Value, out var clpi)
            ? clpi.LanguageCode
            : null;
        var effectiveCode = !string.IsNullOrWhiteSpace(clpiLang) && !string.Equals(clpiLang, "und", StringComparison.OrdinalIgnoreCase)
            ? clpiLang
            : rawLanguage;
        return FFmpegMediaMetadata.FormatMetadataLanguage(null, null, effectiveCode);
    }

    internal static string? ResolveEffectiveChannelLayout(string? demuxChannels, int channelCount)
    {
        if (!string.IsNullOrWhiteSpace(demuxChannels) &&
            !demuxChannels.StartsWith("unknown", StringComparison.OrdinalIgnoreCase))
        {
            var normalized = MediaCodecDisplay.EffectiveLayout(demuxChannels);
            if (!string.IsNullOrWhiteSpace(normalized))
            {
                return demuxChannels;
            }
        }

        return channelCount switch
        {
            1 => "mono",
            2 => "stereo",
            3 => "2.1",
            4 => "4.0",
            5 => "5.0",
            6 => "5.1",
            7 => "6.1",
            8 => "7.1",
            _ => null
        };
    }

    internal static AudioCodecVariant DetectAudioCodecVariant(
        string? codec,
        string? profile,
        string? codecDesc,
        string? title = null)
    {
        _ = title;
        var combined = $"{codec} {profile} {codecDesc}";
        if (combined.Contains("Atmos", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("JOC", StringComparison.OrdinalIgnoreCase))
        {
            return AudioCodecVariant.Atmos;
        }

        if (combined.Contains("DTS:X", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("DTS-X", StringComparison.OrdinalIgnoreCase))
        {
            return AudioCodecVariant.DtsX;
        }

        if (combined.Contains("DTS-HD MA", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("DTS-HD Master", StringComparison.OrdinalIgnoreCase))
        {
            return AudioCodecVariant.DtsHdMa;
        }

        if (combined.Contains("DTS-HD HRA", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("DTS-HD High", StringComparison.OrdinalIgnoreCase))
        {
            return AudioCodecVariant.DtsHdHra;
        }

        if (combined.Contains("DTS Express", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("LBR", StringComparison.OrdinalIgnoreCase))
        {
            return AudioCodecVariant.DtsExpress;
        }

        return AudioCodecVariant.None;
    }

    private void ApplyVolume()
    {
        if (!_mpvInitialized || _mpv == IntPtr.Zero)
        {
            return;
        }

        if (_volumePercent <= 0)
        {
            MpvNative.SetPropertyFlag(_mpv, "mute", true);
            MpvNative.SetPropertyDouble(_mpv, "volume", 0);
            return;
        }

        MpvNative.SetPropertyFlag(_mpv, "mute", false);
        // libmpv natywnie stosuje krzywą sześcienną dla właściwości 'volume' (0..100),
        // dlatego przekazujemy wartość procentową suwaka 1:1 bez podwójnego potęgowania.
        MpvNative.SetPropertyDouble(_mpv, "volume", _volumePercent);
    }

    private void NotifyPlaybackEnded()
    {
        var sessionId = SessionId;
        PostToDispatcher(() =>
        {
            if (!_disposed && sessionId != 0 && sessionId == SessionId && _state == PlaybackState.Ended)
            {
                PlaybackEnded?.Invoke(this, new PlaybackEndedEventArgs(sessionId));
            }
        });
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
            if (Thread.CurrentThread == _eventThread)
            {
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    if (!_disposed)
                    {
                        action();
                    }
                });
            }
            else
            {
                action();
            }
            return;
        }

        if (_dispatcher is { IsDisposed: false, IsHandleCreated: true })
        {
            try
            {
                _dispatcher.BeginInvoke(action);
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}
