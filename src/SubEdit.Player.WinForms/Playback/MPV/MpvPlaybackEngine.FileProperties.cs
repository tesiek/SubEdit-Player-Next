using System.Numerics;
using System.Text.Json;
using SubEdit.Player.Core.Playback;

namespace SubEdit.Player.WinForms.Playback.MPV;

internal sealed partial class MpvPlaybackEngine : IDiagnosticsMediaProvider
{
    public VideoFileProperties? GetVideoFileProperties()
    {
        ThrowIfDisposed();
        if (_dispatcher is { InvokeRequired: true })
        {
            throw new InvalidOperationException("Video file properties must be read on the playback owner thread.");
        }

        if (!_tracksReady || _mediaPath is null)
        {
            return null;
        }

        return CaptureVideoFileProperties(includeFileSize: true);
    }

    public VideoFileProperties? TryCaptureDiagnosticsProperties()
    {
        if (_dispatcher is { InvokeRequired: true })
        {
            throw new InvalidOperationException("Diagnostics must be captured on the playback owner thread.");
        }

        if (_disposed || !_tracksReady || _mediaPath is null)
        {
            return null;
        }

        return CaptureVideoFileProperties(includeFileSize: false);
    }

    private VideoFileProperties? CaptureVideoFileProperties(bool includeFileSize)
    {
        var mediaPath = _mediaPath;
        if (mediaPath is null || _mpv == IntPtr.Zero)
        {
            return null;
        }

        var fileSizeBytes = includeFileSize ? MediaInspector.TryGetFileSizeBytes(mediaPath) : null;
        var ffMeta = _ffmpegMetadata;
        if (ffMeta is not null)
        {
            int? activeAudioFfIndex = _activeAudioTrackId is int activeId && _mpvAudioIdToFfIndex.TryGetValue(activeId, out var ffIdx)
                ? ffIdx
                : null;
            return ffMeta.CreateVideoFileProperties(mediaPath, fileSizeBytes, activeAudioFfIndex);
        }

        var fileFormat = MpvNative.GetPropertyString(_mpv, "file-format");
        var container = LoadedMediaMetadata.ContainerName(fileFormat, mediaPath, null);
        var durationMs = DurationMilliseconds > 0 ? (long?)DurationMilliseconds : null;

        long? totalBitrate = null;
        if (MpvNative.TryGetPropertyInt64(_mpv, "file-size", out var mpvFileSize) && mpvFileSize > 0 && durationMs is > 0)
        {
            totalBitrate = (long)Math.Round(mpvFileSize * 8000.0 / durationMs.Value);
        }
        else if (fileSizeBytes is > 0 && durationMs is > 0)
        {
            totalBitrate = (long)Math.Round(fileSizeBytes.Value * 8000.0 / durationMs.Value);
        }

        var hwSubformat = MpvNative.GetPropertyString(_mpv, "video-params/hw-subformat");
        var pixelFormatRaw = !string.IsNullOrWhiteSpace(hwSubformat)
            ? hwSubformat
            : MpvNative.GetPropertyString(_mpv, "video-params/pixelformat");
        var colorMatrix = MpvNative.GetPropertyString(_mpv, "video-params/colormatrix");
        var colorPrimaries = MpvNative.GetPropertyString(_mpv, "video-params/primaries");
        var colorGamma = MpvNative.GetPropertyString(_mpv, "video-params/gamma");
        var colorLevels = MpvNative.GetPropertyString(_mpv, "video-params/colorlevels");
        MpvNative.TryGetPropertyInt64(_mpv, "video-params/dw", out var activeDw);
        MpvNative.TryGetPropertyInt64(_mpv, "video-params/dh", out var activeDh);

        var videoStreams = new List<VideoStreamProperties>();
        var audioStreams = new List<AudioStreamProperties>();
        var subtitleStreams = new List<SubtitleStreamProperties>();

        var json = MpvNative.GetPropertyString(_mpv, "track-list") ?? _lastTrackListJson;
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        var type = el.TryGetProperty("type", out var tProp) ? tProp.GetString() : null;
                        var id = el.TryGetProperty("id", out var idProp) && idProp.TryGetInt32(out var parsedId) ? parsedId : -1;
                        if (id < 0 || string.IsNullOrEmpty(type))
                        {
                            continue;
                        }

                        var isImage = (el.TryGetProperty("image", out var imgProp) && imgProp.ValueKind == JsonValueKind.True) ||
                                      (el.TryGetProperty("albumart", out var albProp) && albProp.ValueKind == JsonValueKind.True);
                        var codec = el.TryGetProperty("codec", out var codecProp) ? codecProp.GetString() : null;
                        if (string.Equals(type, "video", StringComparison.OrdinalIgnoreCase) && isImage)
                        {
                            continue;
                        }

                        if (string.Equals(type, "sub", StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(codec, "eia_608", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var ffIndex = el.TryGetProperty("ff-index", out var ffProp) && ffProp.TryGetInt32(out var parsedFf)
                            ? parsedFf
                            : id;
                        var srcId = el.TryGetProperty("src-id", out var srcProp) && srcProp.TryGetInt32(out var parsedSrc) && parsedSrc > 0
                            ? (int?)parsedSrc
                            : null;
                        var rawLang = el.TryGetProperty("lang", out var langProp) ? langProp.GetString() : null;
                        var lang = ResolveTrackLanguage(rawLang, srcId, _clipInfoStreams);
                        var title = el.TryGetProperty("title", out var titleProp) && !string.IsNullOrWhiteSpace(titleProp.GetString())
                            ? titleProp.GetString()
                            : null;
                        var codecDesc = el.TryGetProperty("codec-desc", out var descProp) ? descProp.GetString() : null;
                        var profile = el.TryGetProperty("codec-profile", out var profProp) && !string.IsNullOrWhiteSpace(profProp.GetString())
                            ? profProp.GetString()
                            : null;
                        var isDefault = el.TryGetProperty("default", out var defProp) && defProp.ValueKind is JsonValueKind.True or JsonValueKind.False
                            ? (bool?)(defProp.ValueKind == JsonValueKind.True)
                            : null;
                        var isForced = el.TryGetProperty("forced", out var forcProp) && forcProp.ValueKind is JsonValueKind.True or JsonValueKind.False
                            ? (bool?)(forcProp.ValueKind == JsonValueKind.True)
                            : null;
                        var isSelected = el.TryGetProperty("selected", out var selProp) && selProp.ValueKind == JsonValueKind.True;

                        var streamProps = new FileStreamProperties(
                            Index: id,
                            NativeId: srcId ?? ffIndex,
                            Codec: codec ?? codecDesc,
                            Profile: profile,
                            Language: lang,
                            Title: title,
                            IsDefault: isDefault,
                            IsForced: isForced);

                        if (string.Equals(type, "video", StringComparison.OrdinalIgnoreCase))
                        {
                            var w = el.TryGetProperty("demux-w", out var wProp) && wProp.TryGetInt32(out var pw) && pw > 0 ? (int?)pw : null;
                            var h = el.TryGetProperty("demux-h", out var hProp) && hProp.TryGetInt32(out var ph) && ph > 0 ? (int?)ph : null;
                            var fps = el.TryGetProperty("demux-fps", out var fpsProp) && fpsProp.TryGetDouble(out var pfps) && pfps > 0
                                ? (double?)pfps
                                : isSelected ? _fps : null;
                            var rawBr = el.TryGetProperty("demux-bitrate", out var brProp) && brProp.TryGetInt64(out var br) && br > 0
                                ? br
                                : 0L;
                            var bitrate = LoadedMediaMetadata.StreamBitrate(rawBr, TryReadTrackMetadataDict(el));

                            long? darNum = null;
                            long? darDen = null;
                            var dw = isSelected && activeDw > 0 ? activeDw : (w ?? 0);
                            var dh = isSelected && activeDh > 0 ? activeDh : (h ?? 0);
                            if (dw > 0 && dh > 0)
                            {
                                var gcd = (long)BigInteger.GreatestCommonDivisor(dw, dh);
                                darNum = dw / gcd;
                                darDen = dh / gcd;
                            }

                            var pixFmt = isSelected ? NormalizeValue(pixelFormatRaw) : null;
                            var bitDepth = InferBitDepth(pixFmt, profile);
                            var cSpace = isSelected ? NormalizeValue(colorMatrix) : null;
                            var cPrim = isSelected ? NormalizeValue(colorPrimaries) : null;
                            var cTrans = isSelected ? NormalizeValue(colorGamma) : null;
                            var cRange = isSelected ? FormatColorRange(colorLevels) : null;
                            var dynRange = isSelected ? InferDynamicRange(cTrans, cPrim) : null;

                            videoStreams.Add(new VideoStreamProperties(
                                Stream: streamProps,
                                Width: w,
                                Height: h,
                                FramesPerSecond: fps,
                                Bitrate: bitrate,
                                PixelFormat: pixFmt,
                                BitDepth: bitDepth,
                                ColorSpace: cSpace,
                                ColorPrimaries: cPrim,
                                ColorTransfer: cTrans,
                                ColorRange: cRange,
                                DynamicRange: dynRange,
                                DisplayAspectRatioNumerator: darNum,
                                DisplayAspectRatioDenominator: darDen));
                        }
                        else if (string.Equals(type, "audio", StringComparison.OrdinalIgnoreCase))
                        {
                            var sr = el.TryGetProperty("demux-samplerate", out var srProp) && srProp.TryGetInt32(out var psr) && psr > 0
                                ? (int?)psr
                                : null;
                            var ch = el.TryGetProperty("demux-channel-count", out var chProp) && chProp.TryGetInt32(out var pch) && pch > 0
                                ? (int?)pch
                                : null;
                            var rawBr = el.TryGetProperty("demux-bitrate", out var brProp) && brProp.TryGetInt64(out var pbr) && pbr > 0
                                ? pbr
                                : 0L;
                            var br = LoadedMediaMetadata.StreamBitrate(rawBr, TryReadTrackMetadataDict(el));
                            var demuxChannels = el.TryGetProperty("demux-channels", out var dchProp) ? dchProp.GetString() : null;
                            var effectiveLayout = ResolveEffectiveChannelLayout(demuxChannels, ch ?? 0);
                            var variant = DetectAudioCodecVariant(codec, profile, codecDesc);

                            audioStreams.Add(new AudioStreamProperties(
                                Stream: streamProps,
                                CodecVariant: variant,
                                Channels: ch,
                                ChannelLayout: null,
                                IsChannelLayoutConfirmed: false,
                                SampleRate: sr,
                                Bitrate: br,
                                EffectiveChannelLayout: effectiveLayout));
                        }
                        else if (string.Equals(type, "sub", StringComparison.OrdinalIgnoreCase))
                        {
                            var isHi = el.TryGetProperty("hearing-impaired", out var hiProp) && hiProp.ValueKind is JsonValueKind.True or JsonValueKind.False
                                ? (bool?)(hiProp.ValueKind == JsonValueKind.True)
                                : null;
                            subtitleStreams.Add(new SubtitleStreamProperties(
                                Stream: streamProps,
                                IsHearingImpaired: isHi));
                        }
                    }
                }
            }
            catch
            {
            }
        }

