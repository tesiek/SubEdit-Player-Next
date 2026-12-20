using System;
using System.Collections.Generic;
using SubEdit.Player.Core.Playback;
using SubEdit.Player.WinForms;
using SubEdit.Player.WinForms.Playback;
using Xunit;

namespace SubEdit.Player.Tests.Playback;

/// <summary>
/// Unit tests for F04 - Unification of FAST vs PRECISE semantics for absolute seek operations:
/// - Ctrl+K ("Przejdź do czasu filmu")
/// - Boundary Home (target 0) / End (non-M2TS vs M2TS)
/// - Chapter seek (standard vs EOF normalized fallback)
/// EOF transport behavior is covered against both real engines in PlaybackEofIntegrationTests.
/// </summary>
public class AbsoluteSeekPreciseRoutingTests
{
    private const long MediaLength = 120_000; // 2 minutes (120,000 ms)

    private sealed class MockPlaybackEngine : IPlaybackEngine
    {
        public bool IsMediaOpen { get; set; } = true;
        public long SessionId { get; set; } = 1;
        public PlaybackState State { get; set; } = PlaybackState.Playing;
        public long PositionMilliseconds { get; set; } = 50_000;
        public long DurationMilliseconds { get; set; } = MediaLength;
        public double? MediaFramesPerSecond => 25.0;
        public PlaybackMediaInfo? MediaInfo => null;
        public VideoFileProperties? GetVideoFileProperties() => null;
        public IReadOnlyList<PlaybackAudioTrack> AudioTracks => Array.Empty<PlaybackAudioTrack>();
        public int? ActiveAudioTrackId => null;
        public IReadOnlyList<PlaybackVideoTrack> VideoTracks => Array.Empty<PlaybackVideoTrack>();
        public int? ActiveVideoTrackId => null;
        public IReadOnlyList<PlaybackSubtitleTrack> EmbeddedSubtitleTracks => Array.Empty<PlaybackSubtitleTrack>();
        public int? ActiveEmbeddedSubtitleTrackId => null;
        public bool AreTracksReady => true;
        public IReadOnlyList<PlaybackChapter> Chapters { get; set; } = Array.Empty<PlaybackChapter>();
        public int? ActiveChapterIndex => null;
        public int VolumePercent { get; set; } = 100;
        public double Speed { get; set; } = 1.0;

        public readonly List<(string Method, long Position, bool? Forward)> SeekLog = new();

        public event EventHandler? StateChanged { add { } remove { } }
        public event EventHandler<PlaybackEndedEventArgs>? PlaybackEnded { add { } remove { } }
        public event EventHandler? MediaInfoChanged { add { } remove { } }
        public event EventHandler? TracksReady { add { } remove { } }

        public void Open(string mediaPath) { }
        public void Close() { }
        public void Play() { State = PlaybackState.Playing; }
        public void Pause() { State = PlaybackState.Paused; }
        public void Stop() { State = PlaybackState.Stopped; }

        public void Seek(long positionMilliseconds, bool forward = false)
        {
            SeekLog.Add(("Seek", positionMilliseconds, forward));
            PositionMilliseconds = positionMilliseconds;
        }

        public void SeekToEnd(long safePositionMilliseconds)
        {
            SeekPrecise(safePositionMilliseconds);
            State = PlaybackState.Ended;
        }

        public void SeekPrecise(long positionMilliseconds)
        {
            SeekLog.Add(("SeekPrecise", positionMilliseconds, null));
            PositionMilliseconds = positionMilliseconds;
        }

        public void StepFrameForward() { }
        public void StepFrameBackward() { }
        public bool SelectAudioTrack(int trackId) => true;
        public bool SelectVideoTrack(int trackId) => true;
        public bool SelectEmbeddedSubtitleTrack(int? trackId) => true;

        public void SelectChapter(int chapterIndex)
        {
            if (chapterIndex >= 0 && chapterIndex < Chapters.Count)
            {
                SeekPrecise(Chapters[chapterIndex].PositionMilliseconds);
            }
        }

        public void Dispose() { }
    }

    // Simulated Form1 seek harness reflecting exact Form1 seek mechanics
    private sealed class SimulatedForm1SeekHarness
    {
        public readonly MockPlaybackEngine Playback = new();
        public string? CurrentVideoPath;
        public long LastKnownMediaLengthMilliseconds = MediaLength;
        public long StoppedSeekPosition;
        public bool IsStopped;

        public void SeekToPosition(long targetPosition, long length, bool forward = false, bool precise = false)
        {
            if (Form1.IsUnsafeManualSeekNearEnd(CurrentVideoPath, targetPosition, length))
            {
                return;
            }

            targetPosition = Form1.NormalizeManualSeekTarget(CurrentVideoPath, targetPosition, length);
            targetPosition = Math.Clamp(targetPosition, 0, length);

            if (IsStopped && Playback.IsMediaOpen)
            {
                StoppedSeekPosition = targetPosition;
                if (precise)
                {
                    Playback.SeekPrecise(targetPosition);
                }
                else
                {
                    Playback.Seek(targetPosition, forward);
                }
                return;
            }

            if (precise)
            {
                Playback.SeekPrecise(targetPosition);
            }
            else
            {
                Playback.Seek(targetPosition, forward);
            }
        }

        public void SeekToStart()
        {
            var length = Math.Max(Playback.DurationMilliseconds, LastKnownMediaLengthMilliseconds);
            SeekToPosition(0, length, precise: true);
        }

