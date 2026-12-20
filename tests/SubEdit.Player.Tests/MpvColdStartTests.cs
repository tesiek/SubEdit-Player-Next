using FlyleafLib;
using SubEdit.Player.Core.Configuration;
using SubEdit.Player.WinForms.Playback;
using SubEdit.Player.WinForms.Playback.MPV;
using Xunit;

namespace SubEdit.Player.Tests;

public class MpvColdStartTests
{
    [Fact]
    public void MetadataProbe_DoesNotStartFlyleafEngine()
    {
        var wasInitialized = FlyleafBootstrap.IsInitialized;
        var pluginRegistry = Engine.Plugins;
        if (Environment.GetEnvironmentVariable("SUBEDIT_REQUIRE_COLD_MPV") == "1")
        {
            Assert.False(wasInitialized);
            Assert.Null(pluginRegistry);
        }

        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "multiline-italics.mkv");
        using var engine = new MpvPlaybackEngine(videoDecodingModeProvider: () => VideoDecodingMode.Software);
        engine.Open(path);
        Assert.True(engine.IsMediaOpen);
        Assert.NotNull(engine.GetVideoFileProperties());
        Assert.True(FlyleafBootstrap.IsFFmpegMainLoaded);
        Assert.Equal(wasInitialized, FlyleafBootstrap.IsInitialized);
        Assert.Same(pluginRegistry, Engine.Plugins);
        Assert.False(Directory.Exists(Path.Combine(AppContext.BaseDirectory, "plugins")));
    }
}
