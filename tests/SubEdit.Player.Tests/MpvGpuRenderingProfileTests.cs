using System.Reflection;
using SubEdit.Player.Core.Configuration;
using SubEdit.Player.Core.Playback;
using SubEdit.Player.WinForms.Playback.MPV;
using Xunit;

namespace SubEdit.Player.Tests;

[Collection("Window title UI")]
public sealed class MpvGpuRenderingProfileTests
{
    public static IEnumerable<object[]> Transitions =>
        from source in Enum.GetValues<MpvGpuProfile>()
        from target in Enum.GetValues<MpvGpuProfile>()
        where source != target
        select new object[] { source, target };

    [Theory]
    [MemberData(nameof(Transitions))]
    public void NativeProfiles_MatchFreshStartAfterEveryTransitionAndPreservePlayback(
        MpvGpuProfile source, MpvGpuProfile target)
    {
        Assert.True(MpvBootstrap.IsAvailable(), "The bundled native libmpv DLL is required.");
        var path = Path.Combine(Path.GetTempPath(), $"SubEdit-profile-{Guid.NewGuid():N}.y4m");
        try
        {
            MpvTestVideo.Write(path);
            using var engine = new MpvPlaybackEngine(
                videoDecodingModeProvider: () => VideoDecodingMode.Software, gpuProfile: source);
            engine.Open(path);
            Assert.True(engine.AreTracksReady);
            var session = engine.SessionId;
            var context = (IntPtr)typeof(MpvPlaybackEngine).GetField("_mpv",
                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(engine)!;

            CheckOptions(context, source);
            engine.Pause();
            var pausedPosition = engine.PositionMilliseconds;
            Assert.True(engine.TryApplyRenderingProfile(target));
            CheckOptions(context, target);
            Assert.Equal(pausedPosition, engine.PositionMilliseconds);
            Assert.Equal(PlaybackState.Paused, engine.State);
            Assert.Equal(session, engine.SessionId);

            Assert.True(engine.TryApplyRenderingProfile(source));
            engine.Play();
            Assert.True(engine.TryApplyRenderingProfile(target));
            CheckOptions(context, target);
            Assert.Equal(PlaybackState.Playing, engine.State);
            Assert.Equal(session, engine.SessionId);
            Assert.Equal("no", MpvNative.GetPropertyString(context, "options/hwdec"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void CheckOptions(IntPtr context, MpvGpuProfile profile)
    {
        var reference = MpvNative.mpv_create();
        Assert.NotEqual(IntPtr.Zero, reference);
        try
        {
            Assert.True(MpvNative.SetOptionString(reference, "config", "no") >= 0);
            Assert.True(MpvNative.mpv_initialize(reference) >= 0);
            if (profile is MpvGpuProfile.Fast or MpvGpuProfile.Balanced)
            {
                Assert.True(MpvNative.Command(reference, "apply-profile", "fast") >= 0);
            }
            else if (profile == MpvGpuProfile.HighQuality)
            {
                Assert.True(MpvNative.Command(reference, "apply-profile", "high-quality") >= 0);
            }

            var expected = MpvGpuRenderingProfiles.ReadOptions(reference);
            if (profile == MpvGpuProfile.Balanced)
            {
                expected["scale"] = "bilinear";
                expected["cscale"] = "bilinear";
                expected["dither"] = "ordered";
                expected["hdr-compute-peak"] = "auto";
            }
            var actual = MpvGpuRenderingProfiles.ReadOptions(context);
            foreach (var (name, value) in expected)
            {
                Assert.True(actual[name] == value, $"{profile}/{name}: expected '{value}', got '{actual[name]}'.");
            }
        }
        finally
        {
            MpvNative.mpv_terminate_destroy(reference);
        }
    }

}
