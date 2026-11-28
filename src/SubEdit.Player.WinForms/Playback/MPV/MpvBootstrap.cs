using System.Runtime.InteropServices;

namespace SubEdit.Player.WinForms.Playback.MPV;

/// <summary>
/// Zarządza leniwym (na żądanie) ładowaniem natywnej biblioteki <c>MPV\libmpv-2.dll</c>.
/// Biblioteka jest ładowana wyłącznie wtedy, gdy aktywnym silnikiem wideo jest libmpv,
/// dzięki czemu start programu na silniku Flyleaf nie ponosi żadnego kosztu I/O związanego z MPV.
/// </summary>
internal static class MpvBootstrap
{
    private static readonly Lock SyncRoot = new();
    private static bool _initialized;
    internal static IntPtr LibraryHandle { get; private set; }

    /// <summary>
    /// Pełna ścieżka do podkatalogu <c>MPV</c> w katalogu uruchomieniowym aplikacji.
    /// </summary>
    public static string MpvDirectoryPath => Path.Combine(AppContext.BaseDirectory, "MPV");

    /// <summary>
    /// Pełna ścieżka do natywnej biblioteki <c>MPV\libmpv-2.dll</c>.
    /// </summary>
    public static string MpvDllPath => Path.Combine(MpvDirectoryPath, "libmpv-2.dll");

    /// <summary>
    /// Określa, czy biblioteka <c>MPV\libmpv-2.dll</c> została już załadowana w bieżącym procesie.
    /// </summary>
    public static bool IsLoaded
    {
        get
        {
            lock (SyncRoot)
            {
                return _initialized;
            }
        }
    }

    /// <summary>
    /// Sprawdza, czy plik <c>MPV\libmpv-2.dll</c> istnieje na dysku bez jego ładowania do pamięci procesu.
    /// </summary>
    public static bool IsAvailable() => File.Exists(MpvDllPath);

    /// <summary>
    /// Jednokrotnie ładuje <c>MPV\libmpv-2.dll</c> do przestrzeni adresowej procesu.
    /// </summary>
    public static void EnsureInitialized()
    {
        lock (SyncRoot)
        {
            if (_initialized)
            {
                return;
            }

            if (!File.Exists(MpvDllPath))
            {
                throw new FileNotFoundException(
                    $"Nie znaleziono biblioteki natywnej libmpv-2.dll w oczekiwanym podkatalogu: '{MpvDllPath}'.",
                    MpvDllPath);
            }

            LibraryHandle = NativeLibrary.Load(MpvDllPath);
            _initialized = true;
        }
    }

    /// <summary>
    /// Zwraca wersję API klienta libmpv (np. <c>client API 2.5</c>), wyłącznie jeśli biblioteka jest już załadowana.
    /// </summary>
    public static string? TryGetLoadedClientApiVersion()
    {
        if (!IsLoaded)
        {
            return null;
        }

        try
        {
            var raw = MpvNative.mpv_client_api_version();
            var major = raw >> 16;
            var minor = raw & 0xFFFF;
            return $"client API {major}.{minor}";
        }
        catch
        {
            return null;
        }
    }
}
