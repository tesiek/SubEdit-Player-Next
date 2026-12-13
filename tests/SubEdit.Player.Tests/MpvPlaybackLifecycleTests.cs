using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using SubEdit.Player.Core.Configuration;
using SubEdit.Player.Core.Playback;
using SubEdit.Player.WinForms.Playback;
using SubEdit.Player.WinForms.Playback.MPV;
using Xunit;

namespace SubEdit.Player.Tests;

[Collection("Window title UI")]
public sealed class MpvPlaybackLifecycleTests
{
    [Fact]
    public async Task Dispose_JoinsEventReaderWhileNativeFileIsStillOpening()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var engine = new MpvPlaybackEngine();
        var loading = engine.OpenAsync(Url(server), CancellationToken.None);
        using var connection = await server.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(loading.IsCompleted);
        var reader = Assert.IsType<Thread>(typeof(MpvPlaybackEngine)
            .GetField("_eventThread", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(engine));
        Assert.True(reader.IsAlive);

        await Task.Run(engine.Dispose).WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loading);
        Assert.False(reader.IsAlive);
        Assert.Equal(0, engine.SessionId);
        engine.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedOpen_StopsNativeFileAndDoesNotAffectNextOpen(bool waitForTimeout)
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var engine = new MpvPlaybackEngine(videoDecodingModeProvider: () => VideoDecodingMode.Software);
        var loading = engine.OpenAsync(Url(server), CancellationToken.None);
        using var connection = await server.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(loading.IsCompleted);
        if (waitForTimeout)
        {
            await Assert.ThrowsAsync<TimeoutException>(() => loading.WaitAsync(TimeSpan.FromSeconds(13)));
            // Distinguish the engine's timeout from the test's WaitAsync watchdog.
            Assert.True(loading.IsFaulted);
        }
        else
        {
            engine.Close();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loading);
        }
        Assert.False(engine.IsMediaOpen);
        Assert.Equal(0, engine.SessionId);
        var ctx = Context(engine);
        Assert.True(WaitUntil(() => MpvNative.TryGetPropertyFlag(ctx, "idle-active", out var idle) && idle, 3));
        Assert.True(MpvNative.TryGetPropertyInt64(ctx, "playlist/count", out var entries));
        Assert.Equal(0, entries);

        var video = Path.Combine(Path.GetTempPath(), $"subedit-open-{Guid.NewGuid():N}.y4m");
        try
        {
            MpvTestVideo.Write(video);
            await engine.OpenAsync(video, CancellationToken.None);
            Assert.True(engine.IsMediaOpen);
            Assert.True(engine.SessionId > 0);
            Assert.Equal(video, MpvNative.GetPropertyString(ctx, "path"));
        }
        finally
        {
            engine.Close();
            engine.Dispose();
            File.Delete(video);
        }
    }

    [Fact]
    public async Task OpenAsync_UsesRequestedPositionForFirstFrameAndResetsItForNextFile()
    {
        var video = Path.Combine(Path.GetTempPath(), $"subedit-resume-{Guid.NewGuid():N}.y4m");
        try
        {
            MpvTestVideo.Write(video);
            using var engine = new MpvPlaybackEngine(videoDecodingModeProvider: () => VideoDecodingMode.Software);
            await engine.OpenAsync(video, CancellationToken.None, initialPositionMilliseconds: 1600);
            var ctx = Context(engine);
            AssertFirstPosition(1.6);

            await engine.OpenAsync(video, CancellationToken.None);
            AssertFirstPosition(0);

            void AssertFirstPosition(double expected)
            {
                double? firstReadyPosition = null;
                Assert.True(WaitUntil(() =>
                {
                    if (!MpvNative.TryGetPropertyFlag(ctx, "seeking", out var seeking) || seeking ||
                        !MpvNative.TryGetPropertyDouble(ctx, "time-pos", out var position))
                    {
                        return false;
                    }
                    firstReadyPosition = position;
                    return true;
                }, 3));
                Assert.InRange(firstReadyPosition!.Value, expected - 0.001, expected + 0.041);
            }
        }
        finally
        {
            File.Delete(video);
        }
    }

    [Theory]
    [InlineData(true, 1040)]
    [InlineData(false, 960)]
    public void FrameStep_UsesTheCompletedSeekFrame(bool forward, long expected)
    {
        var video = Path.Combine(Path.GetTempPath(), $"subedit-seek-{Guid.NewGuid():N}.y4m");
        try
        {
            MpvTestVideo.Write(video);
            using var engine = new MpvPlaybackEngine(videoDecodingModeProvider: () => VideoDecodingMode.Software);
            engine.Open(video);
            var ctx = Context(engine);
            Assert.True(WaitUntil(() => MpvNative.TryGetPropertyDouble(ctx, "time-pos", out _), 3));

            engine.SeekPrecise(400);
            engine.SeekPrecise(1000);
            if (forward)
            {
                engine.StepFrameForward();
            }
            else
            {
                engine.StepFrameBackward();
            }

            Assert.True(WaitUntil(() => MpvNative.TryGetPropertyDouble(ctx, "time-pos", out var position) &&
                Math.Abs(position * 1000 - expected) < 2, 3),
                $"Wanted frame at {expected}, got {MpvNative.GetPropertyString(ctx, "time-pos")}.");
            Assert.Equal(PlaybackState.Paused, engine.State);
        }
        finally
        {
            File.Delete(video);
        }
    }

    [Fact]
    public async Task ActiveFileError_ClearsSessionWithoutReportingNaturalEnd()
    {
        var directory = Directory.CreateTempSubdirectory("subedit-mpv-audio-");
        var audio = Path.Combine(directory.FullName, "audio.wav");
        try
        {
            WriteSilentWave(audio);
            using var engine = new MpvPlaybackEngine();
            var ctx = Context(engine);
            Assert.Equal(0, MpvNative.SetOptionString(ctx, "ao", "null"));
            await engine.OpenAsync(audio, CancellationToken.None);
            Assert.True(engine.IsMediaOpen);
            Assert.True(engine.SessionId > 0);

            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ended = 0;
            engine.StateChanged += (_, _) =>
            {
                if (!engine.IsMediaOpen && engine.State == PlaybackState.Stopped)
                {
                    stopped.TrySetResult();
                }
            };
            engine.PlaybackEnded += (_, _) => Interlocked.Increment(ref ended);
            engine.Play();
            Assert.Equal(PlaybackState.Playing, engine.State);

            // The PCM audio driver cannot write to a directory. Reloading it on
            // this audio-only file makes mpv itself emit END_FILE with an error.
            Assert.Equal(0, MpvNative.SetPropertyString(ctx, "options/ao-pcm-file", directory.FullName));
            Assert.Equal(0, MpvNative.SetPropertyString(ctx, "options/ao", "pcm"));
            Assert.True(MpvNative.Command(ctx, "audio-reload") < 0);
            Assert.True(WaitUntil(() => MpvNative.TryGetPropertyFlag(ctx, "idle-active", out var idle) && idle, 3));
            Assert.True(WaitUntil(() => !engine.IsMediaOpen, 3),
                $"Native playback ended, but IsMediaOpen={engine.IsMediaOpen}, State={engine.State}, SessionId={engine.SessionId}.");
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(PlaybackState.Stopped, engine.State);
            Assert.Equal(0, engine.SessionId);
            Assert.Equal(0, engine.DurationMilliseconds);
            Assert.Equal(0, Volatile.Read(ref ended));

            Assert.Equal(0, MpvNative.SetPropertyString(ctx, "options/ao", "null"));
            await engine.OpenAsync(audio, CancellationToken.None, initialPositionMilliseconds: 4500);
            Assert.True(engine.IsMediaOpen);

            var nextSession = engine.SessionId;
            var naturalEnd = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.PlaybackEnded += (_, args) => naturalEnd.TrySetResult(args.SessionId);
            engine.Play();
            Assert.Equal(nextSession, await naturalEnd.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.True(engine.IsMediaOpen);
            Assert.Equal(PlaybackState.Ended, engine.State);
        }
        finally
        {
            File.Delete(audio);
            directory.Delete();
        }
    }

    private static void WriteSilentWave(string path)
    {
        MpvTestVideo.PrepareSharedMetadataReader();
        const int sampleRate = 8000;
        var samples = new byte[sampleRate * 2 * 5];
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("RIFF"u8);
        writer.Write(36 + samples.Length);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(sampleRate);
        writer.Write(sampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(samples.Length);
        writer.Write(samples);
    }

    private static IntPtr Context(MpvPlaybackEngine engine) => (IntPtr)typeof(MpvPlaybackEngine)
        .GetField("_mpv", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(engine)!;

    private static string Url(TcpListener server) => $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/stalled.mkv";

    private static bool WaitUntil(Func<bool> ready, double seconds)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < seconds)
        {
            if (ready()) return true;
            Thread.Sleep(5);
        }
        return ready();
    }
}

internal static class MpvTestVideo
{
    // Use the full FFmpeg profile even if mpv reads the first local fixture in this test process.
    internal static void PrepareSharedMetadataReader() =>
        MpvEngineIntegrationTests.RunOnPersistentSta(FlyleafBootstrap.EnsureInitialized);

    internal static void Write(string path)
    {
        PrepareSharedMetadataReader();
        using var file = File.Create(path);
        file.Write("YUV4MPEG2 W32 H32 F25:1 Ip A1:1 C420jpeg\n"u8);
        var frame = new byte[32 * 32 * 3 / 2];
        Array.Fill(frame, (byte)128);
        for (var i = 0; i < 125; i++)
        {
            file.Write("FRAME\n"u8);
            file.Write(frame);
        }
    }
}
