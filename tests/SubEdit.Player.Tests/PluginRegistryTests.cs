using FlyleafLib;
using SubEdit.Player.WinForms.Playback;
using Xunit;

namespace SubEdit.Player.Tests;

public class PluginRegistryTests
{
    [Fact]
    public void Flyleaf_RegistersSubEditProviderWithoutExternalPlugins() =>
        MpvEngineIntegrationTests.RunOnPersistentSta(() =>
        {
            FlyleafBootstrap.EnsureInitialized();

            Assert.Null(Engine.Plugins.Folder);
            Assert.False(Directory.Exists(Path.Combine(AppContext.BaseDirectory, "plugins")));
            var provider = Assert.Single(Engine.Plugins.Types.Values,
                type => type.Type.Assembly == typeof(SubEditTextSubtitleProvider).Assembly);
            Assert.Equal(typeof(SubEditTextSubtitleProvider), provider.Type);
            Assert.All(Engine.Plugins.Types.Values,
                type => Assert.True(type.Type.Assembly == typeof(Engine).Assembly ||
                                    type.Type == typeof(SubEditTextSubtitleProvider)));
        });
}