        public void SeekToChapter(int chapterIndex, long chapterPosition)
        {
            var length = Math.Max(Playback.DurationMilliseconds, LastKnownMediaLengthMilliseconds);
            if (Form1.IsUnsafeManualSeekNearEnd(CurrentVideoPath, chapterPosition, length))
            {
                return;
            }

            var targetPosition = Form1.NormalizeManualSeekTarget(CurrentVideoPath, chapterPosition, length);
            if (targetPosition != chapterPosition)
            {
                SeekToPosition(targetPosition, length, precise: true);
                return;
            }

            if (IsStopped && Playback.IsMediaOpen)
            {
                StoppedSeekPosition = targetPosition;
                Playback.SelectChapter(chapterIndex);
            }
            else
            {
                Playback.SelectChapter(chapterIndex);
            }
        }

        public void ExecuteGoToVideoPosition(double targetSeconds)
        {
            var length = Math.Max(Playback.DurationMilliseconds, LastKnownMediaLengthMilliseconds);
            if (length <= 0) return;

            var targetPosition = targetSeconds >= long.MaxValue / 1000d
                ? length
                : Math.Clamp((long)Math.Round(targetSeconds * 1000d), 0, length);

            if (Form1.IsUnsafeManualSeekNearEnd(CurrentVideoPath, targetPosition, length))
            {
                return;
            }

            targetPosition = Form1.NormalizeManualSeekTarget(CurrentVideoPath, targetPosition, length);
            SeekToPosition(targetPosition, length, precise: true);
        }


    }

    [Fact]
    public void F04_CtrlK_ValidTargetBelowDuration_RoutesAsPrecise()
    {
        var harness = new SimulatedForm1SeekHarness
        {
            CurrentVideoPath = "movie.mp4"
        };

        harness.ExecuteGoToVideoPosition(45.5); // 45,500 ms

        Assert.Single(harness.Playback.SeekLog);
        var entry = harness.Playback.SeekLog[0];
        Assert.Equal("SeekPrecise", entry.Method);
        Assert.Equal(45_500, entry.Position);
    }

    [Fact]
    public void F04_CtrlK_TargetNearEof_M2ts_BlockedByOneSecondGuard_NoSeekDispatched()
    {
        var harness = new SimulatedForm1SeekHarness
        {
            CurrentVideoPath = "disc.m2ts"
        };

        // 119.5s is within the 1-second guard (>= 119,000ms for 120,000ms media)
        harness.ExecuteGoToVideoPosition(119.5);

        Assert.Empty(harness.Playback.SeekLog);
    }

    [Fact]
    public void F04_BoundaryHome_RoutesTargetZero_AsPrecise()
    {
        var harness = new SimulatedForm1SeekHarness
        {
            CurrentVideoPath = "movie.mp4"
        };

        harness.SeekToStart();

        Assert.Single(harness.Playback.SeekLog);
        var entry = harness.Playback.SeekLog[0];
        Assert.Equal("SeekPrecise", entry.Method);
        Assert.Equal(0, entry.Position);
    }

    [Fact]
    public void F04_BoundaryHome_InStoppedState_RoutesTargetZero_AsPrecise_AndUpdatesStoppedPosition()
    {
        var harness = new SimulatedForm1SeekHarness
        {
            CurrentVideoPath = "movie.mp4",
            IsStopped = true
        };

        harness.SeekToStart();

        Assert.Single(harness.Playback.SeekLog);
        var entry = harness.Playback.SeekLog[0];
        Assert.Equal("SeekPrecise", entry.Method);
        Assert.Equal(0, entry.Position);
        Assert.Equal(0, harness.StoppedSeekPosition);
    }

    [Fact]
    public void F04_ChapterSeek_StandardPosition_RoutesAsPrecise()
    {
        var harness = new SimulatedForm1SeekHarness
        {
            CurrentVideoPath = "movie.mkv"
        };
        harness.Playback.Chapters = new[]
        {
            new PlaybackChapter(0, "Intro", 0),
            new PlaybackChapter(1, "Act 1", 30_000),
            new PlaybackChapter(2, "Act 2", 60_000),
        };

        harness.SeekToChapter(1, 30_000);

        Assert.Single(harness.Playback.SeekLog);
        var entry = harness.Playback.SeekLog[0];
        Assert.Equal("SeekPrecise", entry.Method);
        Assert.Equal(30_000, entry.Position);
    }

    [Fact]
    public void F04_ChapterSeek_TargetNearEof_M2ts_BlockedByOneSecondGuard()
    {
        var harness = new SimulatedForm1SeekHarness
        {
            CurrentVideoPath = "movie.m2ts"
        };
        harness.Playback.Chapters = new[]
        {
            new PlaybackChapter(0, "Intro", 0),
            new PlaybackChapter(1, "Credits", 119_500), // within 1s guard on .m2ts
        };

        harness.SeekToChapter(1, 119_500);

        Assert.Empty(harness.Playback.SeekLog);
    }

    [Fact]
    public void F04_SeekBarInteraction_DragPreviewIsFast_ReleaseAndClickArePrecise()
    {
        var harness = new SimulatedForm1SeekHarness
        {
            CurrentVideoPath = "movie.mp4"
        };

        // Drag preview (e.g. PreviewSeekRequested) passes precise: false
        harness.SeekToPosition(50_000, MediaLength, forward: false, precise: false);
        Assert.Single(harness.Playback.SeekLog);
        Assert.Equal("Seek", harness.Playback.SeekLog[0].Method);
        Assert.Equal(50_000, harness.Playback.SeekLog[0].Position);

        // The initial press and final drag commit use the same PRECISE handler.
        harness.SeekToPosition(50_000, MediaLength, forward: false, precise: true);
        Assert.Equal(2, harness.Playback.SeekLog.Count);
        Assert.Equal("SeekPrecise", harness.Playback.SeekLog[1].Method);
        Assert.Equal(50_000, harness.Playback.SeekLog[1].Position);
    }
}
