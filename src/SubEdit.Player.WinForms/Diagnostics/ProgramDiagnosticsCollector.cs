using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using SubEdit.Player.Core.Diagnostics;
using SubEdit.Player.Core.Playback;
using SubEdit.Player.WinForms.Playback;

namespace SubEdit.Player.WinForms.Diagnostics;

internal sealed record DiagnosticsRequest(ProgramDiagnosticsSnapshot Snapshot, string? MediaPath);

internal static class ProgramDiagnosticsCollector
{
    // Exact runtime dependencies, verified against the application's deps.json; no directory enumeration.
    internal static readonly string[] ManagedLibraries =
    [
        "FlyleafLib", "Flyleaf.FFmpeg.Bindings", "Scintilla.NET", "Vortice.D3DCompiler", "Vortice.Direct3D11",
        "Vortice.DirectComposition", "Vortice.MediaFoundation", "Vortice.XAudio2", "Vortice.Mathematics",
        "Vortice.Direct2D1", "Vortice.DirectX", "Vortice.DXGI", "SharpGen.Runtime", "SharpGen.Runtime.COM"
    ];

    internal static DiagnosticsRequest Capture(IPlaybackEngine playback, string? path, string decodingMode,
        string? scintillaVersion, string? lexillaVersion)
    {
        var createdAt = DateTimeOffset.Now;
        var build = ApplicationBuildInfo.Current;
        var program = new DiagnosticProgramInfo(
            typeof(ApplicationBuildInfo).Assembly.GetCustomAttribute<AssemblyProductAttribute>()?.Product,
            build.ProductVersion, build.BuildDate, build.BuildCommit, build.BuildDirtyState,
            RuntimeInformation.ProcessArchitecture.ToString(), RuntimeInformation.FrameworkDescription);
        var loaded = AppDomain.CurrentDomain.GetAssemblies();
        var libraries = ManagedLibraries.Select(name =>
        {
            var assembly = loaded.FirstOrDefault(value => value.GetName().Name == name);
            if (assembly is null) return new DiagnosticLibrary(name, null, "niezaładowana");
            var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            var assemblyVersion = assembly.GetName().Version?.ToString();
            return new DiagnosticLibrary(name, version ?? assemblyVersion, $"załadowana; AssemblyVersion {assemblyVersion}");
        }).ToList();
        libraries.AddRange(PlaybackDiagnostics.CaptureFfmpegVersions());
        libraries.Add(new("libmpv-2.dll", null,
            Playback.MPV.MpvBootstrap.IsLoaded ? "załadowana" : "niezaładowana"));
        libraries.Add(new("Scintilla.dll", scintillaVersion, "native; wrapper"));
        libraries.Add(new("Lexilla.dll", lexillaVersion, "native; wrapper"));
        var media = PlaybackDiagnostics.Capture(playback, path, decodingMode);
        var orderedLibraries = libraries.OrderBy(library => LibraryGroup(library.Name)).ToArray();
        return new(new(program, orderedLibraries, media, createdAt, TimeZoneInfo.Local.Id), media.IsOpen ? path : null);
    }

    private static int LibraryGroup(string name) => name switch
    {
        "libmpv-2.dll" => 0,
        "FlyleafLib" => 1,
        "Flyleaf.FFmpeg.Bindings" => 2,
        _ when TryGetKnownFfmpegFile(name, out _, out _) => 3,
        "Scintilla.NET" => 4,
        "Scintilla.dll" => 5,
        "Lexilla.dll" => 6,
        _ => 7
    };

    internal static async Task<ProgramDiagnosticsSnapshot> CompleteAsync(DiagnosticsRequest request, SystemDiagnosticsCache systemCache)
    {
        var systemTask = systemCache.GetAsync();
        // Even FileInfo and PE version-resource reads are kept off the UI thread.
        var filesTask = Task.Run(() =>
        {
            var size = request.MediaPath is null ? null : MediaInspector.TryGetFileSizeBytes(request.MediaPath);
            return (Size: size, Libraries: ReadKnownLibraryFiles(request.Snapshot.Libraries));
        });
        await Task.WhenAll(systemTask, filesTask).ConfigureAwait(false);
        var files = await filesTask.ConfigureAwait(false);
        return new(request.Snapshot.Program, files.Libraries,
            request.Snapshot.Media with { FileSizeBytes = files.Size },
            request.Snapshot.CreatedAt, request.Snapshot.TimeZoneId, await systemTask.ConfigureAwait(false));
    }

