using Flyleaf.FFmpeg;
using FlyleafLib;

namespace SubEdit.Player.WinForms.Playback;

internal static class FlyleafBootstrap
{
    private static readonly Lock _syncLock = new();
    private static bool _initialized;
    private static bool _ffmpegMainLoaded;

    public static bool IsInitialized
    {
        get
        {
            lock (_syncLock)
            {
                return _initialized;
            }
        }
    }

    public static bool IsFFmpegMainLoaded
    {
        get
        {
            lock (_syncLock)
            {
                return _initialized || _ffmpegMainLoaded;
            }
        }
    }

    public static void EnsureInitialized()
    {
        lock (_syncLock)
        {
            if (_initialized)
            {
                return;
            }

            Engine.Start(new EngineConfig
            {
                FFmpegPath = Path.Combine(
                    AppContext.BaseDirectory,
                    "FFmpeg"),
                FFmpegLoadProfile = LoadProfile.Filters,
                UIRefresh = false,
                PluginsPath = null
            });

            Engine.Plugins.LoadPlugin(typeof(SubEditTextSubtitleProvider).Assembly);
            _initialized = true;
            _ffmpegMainLoaded = true;
        }
    }

    public static void EnsureFFmpegMainLoaded()
    {
        lock (_syncLock)
        {
            if (_initialized || _ffmpegMainLoaded)
            {
                return;
            }

            Raw.LoadLibraries(
                Path.Combine(AppContext.BaseDirectory, "FFmpeg"),
                LoadProfile.Main);
            Raw.av_log_set_level(Flyleaf.FFmpeg.LogLevel.Quiet);
            _ffmpegMainLoaded = true;
        }
    }
}