        return new VideoFileProperties(
            fileName: Path.GetFileName(mediaPath),
            fileSizeBytes: fileSizeBytes,
            container: container,
            durationMilliseconds: durationMs,
            bitrate: totalBitrate,
            video: videoStreams,
            audio: audioStreams,
            subtitles: subtitleStreams,
            chapters: _chapters);
    }

    private static IReadOnlyDictionary<string, string> TryReadTrackMetadataDict(JsonElement trackElement)
    {
        if (!trackElement.TryGetProperty("metadata", out var metaProp) || metaProp.ValueKind != JsonValueKind.Object)
        {
            return new Dictionary<string, string>();
        }

        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in metaProp.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(prop.Value.GetString()))
            {
                dict[prop.Name] = prop.Value.GetString()!;
            }
        }

        return dict;
    }

    private static string? NormalizeValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            string.Equals(value, "unknown", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "auto", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return value.Trim();
    }

    private static string? FormatColorRange(string? colorLevels)
    {
        if (string.IsNullOrWhiteSpace(colorLevels))
        {
            return null;
        }

        return colorLevels.Trim().ToLowerInvariant() switch
        {
            "limited" or "tv" => "tv",
            "full" or "pc" => "pc",
            _ => NormalizeValue(colorLevels)
        };
    }

    private static int? InferBitDepth(string? pixelFormat, string? profile)
    {
        if (!string.IsNullOrWhiteSpace(pixelFormat))
        {
            if (pixelFormat.Contains("10", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(pixelFormat, "p010", StringComparison.OrdinalIgnoreCase))
            {
                return 10;
            }

            if (pixelFormat.Contains("12", StringComparison.OrdinalIgnoreCase))
            {
                return 12;
            }

            if (string.Equals(pixelFormat, "nv12", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(pixelFormat, "yuv420p", StringComparison.OrdinalIgnoreCase))
            {
                return 8;
            }
        }

        if (!string.IsNullOrWhiteSpace(profile) && profile.Contains("10", StringComparison.OrdinalIgnoreCase))
        {
            return 10;
        }

        return null;
    }

    private static string? InferDynamicRange(string? transfer, string? primaries)
    {
        _ = primaries;
        if (!string.IsNullOrWhiteSpace(transfer))
        {
            if (transfer.Contains("pq", StringComparison.OrdinalIgnoreCase) ||
                transfer.Contains("2084", StringComparison.OrdinalIgnoreCase))
            {
                return "HDR (PQ)";
            }

            if (transfer.Contains("hlg", StringComparison.OrdinalIgnoreCase) ||
                transfer.Contains("b67", StringComparison.OrdinalIgnoreCase))
            {
                return "HDR (HLG)";
            }
        }

        return null;
    }
}