    internal static IReadOnlyList<DiagnosticLibrary> ReadKnownLibraryFiles(IReadOnlyList<DiagnosticLibrary> libraries)
    {
        var nativePaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var process = Process.GetCurrentProcess();
            foreach (ProcessModule module in process.Modules)
            {
                if (module.ModuleName is "libmpv-2.dll" or "Scintilla.dll" or "Lexilla.dll"
                    or "avcodec-63.dll" or "avformat-63.dll" or "avutil-61.dll"
                    or "avfilter-12.dll" or "swresample-7.dll" or "swscale-10.dll")
                {
                    nativePaths[module.ModuleName] = module.FileName;
                }
            }
        }
        catch (Exception) { /* Known deployment paths remain available as a labelled fallback. */ }

        if (!nativePaths.ContainsKey("libmpv-2.dll") && Playback.MPV.MpvBootstrap.IsLoaded)
        {
            nativePaths["libmpv-2.dll"] = Playback.MPV.MpvBootstrap.MpvDllPath;
        }

        var result = new List<DiagnosticLibrary>();
        foreach (var library in libraries)
        {
            if (TryGetKnownFfmpegFile(library.Name, out var ffmpegDll, out var useProductVersion))
            {
                if (library.Version is not null)
                {
                    result.Add(library);
                    continue;
                }

                try
                {
                    var isLoaded = nativePaths.TryGetValue(ffmpegDll, out var loadedFfmpegPath);
                    var ffmpegPath = isLoaded
                        ? loadedFfmpegPath!
                        : Path.Combine(AppContext.BaseDirectory, "FFmpeg", ffmpegDll);
                    var info = FileVersionInfo.GetVersionInfo(ffmpegPath);
                    var version = useProductVersion
                        ? (!string.IsNullOrWhiteSpace(info.ProductVersion) ? info.ProductVersion : info.FileVersion)
                        : (!string.IsNullOrWhiteSpace(info.FileVersion) ? info.FileVersion : info.ProductVersion);
                    result.Add(new(library.Name, version, isLoaded ? "załadowana; metadane modułu" : "dostarczona; metadane pliku"));
                }
                catch (Exception)
                {
                    result.Add(library);
                }

                continue;
            }

            var native = library.Name is "libmpv-2.dll" or "Scintilla.dll" or "Lexilla.dll";
            if (!native && library.Version is not null) { result.Add(library); continue; }
            if (!native && !ManagedLibraries.Contains(library.Name)) { result.Add(library); continue; }
            try
            {
                var isLoaded = nativePaths.TryGetValue(library.Name, out var loadedPath);
                var path = isLoaded ? loadedPath! : library.Name switch
                {
                    "libmpv-2.dll" => Playback.MPV.MpvBootstrap.MpvDllPath,
                    "Scintilla.dll" or "Lexilla.dll" => Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native", library.Name),
                    _ => Path.Combine(AppContext.BaseDirectory, library.Name + ".dll")
                };
                var info = FileVersionInfo.GetVersionInfo(path);
                var version = !string.IsNullOrWhiteSpace(info.ProductVersion) ? info.ProductVersion : info.FileVersion;
                result.Add(new(library.Name, version, isLoaded ? "załadowana; metadane modułu" : "dostarczona; metadane pliku"));
            }
            catch (Exception) { result.Add(library); }
        }
        return result.AsReadOnly();
    }

    private static bool TryGetKnownFfmpegFile(string libraryName, out string dllFileName, out bool useProductVersion)
    {
        useProductVersion = false;
        switch (libraryName)
        {
            case "FFmpeg":
                dllFileName = "avutil-61.dll";
                useProductVersion = true;
                return true;
            case "avcodec":
                dllFileName = "avcodec-63.dll";
                return true;
            case "avformat":
                dllFileName = "avformat-63.dll";
                return true;
            case "avutil":
                dllFileName = "avutil-61.dll";
                return true;
            case "avfilter":
                dllFileName = "avfilter-12.dll";
                return true;
            case "swresample":
                dllFileName = "swresample-7.dll";
                return true;
            case "swscale":
                dllFileName = "swscale-10.dll";
                return true;
            default:
                dllFileName = string.Empty;
                return false;
        }
    }
}
