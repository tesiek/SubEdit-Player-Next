using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using SubEdit.Player.Core.Configuration;
using SubEdit.Player.Core.Playback;
using SubEdit.Player.WinForms;
using SubEdit.Player.WinForms.Controls;
using SubEdit.Player.WinForms.Playback;
using SubEdit.Player.WinForms.Playback.MPV;
using Xunit;

namespace SubEdit.Player.Tests.Playback;

[Collection("Window title UI")]
public sealed class PlaybackEofIntegrationTests
{
    private const BindingFlags InstancePrivate = BindingFlags.Instance | BindingFlags.NonPublic;

    [Theory]
    [InlineData(VideoEngineKind.Flyleaf, "natural")]
    [InlineData(VideoEngineKind.Mpv, "natural")]
    [InlineData(VideoEngineKind.Flyleaf, "playing")]
    [InlineData(VideoEngineKind.Mpv, "playing")]
    [InlineData(VideoEngineKind.Flyleaf, "paused")]
    [InlineData(VideoEngineKind.Mpv, "paused")]
    [InlineData(VideoEngineKind.Flyleaf, "short-video")]
    [InlineData(VideoEngineKind.Flyleaf, "boundary")]
    [InlineData(VideoEngineKind.Mpv, "boundary")]
    [InlineData(VideoEngineKind.Flyleaf, "loop")]
    [InlineData(VideoEngineKind.Mpv, "loop")]
    public void EndOfFilm_UsesTheRealTransportAndRejectsContinuedForwardSeek(VideoEngineKind kind, string scenario) =>
        MpvEngineIntegrationTests.RunOnPersistentSta(() =>
        {
            // Flyleaf needs its full FFmpeg profile even if an earlier test exercised mpv first.
            FlyleafBootstrap.EnsureInitialized();
            var directory = Directory.CreateTempSubdirectory("subedit-eof-test-");
            try
            {
                var settings = new AppSettings();
                settings.Playback.VideoEngine = kind;
                settings.Playback.VideoDecodingMode = VideoDecodingMode.Software;
                settings.Playback.UserSeekBackwardSeconds = 1;
                settings.Volume = 0;
                using var form = new Form1(settings, new PortableSettingsStore(directory.FullName),
                    SubEdit.Player.WinForms.Program.CreateEngineFactory(settings));
                form.Show();
                Field<SplitContainer>(form, "_splitContainer").Panel2Collapsed = true;
                var engine = Field<IPlaybackEngine>(form, "_playback");
                var slider = Field<ChapterSeekBar>(form, "_seekSlider");
                var queue = Field<RelativeSeekQueue>(form, "_relativeSeekQueue");
                OpenFixture(form, engine, scenario == "short-video" ? "eof-short-video.mp4" : "multiline-italics.mkv");
                var duration = engine.DurationMilliseconds;
                Assert.True(duration > 1_000);

                if (scenario == "loop")
                {
                    Call(form, "ToggleLoopPlaybackFromShortcut");
                }
                else if (scenario == "paused")
                {
                    Call(form, "TogglePlayback");
                    Assert.Equal(PlaybackState.Paused, engine.State);
                }

                var endCount = 0;
                engine.PlaybackEnded += (_, _) => endCount++;
                if (scenario == "boundary")
                {
                    Key(form, Keys.End, repeated: false);
                }
                else if (scenario != "natural")
                {
                    Forward(form, repeated: false);
                    Forward(form, repeated: true);
                }

                if (scenario == "loop")
                {
                    Until(() => endCount == 1 && engine.State == PlaybackState.Playing &&
                        engine.PositionMilliseconds < duration / 2, "Loop restarts from the beginning");
                    for (int i = 0; i < 4; i++)
                    {
                        Forward(form, repeated: true);
                        PumpFor(35);
                        Assert.Null(queue.QueuedTargetPosition);
                        Assert.Equal(PlaybackState.Playing, engine.State);
                        Assert.InRange(engine.PositionMilliseconds, 0, duration / 2);
                    }

                    Forward(form, repeated: false);
                    Until(() => endCount == 2 && engine.State == PlaybackState.Playing,
                        "A fresh press after EOF can seek again");
                    Call(form, "StopPlayback");
                    Assert.Equal(PlaybackState.Stopped, engine.State);
                    Assert.Equal(0, engine.PositionMilliseconds);
                    Assert.Equal(slider.Minimum, slider.Value);
                    return;
                }

                Until(() => engine.State == PlaybackState.Ended && slider.Value == slider.Maximum,
                    $"Confirmed EOF and final slider position. Engine={kind}, scenario={scenario}");
                var overlay = Field<VideoOverlayForm>(form, "_videoOverlay");
                Until(() => overlay.OsdText == Form1.FormatTimeCounterText(settings.TimeDisplayMode, duration, duration),
                    "Counter displays total duration at EOF");
                var endPosition = engine.PositionMilliseconds;
                if (scenario == "short-video")
                {
                    Assert.InRange(duration, 3_900, 4_100);
                    Assert.InRange(endPosition, 2_650, 2_800);
                }
                else
                {
                    Assert.InRange(endPosition, duration - 350, duration);
                }
                for (int i = 0; i < 4; i++)
                {
                    Forward(form, repeated: i != 0 || scenario != "natural");
                    PumpFor(35);
                    Assert.Null(queue.QueuedTargetPosition);
                    Assert.Equal(PlaybackState.Ended, engine.State);
                    Assert.Equal(slider.Maximum, slider.Value);
                }
                Assert.Equal(endPosition, engine.PositionMilliseconds);

                Call(form, "TogglePlayback");
                Until(() => engine.State == PlaybackState.Playing &&
                    engine.PositionMilliseconds < duration / 2, "PLAY after EOF restarts from the beginning");
                if (scenario != "boundary")
                {
                    Forward(form, repeated: true);
                    PumpFor(35);
                    Assert.Null(queue.QueuedTargetPosition);
                    Assert.Equal(PlaybackState.Playing, engine.State);
                }

                slider.SimulateMouseDown(slider.Width - 1, slider.Height / 2);
                Until(() => engine.State == PlaybackState.Ended && slider.Value == slider.Maximum,
                    "Seekbar press reaches EOF before releasing the button");
                slider.SimulateMouseUp(slider.Width - 1, slider.Height / 2);
                Key(form, Keys.Alt | Keys.Left, repeated: false);
                Until(() => engine.State == PlaybackState.Paused && engine.PositionMilliseconds < duration - 500 &&
                    slider.Value < slider.Maximum, "Successful backward seek leaves EOF");
                var resumePosition = engine.PositionMilliseconds;
                Call(form, "TogglePlayback");
                Until(() => engine.State == PlaybackState.Playing && engine.PositionMilliseconds > resumePosition,
                    "PLAY after backward seek resumes from the selected position");

                Call(form, "StopPlayback");
                Assert.Equal(PlaybackState.Stopped, engine.State);
                Assert.Equal(0, engine.PositionMilliseconds);
                Assert.Equal(slider.Minimum, slider.Value);

                if (scenario == "natural")
                {
                    var previousSession = engine.SessionId;
                    Call(form, "CloseVideoFile");
                    Assert.False(engine.IsMediaOpen);
                    Assert.Equal(0, engine.SessionId);
                    OpenFixture(form, engine);
                    Assert.NotEqual(previousSession, engine.SessionId);
                    Assert.InRange(engine.PositionMilliseconds, 0, duration / 2);
                }
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        });

    [Theory]
    [InlineData(VideoEngineKind.Flyleaf, MpvOsdOverlayMode.WinFormsLayered)]
    [InlineData(VideoEngineKind.Mpv, MpvOsdOverlayMode.WinFormsLayered)]
    [InlineData(VideoEngineKind.Mpv, MpvOsdOverlayMode.NativeGpu)]
    public void SeekHover_FollowsThePointerInWindowAndProductionFullscreen(VideoEngineKind kind, MpvOsdOverlayMode mode) =>
        MpvEngineIntegrationTests.RunOnPersistentSta(() =>
        {
            FlyleafBootstrap.EnsureInitialized();
            var directory = Directory.CreateTempSubdirectory("subedit-seek-hover-");
            try
            {
                var settings = new AppSettings();
                settings.Playback.VideoEngine = kind;
                settings.Playback.VideoDecodingMode = VideoDecodingMode.Software;
                settings.Volume = 0;
                using var form = new Form1(settings, new PortableSettingsStore(directory.FullName),
                    SubEdit.Player.WinForms.Program.CreateEngineFactory(settings));
                form.Show();
                var engine = Field<IPlaybackEngine>(form, "_playback");
                var slider = Field<ChapterSeekBar>(form, "_seekSlider");
                var video = Field<Panel>(form, "_videoPanel");
                var transport = Field<Panel>(form, "_fullScreenControlsPanel");
                var overlay = Field<VideoOverlayForm>(form, "_videoOverlay");
                settings.Playback.MpvOsdOverlayMode = mode;
                OpenFixture(form, engine);
                Until(() => slider.DurationMilliseconds > 1000, "Seekbar has duration after media open");

                var cardField = typeof(ChapterSeekBar).GetField("_hoverCard", InstancePrivate)!;
                slider.SimulateMouseMove(slider.Width - 9, slider.Height / 2);
                Assert.Null(cardField.GetValue(slider));
                slider.ShowHoverPreview = true;
                var focused = form.ActiveControl;
                slider.SimulateMouseMove(9, slider.Height / 2);
                var card = Assert.IsType<SeekBarHoverCard>(cardField.GetValue(slider));
                var caption = typeof(SeekBarHoverCard).GetField("_caption", InstancePrivate)!;
                Assert.Equal("00:00:00", caption.GetValue(card));
                Assert.True(card.Visible);
                Assert.Same(focused, form.ActiveControl);
                Assert.True(card.Bottom < slider.PointToScreen(Point.Empty).Y, $"Windowed card {card.Bounds}; slider {slider.PointToScreen(Point.Empty)}");

                var session = engine.SessionId;
                var position = engine.PositionMilliseconds;
                slider.SimulateMouseMove(slider.Width - 9, slider.Height / 2);
                Assert.Equal(SeekBarHoverCard.FormatCaption(slider.DurationMilliseconds, slider.HoverChapters), caption.GetValue(card));
                Assert.True(card.Left > slider.PointToScreen(Point.Empty).X, $"Right hover: card {card.Bounds}; slider {slider.PointToScreen(Point.Empty)}");
                CheckOverlayOrder("window");
                Assert.Equal(session, engine.SessionId);
                Assert.InRange(engine.PositionMilliseconds - position, -100, 350);
                Assert.Equal(PlaybackState.Playing, engine.State);
                Assert.False(slider.IsInteracting);
                Assert.False(slider.Capture);
                var hitTest = Message.Create(card.Handle, 0x0084, IntPtr.Zero, IntPtr.Zero);
                object?[] arguments = [hitTest];
                typeof(SeekBarHoverCard).GetMethod("WndProc", InstancePrivate)!.Invoke(card, arguments);
                Assert.Equal(new IntPtr(-1), ((Message)arguments[0]!).Result);
                typeof(ChapterSeekBar).GetMethod("OnMouseLeave", InstancePrivate)!.Invoke(slider, [EventArgs.Empty]);
                Assert.False(card.Visible);

                Call(form, "TogglePlayback");
                Assert.Equal(PlaybackState.Paused, engine.State);
                Call(form, "ToggleFullScreen");
                Field<System.Windows.Forms.Timer>(form, "_fullScreenControlsTimer").Stop();
                Assert.Same(transport, slider.Parent);
                Call(form, "UpdateFullScreenControlsAt", video.PointToScreen(new Point(video.Width / 2, 5)));
                Assert.True(transport.Visible, $"Fullscreen transport not shown; video {video.ClientRectangle}");
                slider.SimulateMouseMove(slider.Width / 2, slider.Height / 2);
                Assert.True(card.Visible);
                Assert.True(card.Top >= transport.RectangleToScreen(transport.ClientRectangle).Bottom, $"Fullscreen card {card.Bounds}; panel {transport.RectangleToScreen(transport.ClientRectangle)}");
                Assert.Equal(PlaybackState.Paused, engine.State);
                Call(form, "TogglePlayback");
                Assert.Equal(PlaybackState.Playing, engine.State);
                slider.SimulateMouseMove(slider.Width / 3, slider.Height / 2);
                Assert.True(card.Visible, "Hover card is visible during fullscreen playback");
                CheckOverlayOrder("fullscreen");

                Call(form, "UpdateFullScreenControlsAt", video.PointToScreen(new Point(video.Width / 2, video.Height / 2)));
                Assert.False(transport.Visible);
                Assert.False(card.Visible, "Auto-hide also hides the owned hover card");
                Call(form, "UpdateFullScreenControlsAt", video.PointToScreen(new Point(video.Width / 2, 5)));
                slider.SimulateMouseMove(slider.Width / 2, slider.Height / 2);
                Assert.True(card.Visible);
                Call(form, "ToggleFullScreen");
                Assert.False(card.Visible);
                PumpFor(100); // Deliver the queued RestoreWindowActivation before the next hover.
                Call(form, "TogglePlayback");
                Assert.Equal(PlaybackState.Paused, engine.State);

                slider.SimulateMouseMove(slider.Width / 2, slider.Height / 2);
                Assert.True(card.Visible, "Windowed hover also works while paused");
                if (mode == MpvOsdOverlayMode.WinFormsLayered)
                {
                    Assert.True(overlay.Visible);
                    Assert.True(IsAbove(card.Handle, overlay.Handle), "First hover after leaving fullscreen");
                }
                // Reopen while activation restoration is queued, then check the final order.
                Call(form, "ToggleFullScreen");
                Field<System.Windows.Forms.Timer>(form, "_fullScreenControlsTimer").Stop();
                Call(form, "ToggleFullScreen");
                slider.SimulateMouseMove(slider.Width / 2, slider.Height / 2);
                PumpFor(100);
                slider.SimulateMouseMove(slider.Width / 2, slider.Height / 2);
                Assert.True(card.Visible);
                if (mode == MpvOsdOverlayMode.WinFormsLayered)
                {
                    Assert.True(overlay.Visible);
                    Assert.True(IsAbove(card.Handle, overlay.Handle), "Repeated fullscreen exit and queued activation");
                }

                slider.ShowHoverPreview = false;
                Assert.False(card.Visible, "Disabling the setting immediately hides the preview");
                slider.SimulateMouseMove(slider.Width / 2, slider.Height / 2);
                Assert.False(card.Visible);
                slider.ShowHoverPreview = true;
                slider.SimulateMouseMove(slider.Width / 2, slider.Height / 2);
                Assert.True(card.Visible);
                Call(form, "OnApplicationDeactivated", form, EventArgs.Empty);
                Assert.False(card.Visible);
                slider.SimulateMouseMove(slider.Width / 2, slider.Height / 2);
                Assert.True(card.Visible);
                Call(form, "CloseVideoFile");
                Assert.False(card.Visible);
                slider.SimulateMouseMove(slider.Width / 2, slider.Height / 2);
                Assert.False(card.Visible);

                void CheckOverlayOrder(string layout)
                {
                    Assert.Same(form, card.Owner);
                    Assert.False(card.TopMost);
                    Assert.True(IsAbove(card.Handle, form.Handle), layout);
                    var active = form.ActiveControl;
                    var bounds = card.Bounds;
                    overlay.Hide();
                    overlay.OsdText = "OSD do próby kolejności okien";
                    Call(form, "UpdateOverlayVisibility");
                    if (mode == MpvOsdOverlayMode.NativeGpu)
                    {
                        Assert.False(overlay.Visible);
                        var host = Field<IVideoHost>(form, "_videoHost").HostControl;
                        Assert.Same(form, host.FindForm());
                    }
                    else
                    {
                        Assert.True(overlay.Visible);
                        Assert.True(card.Bounds.IntersectsWith(overlay.Bounds), layout);
                        Assert.True(IsAbove(card.Handle, overlay.Handle), $"{layout}: overlay shown while hovering");
                    }

                    Call(form, "SyncVideoOverlay");
                    Call(form, "SyncVideoOverlay");
                    if (overlay.Visible)
                        Assert.True(IsAbove(card.Handle, overlay.Handle), $"{layout}: overlay synchronized while hovering");
                    Assert.True(card.Visible);
                    Assert.Equal(bounds, card.Bounds);
                    Assert.Same(active, form.ActiveControl);
                }
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        });

    [Fact]
    public void SeekHover_ChapterBoundariesLongTimesAndScreenEdgesAreHandled()
    {
        PlaybackChapter[] chapters = [new(1, "Drugi", 3800), new(0, "Pierwszy", 1500), new(2, null, 4100)];
        Assert.Equal("00:00:01", SeekBarHoverCard.FormatCaption(1499, chapters));
        Assert.Equal("00:00:01  ·  Pierwszy", SeekBarHoverCard.FormatCaption(1500, chapters));
        Assert.Equal("00:00:03  ·  Drugi", SeekBarHoverCard.FormatCaption(3800, chapters));
        Assert.Equal("00:00:04", SeekBarHoverCard.FormatCaption(4100, chapters));
        Assert.Equal("25:00:01", SeekBarHoverCard.FormatCaption(90001000, []));

        var area = new Rectangle(-900, 0, 900, 700);
        Assert.Equal(new Rectangle(-900, 268, 150, 26),
            SeekBarHoverCard.Place(new Size(150, 26), -895, 300, 322, area, 6));
        Assert.Equal(new Rectangle(-150, 76, 150, 26),
            SeekBarHoverCard.Place(new Size(150, 26), -4, 5, 70, area, 6));
    }

    [Fact]
    public void SeekHover_CardScalesItsTextAndPaddingWithDpi() =>
        MpvEngineIntegrationTests.RunOnPersistentSta(() =>
        {
            using var owner = new Form();
            owner.Show();
            using var card = new SeekBarHoverCard();
            var area = owner.RectangleToScreen(owner.ClientRectangle);
            var x = area.Left + area.Width / 2;
            var above = area.Top + area.Height / 2;
            var caption = "00:21:34  ·  Rozdział & 3";
            card.UpdatePreview(owner, caption, x, above, above + 22, area, 96);
            var at96 = card.Size;
            card.UpdatePreview(owner, caption, x, above, above + 22, area, 144);
            Assert.True(card.Width > at96.Width && card.Height > at96.Height);
            Assert.True(area.Contains(card.Bounds));
            Assert.Equal(6, above - card.Bottom);
        });

    [Theory]
    [InlineData(VideoEngineKind.Flyleaf, false)]
    [InlineData(VideoEngineKind.Flyleaf, true)]
    [InlineData(VideoEngineKind.Mpv, false)]
    public void CloseAndReopen_PreservesOverlayAndHostLifecycle(VideoEngineKind kind, bool fullscreen) =>
        MpvEngineIntegrationTests.RunOnPersistentSta(() =>
        {
            var directory = Directory.CreateTempSubdirectory("subedit-close-reopen-");
            try
            {
                var settings = new AppSettings();
                settings.Window.EditorVisible = false;
                settings.TimeDisplayMode = TimeDisplayMode.Elapsed;
                settings.Playback.VideoEngine = kind;
                settings.Playback.MpvOsdOverlayMode = MpvOsdOverlayMode.WinFormsLayered;
                settings.Playback.VideoDecodingMode = VideoDecodingMode.Software;
                settings.Volume = 0;
                using var form = new Form1(settings, new PortableSettingsStore(directory.FullName),
                    SubEdit.Player.WinForms.Program.CreateEngineFactory(settings));
                form.Show();
                var engine = Field<IPlaybackEngine>(form, "_playback");
                var overlay = Field<VideoOverlayForm>(form, "_videoOverlay");
                var host = Field<IVideoHost>(form, "_videoHost").HostControl;
                var panel = Field<Panel>(form, "_videoPanel");

                OpenFixture(form, engine);
                if (fullscreen) Call(form, "ToggleFullScreen");
                OpenFixture(form, engine, "eof-short-video.mp4");
                Assert.True(host.Visible);
                var hiddenBeforeClose = false;
                host.VisibleChanged += (_, _) => hiddenBeforeClose |= !host.Visible && engine.IsMediaOpen;

                Call(form, "CloseVideoFile");
                Assert.False(engine.IsMediaOpen);
                Assert.Equal(kind == VideoEngineKind.Flyleaf, hiddenBeforeClose);
                Assert.Equal(kind != VideoEngineKind.Flyleaf, host.Visible);
                Assert.True(panel.Visible);
                Assert.Equal(fullscreen, Field<bool>(form, "_isFullScreen"));
                Assert.True(overlay.Visible);
                Assert.Equal("Plik wideo zamknięty", overlay.PlaybackText);
                Until(() => overlay.OsdText == Form1.FormatTimeCounterText(TimeDisplayMode.Elapsed, 0, 0),
                    "Elapsed counter after closing media");

                foreach (var mode in new[] { TimeDisplayMode.Remaining, TimeDisplayMode.Hidden, TimeDisplayMode.Elapsed })
                {
                    Key(form, Keys.T, repeated: false);
                    Assert.Equal(mode, settings.TimeDisplayMode);
                    Assert.Equal(Form1.FormatTimeCounterText(mode, 0, 0), overlay.OsdText);
                    if (mode != TimeDisplayMode.Hidden) Assert.True(overlay.Visible);
                }

                var missing = Path.Combine(directory.FullName, "missing.mkv");
                var failed = (Task<bool>)Call(form, "LoadVideoFile", missing, null, null)!;
                Until(() => failed.IsCompleted, "Failed open");
                Assert.False(failed.GetAwaiter().GetResult());
                Assert.Equal(kind != VideoEngineKind.Flyleaf, host.Visible);

                OpenFixture(form, engine);
                Assert.True(host.Visible);
                Assert.Equal(fullscreen, Field<bool>(form, "_isFullScreen"));
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        });

    [Theory]
    [InlineData(VideoEngineKind.Flyleaf, false, false)]
    [InlineData(VideoEngineKind.Mpv, false, false)]
    [InlineData(VideoEngineKind.Flyleaf, true, false)]
    [InlineData(VideoEngineKind.Mpv, true, false)]
    [InlineData(VideoEngineKind.Flyleaf, false, true)]
    [InlineData(VideoEngineKind.Mpv, false, true)]
    [InlineData(VideoEngineKind.Flyleaf, true, true)]
    [InlineData(VideoEngineKind.Mpv, true, true)]
    public void SeekbarPress_SeeksWhileHeld_AndRapidDragSettlesAtRelease(
        VideoEngineKind kind, bool paused, bool drag) =>
        MpvEngineIntegrationTests.RunOnPersistentSta(() =>
        {
            FlyleafBootstrap.EnsureInitialized();
            var directory = Directory.CreateTempSubdirectory("subedit-seek-press-");
            try
            {
                var settings = new AppSettings();
                settings.Window.EditorVisible = false;
                settings.Playback.VideoEngine = kind;
                settings.Playback.PauseWhileDraggingSeekBar = !drag;
                settings.Playback.VideoDecodingMode = VideoDecodingMode.Software;
                settings.Volume = 0;
                using var form = new Form1(settings, new PortableSettingsStore(directory.FullName),
                    SubEdit.Player.WinForms.Program.CreateEngineFactory(settings));
                form.Show();
                var engine = Field<IPlaybackEngine>(form, "_playback");
                var slider = Field<ChapterSeekBar>(form, "_seekSlider");
                OpenFixture(form, engine, "eof-short-video.mp4");
                if (paused)
                {
                    Call(form, "TogglePlayback");
                    Call(form, "ToggleFullScreen");
                }

                var expectedState = paused ? PlaybackState.Paused : PlaybackState.Playing;
                Assert.Equal(expectedState, engine.State);
                Until(() => slider.DurationMilliseconds > 3000 && slider.Width > 100, "Seekbar layout and duration");
                var duration = slider.DurationMilliseconds;
                int X(double ratio) => 9 + (int)Math.Round((slider.Width - 18) * ratio);
                var y = slider.Height / 2;
                var firstX = X(0.25);
                var lastX = X(0.5);
                var native = engine is MpvPlaybackEngine mpv
                    ? (nint)typeof(MpvPlaybackEngine).GetField("_mpv", InstancePrivate)!.GetValue(mpv)!
                    : nint.Zero;
                long SettledPosition()
                {
                    if (native == nint.Zero)
                        return engine.PositionMilliseconds;
                    return MpvNative.TryGetPropertyFlag(native, "seeking", out var seeking) && !seeking &&
                        MpvNative.TryGetPropertyDouble(native, "time-pos", out var position)
                        ? (long)Math.Round(position * 1000)
                        : -1;
                }

                slider.SimulateMouseDown(firstX, y);
                var target = slider.GetIntendedPositionMilliseconds(duration)!.Value;
                if (drag)
                {
                    // Submit later targets without pumping the UI between requests.
                    slider.SimulateMouseMove(X(0.375), y);
                    slider.SimulateDragSeekTimerTick();
                    slider.SimulateMouseUp(lastX, y);
                    target = (long)Math.Round(duration * ((lastX - 9d) / (slider.Width - 18)));
                }

                if (paused)
                {
                    Until(() => Math.Abs(SettledPosition() - target) <= 120, "Paused seek reaches the exact target");
                    PumpFor(230);
                    Assert.InRange(SettledPosition(), target - 120, target + 120);
                }
                else
                {
                    Until(() => SettledPosition() >= target + 120, "Playback continues past the seek target");
                    Assert.InRange(SettledPosition(), target + 120, target + 650);
                }
                Assert.Equal(expectedState, engine.State);

                if (!drag)
                {
                    Assert.Equal(SeekBarInteractionState.Pressed, slider.InteractionState);
                    slider.SimulateMouseUp(firstX, y);
                }
                Assert.Equal(SeekBarInteractionState.Idle, slider.InteractionState);
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        });

    [Theory]
    [InlineData(VideoEngineKind.Flyleaf, "play-hold")]
    [InlineData(VideoEngineKind.Mpv, "play-hold")]
    [InlineData(VideoEngineKind.Flyleaf, "pause-resume")]
    [InlineData(VideoEngineKind.Mpv, "pause-resume")]
    [InlineData(VideoEngineKind.Flyleaf, "paused")]
    [InlineData(VideoEngineKind.Mpv, "paused")]
    [InlineData(VideoEngineKind.Flyleaf, "early-release")]
    [InlineData(VideoEngineKind.Mpv, "early-release")]
    [InlineData(VideoEngineKind.Flyleaf, "capture")]
    [InlineData(VideoEngineKind.Mpv, "capture")]
    [InlineData(VideoEngineKind.Flyleaf, "cancel")]
    [InlineData(VideoEngineKind.Mpv, "cancel")]
    [InlineData(VideoEngineKind.Flyleaf, "stop")]
    [InlineData(VideoEngineKind.Mpv, "stop")]
    [InlineData(VideoEngineKind.Flyleaf, "replace")]
    [InlineData(VideoEngineKind.Mpv, "replace")]
    [InlineData(VideoEngineKind.Flyleaf, "eof")]
    [InlineData(VideoEngineKind.Mpv, "eof")]
    public void SeekbarDrag_HonorsPlaybackModeAndCancelsStaleResume(VideoEngineKind kind, string scenario) =>
        MpvEngineIntegrationTests.RunOnPersistentSta(() =>
        {
            FlyleafBootstrap.EnsureInitialized();
            var directory = Directory.CreateTempSubdirectory("subedit-seek-drag-");
            try
            {
                var settings = new AppSettings();
                settings.Window.EditorVisible = false;
                settings.Playback.VideoEngine = kind;
                settings.Playback.PauseWhileDraggingSeekBar = scenario is not ("play-hold" or "early-release");
                settings.Playback.VideoDecodingMode = VideoDecodingMode.Software;
                settings.Volume = 0;
                using var form = new Form1(settings, new PortableSettingsStore(directory.FullName),
                    SubEdit.Player.WinForms.Program.CreateEngineFactory(settings));
                form.Show();
                var engine = Field<IPlaybackEngine>(form, "_playback");
                var bar = Field<ChapterSeekBar>(form, "_seekSlider");
                OpenFixture(form, engine, "eof-short-video.mp4");
                if (scenario == "paused") Call(form, "TogglePlayback");
                if (scenario is "pause-resume" or "capture") Call(form, "ToggleFullScreen");
                Until(() => bar.DurationMilliseconds > 3000 && bar.Width > 100, "Seekbar layout");
                var y = bar.Height / 2;
                int X(double ratio) => 9 + (int)Math.Round((bar.Width - 18) * ratio);
                bar.SimulateMouseDown(X(.05), y);
                bar.SimulateMouseMove(X(.18), y);
                var heldState = settings.Playback.PauseWhileDraggingSeekBar ? PlaybackState.Paused : PlaybackState.Playing;
                Assert.Equal(heldState, engine.State);

                if (scenario != "early-release") bar.SimulateDragSeekTimerTick();
                if (scenario is "play-hold" or "pause-resume")
                {
                    PumpFor(2150);
                    Assert.Equal(heldState, engine.State);
                    Assert.True(bar.IsDragging);
                }

                if (scenario == "play-hold")
                {
                    var beforeRelease = engine.PositionMilliseconds;
                    Assert.True(beforeRelease > 1500);
                    bar.SimulateMouseUp(X(.18), y);
                    PumpFor(180);
                    Assert.Equal(PlaybackState.Playing, engine.State);
                    Assert.True(engine.PositionMilliseconds >= beforeRelease);
                    return;
                }

                if (scenario == "cancel")
                {
                    bar.CancelInteraction();
                    bar.SimulateMouseUp(X(.5), y);
                    PumpFor(250);
                    Assert.Equal(PlaybackState.Paused, engine.State);
                    Assert.InRange(engine.PositionMilliseconds, 0, 1000);
                    return;
                }

                var finalX = scenario == "eof" ? bar.Width - 1
                    : scenario == "pause-resume" ? X(.18) : X(.5);
                bar.SimulateMouseMove(finalX, y);
                var target = bar.GetIntendedPositionMilliseconds(bar.DurationMilliseconds)!.Value;
                if (scenario == "capture")
                    bar.SimulateCaptureLoss();
                else
                    bar.SimulateMouseUp(finalX, y);

                if (scenario == "stop")
                {
                    Call(form, "StopPlayback");
                    PumpFor(300);
                    Assert.Equal(PlaybackState.Stopped, engine.State);
                    Assert.Equal(0, engine.PositionMilliseconds);
                    return;
                }
                if (scenario == "replace")
                {
                    var originalSession = engine.SessionId;
                    OpenFixture(form, engine);
                    Assert.NotEqual(originalSession, engine.SessionId);
                    Call(form, "TogglePlayback");
                    PumpFor(300);
                    Assert.Equal(PlaybackState.Paused, engine.State);
                    Assert.InRange(engine.PositionMilliseconds, 0, 950);
                    return;
                }
                if (scenario == "eof")
                {
                    Until(() => engine.State == PlaybackState.Ended, "Seekbar reached EOF after paused drag");
                    PumpFor(100);
                    Assert.Equal(PlaybackState.Ended, engine.State);
                    return;
                }
                if (scenario == "paused")
                {
                    PumpFor(350);
                    Assert.Equal(PlaybackState.Paused, engine.State);
                    Assert.InRange(engine.PositionMilliseconds, target - 130, target + 130);
                    return;
                }

                Until(() => engine.State == PlaybackState.Playing && engine.PositionMilliseconds >= target + 100,
                    "Playback advances from the final PRECISE position");
                Assert.InRange(engine.PositionMilliseconds, target + 100, target + 700);
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        });

    private static bool IsAbove(IntPtr first, IntPtr second)
    {
        const uint GwHwndNext = 2;
        for (var window = GetWindow(first, GwHwndNext); window != IntPtr.Zero; window = GetWindow(window, GwHwndNext))
        {
            if (window == second) return true;
        }

        return false;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, uint command);

    private static void OpenFixture(Form1 form, IPlaybackEngine engine, string name = "multiline-italics.mkv")
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", name);
        var opening = (Task<bool>)Call(form, "LoadVideoFile", fixture, null, null)!;
        Until(() => opening.IsCompleted, "Opening fixture");
        Assert.True(opening.GetAwaiter().GetResult());
        Until(() => engine.State == PlaybackState.Playing && engine.PositionMilliseconds > 0, "Start playback");
    }

    private static void Forward(Form1 form, bool repeated) => Key(form, Keys.Right, repeated);

    private static void Key(Form1 form, Keys keys, bool repeated)
    {
        const int down = 0x0100;
        const int sysDown = 0x0104;
        var msg = Message.Create(form.Handle, (keys & Keys.Alt) != 0 ? sysDown : down,
            (IntPtr)(keys & Keys.KeyCode), (IntPtr)(repeated ? 0x414D0001 : 0x014D0001));
        Assert.True((bool)Call(form, "ProcessCmdKey", msg, keys)!);
    }

    private static object? Call(Form1 form, string name, params object?[] args) =>
        typeof(Form1).GetMethod(name, InstancePrivate)!.Invoke(form, args);

    private static T Field<T>(Form1 form, string name) =>
        (T)typeof(Form1).GetField(name, InstancePrivate)!.GetValue(form)!;

    private static void Until(Func<bool> ready, string condition)
    {
        var clock = Stopwatch.StartNew();
        while (!ready() && clock.Elapsed < TimeSpan.FromSeconds(12))
        {
            Application.DoEvents();
            Thread.Sleep(10);
        }

        Assert.True(ready(), condition);
    }

    private static void PumpFor(int milliseconds)
    {
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < milliseconds)
        {
            Application.DoEvents();
            Thread.Sleep(5);
        }
    }
}
