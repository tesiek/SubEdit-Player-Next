using SubEdit.Player.Core.Configuration;
using SubEdit.Player.Core.Playback;

namespace SubEdit.Player.WinForms.Playback.MPV;

/// <summary>
/// Fabryka tworząca silnik odtwarzania <see cref="MpvPlaybackEngine"/> oraz kontrolkę hosta <see cref="MpvVideoHost"/>.
/// </summary>
internal sealed class MpvEngineFactory(MpvGpuProfile gpuProfile) : IPlaybackEngineFactory
{
    public IPlaybackEngine CreateEngine(
        Control? dispatcher,
        int initialVolume,
        Func<VideoDecodingMode> videoDecodingModeProvider)
    {
        MpvBootstrap.EnsureInitialized();
        return new MpvPlaybackEngine(dispatcher, initialVolume, videoDecodingModeProvider, gpuProfile);
    }

    public IVideoHost CreateVideoHost(
        Panel container,
        IPlaybackEngine playbackEngine,
        ContextMenuStrip contextMenu)
    {
        ArgumentNullException.ThrowIfNull(container);
        ArgumentNullException.ThrowIfNull(playbackEngine);
        ArgumentNullException.ThrowIfNull(contextMenu);

        if (playbackEngine is not MpvPlaybackEngine mpvPlayback)
        {
            throw new ArgumentException(
                "Playback engine must be an MpvPlaybackEngine instance for MpvVideoHost.",
                nameof(playbackEngine));
        }

        return new MpvVideoHost(
            container,
            mpvPlayback,
            contextMenu);
    }
}
