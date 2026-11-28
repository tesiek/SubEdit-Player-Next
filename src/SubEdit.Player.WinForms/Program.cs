using SubEdit.Player.Core.Configuration;
using SubEdit.Player.WinForms.Playback;
using SubEdit.Player.WinForms.Playback.MPV;

namespace SubEdit.Player.WinForms;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        var settingsStore = new PortableSettingsStore(AppContext.BaseDirectory);
        var settings = settingsStore.Load();
        var startupVideoPath = args.FirstOrDefault(File.Exists);
        var engineFactory = CreateEngineFactory(settings);

        Application.Run(new Form1(settings, settingsStore, engineFactory, startupVideoPath));
    }

    internal static IPlaybackEngineFactory CreateEngineFactory(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (settings.Playback.VideoEngine == VideoEngineKind.Mpv)
        {
            if (MpvBootstrap.IsAvailable())
            {
                return new MpvEngineFactory(settings.Playback.MpvGpuProfile);
            }

            settings.Playback.VideoEngine = VideoEngineKind.Flyleaf;
        }

        return new FlyleafEngineFactory();
    }
}
