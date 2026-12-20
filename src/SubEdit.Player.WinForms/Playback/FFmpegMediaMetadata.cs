using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using Flyleaf.FFmpeg;
using SubEdit.Player.Core.Playback;
using static Flyleaf.FFmpeg.Raw;

namespace SubEdit.Player.WinForms.Playback;

/// <summary>
/// Znormalizowany snapshot metadanych kontenera i strumieni FFmpeg (AVFormatContext),
/// zapewniający 100% zgodność rozpoznawania formatów, kodeków, języków i właściwości pliku (F9)
/// pomiędzy silnikami Flyleaf oraz libmpv bez ładowania silnika FlyleafLib w trybie libmpv.
/// </summary>
internal sealed class FFmpegMediaMetadata
{
    private static readonly Dictionary<string, string> Iso639_2BTo2T = new(StringComparer.OrdinalIgnoreCase)
    {
        ["alb"] = "sqi",
        ["arm"] = "hye",
        ["baq"] = "eus",
        ["bur"] = "mya",
        ["chi"] = "zho",
        ["cze"] = "ces",
        ["dut"] = "nld",
        ["fre"] = "fra",
        ["geo"] = "kat",
        ["ger"] = "deu",
        ["gre"] = "ell",
        ["ice"] = "isl",
        ["mac"] = "mkd",
        ["mao"] = "mri",
        ["may"] = "msa",
        ["per"] = "fas",
        ["rum"] = "ron",
        ["slo"] = "slk",
        ["tib"] = "bod",
        ["wel"] = "cym"
    };

    public string? DemuxerName { get; init; }
    public string? DemuxerLongName { get; init; }
    public string? Container { get; init; }
    public long? DurationMilliseconds { get; init; }
    public long? Bitrate { get; init; }
    public IReadOnlyList<FFmpegVideoStreamInfo> VideoStreams { get; init; } = [];
    public IReadOnlyList<FFmpegAudioStreamInfo> AudioStreams { get; init; } = [];
    public IReadOnlyList<FFmpegSubtitleStreamInfo> SubtitleStreams { get; init; } = [];
    public IReadOnlyList<PlaybackChapter> Chapters { get; init; } = [];

    public VideoFileProperties CreateVideoFileProperties(
        string mediaPath,
        long? fileSizeBytes,
        int? activeAudioStreamIndex)
    {
        var video = VideoStreams.Select(v => v.Properties).ToArray();
        var audio = AudioStreams.Select(a => a.ToAudioStreamProperties(a.StreamIndex == activeAudioStreamIndex)).ToArray();
        var subtitles = SubtitleStreams.Select(s => s.Properties).ToArray();

        return new VideoFileProperties(
            Path.GetFileName(mediaPath),
            fileSizeBytes,
            Container,
            DurationMilliseconds,
            Bitrate,
            video,
            audio,
            subtitles,
            Chapters);
    }

    public static unsafe FFmpegMediaMetadata? TryCapture(
        string? mediaPath,
        IReadOnlyDictionary<int, BluRayClipStreamInfo>? clipInfoStreams,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || string.IsNullOrWhiteSpace(mediaPath) || !File.Exists(mediaPath))
        {
            return null;
        }

        try
        {
            FlyleafBootstrap.EnsureFFmpegMainLoaded();
        }
        catch
        {
            return null;
        }

        AVFormatContext* fmtCtx = null;
        AVDictionary* avopt = null;
        AVIOInterruptCB.Callback interrupt = _ => cancellationToken.IsCancellationRequested ? 1 : 0;
        try
        {
            fmtCtx = avformat_alloc_context();
            if (fmtCtx == null)
            {
                return null;
            }

            fmtCtx->interrupt_callback.callback = interrupt;

            if (IsMpegProgramStream(mediaPath))
            {
                _ = av_dict_set(ref avopt, "probesize", "10000000", 0);
                _ = av_dict_set(ref avopt, "analyzeduration", "15000000", 0);
            }

            int ret = avformat_open_input(ref fmtCtx, mediaPath, null, ref avopt);
            if (ret < 0 || fmtCtx == null)
            {
                fmtCtx = null;
                return null;
            }

            ret = avformat_find_stream_info(fmtCtx, null);
            if (ret < 0)
            {
                return null;
            }

            return BuildFromFormatContext(fmtCtx, mediaPath, clipInfoStreams);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (avopt != null)
            {
                av_dict_free(&avopt);
            }

            if (fmtCtx != null)
            {
                avformat_close_input(&fmtCtx);
            }
            GC.KeepAlive(interrupt);
        }
    }

    private static unsafe FFmpegMediaMetadata BuildFromFormatContext(
        AVFormatContext* fmtCtx,
        string mediaPath,
        IReadOnlyDictionary<int, BluRayClipStreamInfo>? clipInfoStreams)
    {
        var demuxerName = fmtCtx->iformat != null && fmtCtx->iformat->name != null
            ? Marshal.PtrToStringUTF8((IntPtr)fmtCtx->iformat->name)
            : null;
        var demuxerLongName = fmtCtx->iformat != null && fmtCtx->iformat->long_name != null
            ? Marshal.PtrToStringUTF8((IntPtr)fmtCtx->iformat->long_name)
            : null;
        var container = LoadedMediaMetadata.ContainerName(demuxerName, mediaPath, demuxerLongName);
        long? durationMs = fmtCtx->duration != AV_NOPTS_VALUE && fmtCtx->duration > 0
            ? fmtCtx->duration / 1000
            : null;
        long? bitrate = Positive(fmtCtx->bit_rate);

        var rawVideos = new List<RawStreamData>();
        var rawAudios = new List<RawStreamData>();
        var rawSubs = new List<RawStreamData>();

        for (int i = 0; i < fmtCtx->nb_streams; i++)
        {
            var st = fmtCtx->streams[i];
            if (st == null || st->codecpar == null)
            {
                continue;
            }

            var cp = st->codecpar;
            if (cp->codec_id == AVCodecID.None && cp->codec_type != AVMediaType.Data)
            {
                continue;
            }

            switch (cp->codec_type)
            {
                case AVMediaType.Video:
                    if ((st->disposition & DispositionFlags.AttachedPic) != 0)
                    {
                        break;
                    }

                    if ((AVPixelFormat)cp->format == AVPixelFormat.None)
                    {
                        break;
                    }

                    rawVideos.Add(ReadRawStreamData(st));
                    break;

                case AVMediaType.Audio:
                    rawAudios.Add(ReadRawStreamData(st));
                    break;

                case AVMediaType.Subtitle:
                    rawSubs.Add(ReadRawStreamData(st));
                    break;
            }
        }

        var videoStreams = new List<FFmpegVideoStreamInfo>(rawVideos.Count);
        foreach (var raw in rawVideos)
        {
            videoStreams.Add(BuildVideoStreamInfo(fmtCtx, raw, rawVideos, demuxerName, clipInfoStreams));
        }

        var audioStreams = new List<FFmpegAudioStreamInfo>(rawAudios.Count);
        foreach (var raw in rawAudios)
        {
            audioStreams.Add(BuildAudioStreamInfo(raw, rawAudios, clipInfoStreams));
        }

        var subtitleStreams = new List<FFmpegSubtitleStreamInfo>(rawSubs.Count);
        foreach (var raw in rawSubs)
        {
            subtitleStreams.Add(BuildSubtitleStreamInfo(raw, rawSubs, clipInfoStreams));
        }

        var chapters = BuildChapters(fmtCtx);

        return new FFmpegMediaMetadata
        {
            DemuxerName = demuxerName,
            DemuxerLongName = demuxerLongName,
            Container = container,
            DurationMilliseconds = durationMs,
            Bitrate = bitrate,
            VideoStreams = videoStreams,
            AudioStreams = audioStreams,
            SubtitleStreams = subtitleStreams,
            Chapters = chapters
        };
    }

    private static unsafe RawStreamData ReadRawStreamData(AVStream* st)
    {
        var metadata = new Dictionary<string, string>();
        AVDictionaryEntry* b = null;
        while ((b = av_dict_get(st->metadata, "", b, DictReadFlags.IgnoreSuffix)) != null)
        {
            var key = Marshal.PtrToStringUTF8((IntPtr)b->key);
            var val = Marshal.PtrToStringUTF8((IntPtr)b->value);
            if (key is not null && val is not null)
            {
                metadata[key] = val;
            }
        }

        string? rawLanguage = null;
        string? title = null;
        foreach (var kv in metadata)
        {
            var keyLower = kv.Key.ToLowerInvariant();
            if (rawLanguage is null && (keyLower == "language" || keyLower == "lang"))
            {
                rawLanguage = kv.Value;
            }
            else if (keyLower == "title")
            {
                title = kv.Value;
            }
        }

        var cp = st->codecpar;
        var codec = avcodec_get_name_str(cp->codec_id);
        var profile = cp->profile == (int)Profiles.Unknown ? null : Marshal.PtrToStringUTF8((nint)avcodec_profile_name(cp->codec_id, cp->profile));

        return new RawStreamData(
            st,
            st->index,
            st->id,
            codec,
            profile,
            rawLanguage,
            title,
            metadata,
            (st->disposition & DispositionFlags.Default) != 0,
            (st->disposition & DispositionFlags.Forced) != 0);
    }

    private static unsafe FFmpegVideoStreamInfo BuildVideoStreamInfo(
        AVFormatContext* fmtCtx,
        RawStreamData raw,
        IReadOnlyList<RawStreamData> allVideos,
        string? demuxerName,
        IReadOnlyDictionary<int, BluRayClipStreamInfo>? clipInfoStreams)
    {
        var st = raw.Stream;
        var cp = st->codecpar;
        var width = cp->width;
        var height = cp->height;
        var sar = av_guess_sample_aspect_ratio(null, st, null);
        var displayWidth = width;
        var displayHeight = height;
        if (sar.Num > 0 && sar.Den > 0 && sar.Num != sar.Den)
        {
            displayWidth = (int)Math.Round(width * (double)sar.Num / sar.Den);
        }

        double streamFps = 0;
        bool isInterlaced = cp->field_order is AVFieldOrder.Tt or AVFieldOrder.Bb;
        if (isInterlaced)
        {
            streamFps = av_q2d(cp->framerate);
            if (double.IsNaN(streamFps) || double.IsInfinity(streamFps) || streamFps <= 0.0 || streamFps > 200)
            {
                streamFps = 0;
            }
        }

        if (streamFps == 0)
        {
            streamFps = av_q2d(av_guess_frame_rate(fmtCtx, st, null));
            if (double.IsNaN(streamFps) || double.IsInfinity(streamFps) || streamFps <= 0.0 || streamFps > 200)
            {
                streamFps = 0;
            }
        }

        var fourCc = MediaInspector.GetFourCc(cp->codec_tag);
        var aviCodecId = GetAviCodecId(demuxerName, fourCc);
        var resolvedLang = ResolveStreamLanguage(raw, allVideos, clipInfoStreams);

        var pixelFormat = (AVPixelFormat)cp->format;
        var descriptor = av_pix_fmt_desc_get(pixelFormat);
        int? depth = descriptor != null && (descriptor->flags & PixFmtFlags.HWACCEL) == 0 && descriptor->nb_components > 0
            ? descriptor->comp[0].depth
            : null;
        var fps = st->avg_frame_rate;
        if (fps.Num <= 0 || fps.Den <= 0)
        {
            fps = cp->framerate;
        }

        var crop = cp->coded_side_data != null && cp->nb_coded_side_data > 0
            ? av_packet_side_data_get(cp->coded_side_data, cp->nb_coded_side_data, AVPacketSideDataType.FrameCropping)
            : null;
        var dar = crop != null && (crop->data == null || crop->size != 16)
            ? ((long?)null, (long?)null)
            : GetSourceDisplayAspectRatio(
                cp->width,
                cp->height,
                st->sample_aspect_ratio,
                cp->sample_aspect_ratio,
                crop == null ? ReadOnlySpan<byte>.Empty : new ReadOnlySpan<byte>(crop->data, 16));

        var fileStreamProps = new FileStreamProperties(
            raw.StreamIndex,
            raw.NativeId,
            raw.Codec,
            raw.Profile,
            FormatMetadataLanguage(raw.RawLanguage, raw.Metadata),
            raw.Title,
            raw.IsDefault,
            raw.IsForced);

        var videoProps = new VideoStreamProperties(
            fileStreamProps,
            Positive(cp->width),
            Positive(cp->height),
            fps.Num > 0 && fps.Den > 0 ? (double)fps.Num / fps.Den : null,
            LoadedMediaMetadata.StreamBitrate(cp->bit_rate, raw.Metadata, cp->bit_rate),
            pixelFormat == AVPixelFormat.None ? null : Marshal.PtrToStringUTF8((nint)av_get_pix_fmt_name(pixelFormat)),
            depth,
            cp->color_space == AVColorSpace.Unspecified ? null : Marshal.PtrToStringUTF8((nint)av_color_space_name(cp->color_space)),
            cp->color_primaries == AVColorPrimaries.Unspecified ? null : Marshal.PtrToStringUTF8((nint)av_color_primaries_name(cp->color_primaries)),
            cp->color_trc == AVColorTransferCharacteristic.Unspecified ? null : Marshal.PtrToStringUTF8((nint)av_color_transfer_name(cp->color_trc)),
            cp->color_range == AVColorRange.Unspecified ? null : Marshal.PtrToStringUTF8((nint)av_color_range_name(cp->color_range)),
            cp->color_trc switch
            {
                AVColorTransferCharacteristic.SMPTE2084 => "HDR (PQ)",
                AVColorTransferCharacteristic.ARIBStdB67 => "HDR (HLG)",
                _ => null
            },
            MediaCodecDisplay.VideoLevel(raw.Codec, cp->level),
            dar.Item1,
            dar.Item2,
            fps.Num > 0 && fps.Den > 0 ? fps.Num : null,
            fps.Num > 0 && fps.Den > 0 ? fps.Den : null)
        {
            AviCodecId = aviCodecId
        };

        return new FFmpegVideoStreamInfo(
            StreamIndex: raw.StreamIndex,
            NativeId: raw.NativeId,
            Codec: raw.Codec,
            CodecName: MediaCodecDisplay.VideoName(raw.Codec, detailed: false) ?? string.Empty,
            FourCc: fourCc,
            AviCodecId: aviCodecId,
            Width: width,
            Height: height,
            DisplayWidth: displayWidth,
            DisplayHeight: displayHeight,
            FramesPerSecond: streamFps > 0 ? streamFps : null,
            CodecBitrate: cp->bit_rate,
            Language: resolvedLang,
            Title: raw.Title,
            Properties: videoProps);
    }

    private static unsafe FFmpegAudioStreamInfo BuildAudioStreamInfo(
        RawStreamData raw,
        IReadOnlyList<RawStreamData> allAudios,
        IReadOnlyDictionary<int, BluRayClipStreamInfo>? clipInfoStreams)
    {
        var st = raw.Stream;
        var cp = st->codecpar;
        var resolvedLang = ResolveStreamLanguage(raw, allAudios, clipInfoStreams);
        var variant = FlyleafAudioFormat.GetVariant(cp->codec_id, cp->profile);
        var channels = Positive(cp->ch_layout.nb_channels);
        var sampleRate = Positive(cp->sample_rate);
        var streamBitrate = LoadedMediaMetadata.StreamBitrate(cp->bit_rate, raw.Metadata, cp->bit_rate);

        AVChannelLayout layout = cp->ch_layout;
        if (layout.order == AVChannelOrder.Unspec && layout.nb_channels > 0)
        {
            av_channel_layout_default(&layout, layout.nb_channels);
        }

        string? nativeLayout = null;
        if (layout.order == AVChannelOrder.Native && layout.nb_channels > 0 && layout.u.mask != 0)
        {
            byte* buffer = stackalloc byte[256];
            var length = av_channel_layout_describe(&layout, buffer, 256);
            if (length >= 0 && length < 256)
            {
                nativeLayout = Marshal.PtrToStringUTF8((IntPtr)buffer);
            }
        }

        var fileStreamProps = new FileStreamProperties(
            raw.StreamIndex,
            raw.NativeId,
            raw.Codec,
            raw.Profile,
            resolvedLang,
            raw.Title,
            raw.IsDefault,
            raw.IsForced);

        return new FFmpegAudioStreamInfo(
            StreamIndex: raw.StreamIndex,
            NativeId: raw.NativeId,
            Codec: raw.Codec,
            Profile: raw.Profile,
            CodecVariant: variant,
            Language: resolvedLang,
            Title: raw.Title,
            IsDefault: raw.IsDefault,
            IsForced: raw.IsForced,
            Channels: channels,
            SampleRate: sampleRate,
            CodecBitrate: cp->bit_rate,
            StreamBitrate: streamBitrate,
            NativeChannelLayout: nativeLayout,
            FileStream: fileStreamProps);
    }

    private static unsafe FFmpegSubtitleStreamInfo BuildSubtitleStreamInfo(
        RawStreamData raw,
        IReadOnlyList<RawStreamData> allSubs,
        IReadOnlyDictionary<int, BluRayClipStreamInfo>? clipInfoStreams)
    {
        var st = raw.Stream;
        var cp = st->codecpar;
        var resolvedLang = ResolveStreamLanguage(raw, allSubs, clipInfoStreams);
        var originalInput = !string.IsNullOrWhiteSpace(raw.RawLanguage) &&
                            !string.Equals(raw.RawLanguage.Trim(), "und", StringComparison.OrdinalIgnoreCase) &&
                            TryResolveLanguageCulture(raw.RawLanguage.Trim()) is null
            ? raw.RawLanguage.Trim()
            : null;
        var propsLang = ResolvePropertiesLanguage(
            raw.Metadata,
            originalInput,
            resolvedLang);

        var codecDescr = avcodec_descriptor_get(cp->codec_id);
        bool isBitmap = codecDescr != null && (codecDescr->props & CodecPropFlags.BitmapSub) != 0;
        bool? isHearingImpaired = (st->disposition & DispositionFlags.HearingImpaired) != 0 ? true : null;

        var fileStreamProps = new FileStreamProperties(
            raw.StreamIndex,
            raw.NativeId,
            raw.Codec,
            raw.Profile,
            propsLang,
            raw.Title,
            raw.IsDefault,
            raw.IsForced);

        return new FFmpegSubtitleStreamInfo(
            StreamIndex: raw.StreamIndex,
            NativeId: raw.NativeId,
            Language: resolvedLang,
            Title: raw.Title,
            IsBitmap: isBitmap,
            Properties: new SubtitleStreamProperties(fileStreamProps, isHearingImpaired));
    }

    private static unsafe IReadOnlyList<PlaybackChapter> BuildChapters(AVFormatContext* fmtCtx)
    {
        if (fmtCtx->nb_chapters == 0 || fmtCtx->chapters == null)
        {
            return [];
        }

        long startTime = fmtCtx->start_time == AV_NOPTS_VALUE ||
            (fmtCtx->nb_streams == 1 && fmtCtx->streams[0]->codecpar->codec_type == AVMediaType.Subtitle)
            ? 0
            : fmtCtx->start_time * 10;

        var chapters = new PlaybackChapter[fmtCtx->nb_chapters];
        for (int i = 0; i < fmtCtx->nb_chapters; i++)
        {
            var chp = fmtCtx->chapters[i];
            double tb = av_q2d(chp->time_base) * 10000.0 * 1000.0;
            string title = "";
            AVDictionaryEntry* b = null;
            while ((b = av_dict_get(chp->metadata, "", b, DictReadFlags.IgnoreSuffix)) != null)
            {
                var key = Marshal.PtrToStringUTF8((IntPtr)b->key);
                if (string.Equals(key, "title", StringComparison.OrdinalIgnoreCase))
                {
                    title = Marshal.PtrToStringUTF8((IntPtr)b->value) ?? "";
                }
            }

            long startTicks = (long)((chp->start * tb) - startTime);
            chapters[i] = new PlaybackChapter(i, title, startTicks / 10000);
        }

        return chapters;
    }

    private static unsafe string? ResolveStreamLanguage(
        RawStreamData target,
        IReadOnlyList<RawStreamData> allStreamsOfSameType,
        IReadOnlyDictionary<int, BluRayClipStreamInfo>? clipInfoStreams)
    {
        var pid = target.NativeId;
        var clpiLanguage = clipInfoStreams != null && pid >= 0 && clipInfoStreams.TryGetValue(pid, out var clpiStream)
            ? clpiStream.LanguageCode
            : null;

        var directLang = FormatMetadataLanguage(target.RawLanguage, target.Metadata, clpiLanguage);
        if (!string.IsNullOrWhiteSpace(directLang))
        {
            return directLang;
        }

        var nativeLang = GetNativeStreamLanguage(target.Stream);
        if (!string.IsNullOrWhiteSpace(nativeLang))
        {
            return nativeLang;
        }

        if (pid >= 0 && allStreamsOfSameType.Count > 1)
        {
            string? candidateLang = null;
            bool conflict = false;

            foreach (var other in allStreamsOfSameType)
            {
                if (ReferenceEquals(other, target) || other.NativeId != pid)
                {
                    continue;
                }

                var otherClpiLang = clipInfoStreams != null && clipInfoStreams.TryGetValue(pid, out var otherClpi)
                    ? otherClpi.LanguageCode
                    : null;

                var otherLang = FormatMetadataLanguage(other.RawLanguage, other.Metadata, otherClpiLang)
                    ?? GetNativeStreamLanguage(other.Stream);

                if (!string.IsNullOrWhiteSpace(otherLang))
                {
                    if (candidateLang == null)
                    {
                        candidateLang = otherLang;
                    }
                    else if (!string.Equals(candidateLang, otherLang, StringComparison.OrdinalIgnoreCase))
                    {
                        conflict = true;
                        break;
                    }
                }
            }

            if (!conflict && !string.IsNullOrWhiteSpace(candidateLang))
            {
                return candidateLang;
            }
        }

        return null;
    }

    private static unsafe string? GetNativeStreamLanguage(AVStream* avStream)
    {
        if (avStream == null || avStream->metadata == null)
        {
            return null;
        }

        var entry = av_dict_get(avStream->metadata, "language", null, (DictReadFlags)0);
        if (entry == null)
        {
            entry = av_dict_get(avStream->metadata, "lang", null, (DictReadFlags)0);
        }

        if (entry != null && entry->value != null)
        {
            var val = Marshal.PtrToStringAnsi((IntPtr)entry->value)?.Trim();
            return ResolveLanguageCode(val);
        }

        return null;
    }

    internal static string? FormatMetadataLanguage(
        string? rawLanguage,
        Dictionary<string, string>? metadata,
        string? clpiLanguageCode = null)
    {
        if (!string.IsNullOrWhiteSpace(clpiLanguageCode) &&
            !string.Equals(clpiLanguageCode, "und", StringComparison.OrdinalIgnoreCase))
        {
            return ResolveLanguageCode(clpiLanguageCode.Trim());
        }

        if (metadata is not null)
        {
            foreach (var kvp in metadata)
            {
                if (string.Equals(kvp.Key, "language", StringComparison.OrdinalIgnoreCase))
                {
                    var rawTag = kvp.Value?.Trim();
                    if (!string.IsNullOrWhiteSpace(rawTag) &&
                        !string.Equals(rawTag, "und", StringComparison.OrdinalIgnoreCase))
                    {
                        return ResolveLanguageCode(rawTag);
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(rawLanguage) &&
            !string.Equals(rawLanguage.Trim(), "und", StringComparison.OrdinalIgnoreCase) &&
            TryResolveLanguageCulture(rawLanguage.Trim()) is null)
        {
            return rawLanguage.Trim();
        }

        return null;
    }

    internal static string? ResolveLanguageCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code) ||
            string.Equals(code.Trim(), "und", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var trimmed = code.Trim();
        var culture = TryResolveLanguageCulture(trimmed);
        if (culture is not null)
        {
            var top = culture;
            while (!string.IsNullOrEmpty(top.Parent.Name))
            {
                top = top.Parent;
            }

            if (!string.IsNullOrWhiteSpace(top.EnglishName) &&
                !string.Equals(top.EnglishName, "Unknown", StringComparison.OrdinalIgnoreCase))
            {
                return top.EnglishName;
            }

            if (!string.IsNullOrWhiteSpace(culture.Name))
            {
                return culture.Name;
            }
        }

        return trimmed;
    }

    private static CultureInfo? TryResolveLanguageCulture(string lang)
    {
        if (string.IsNullOrWhiteSpace(lang) || lang.Length < 2 ||
            string.Equals(lang, "und", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var langLower = lang.ToLowerInvariant();
        CultureInfo? ret = null;
        try
        {
            if (langLower.Length == 3)
            {
                ret = langLower switch
                {
                    "zht" => CultureInfo.GetCultureInfo("zh-Hant"),
                    "pob" => CultureInfo.GetCultureInfo("pt-BR"),
                    "nor" => CultureInfo.GetCultureInfo("nob"),
                    "scc" => CultureInfo.GetCultureInfo("srp"),
                    "tgl" => CultureInfo.GetCultureInfo("fil"),
                    _ => ResolveThreeLetterCulture(langLower)
                };
            }
            else
            {
                ret = CultureInfo.GetCultureInfo(langLower);
            }
        }
        catch
        {
        }

        if (ret is null || string.IsNullOrEmpty(ret.ThreeLetterISOLanguageName))
        {
            foreach (var cult in CultureInfo.GetCultures(CultureTypes.AllCultures))
            {
                if (string.Equals(cult.Name, langLower, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(cult.NativeName, langLower, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(cult.EnglishName, langLower, StringComparison.OrdinalIgnoreCase))
                {
                    return cult;
                }
            }
        }

        return ret is { ThreeLetterISOLanguageName.Length: > 0 } ? ret : null;
    }

    private static CultureInfo? ResolveThreeLetterCulture(string langLower)
    {
        CultureInfo? ret = null;
        try
        {
            ret = CultureInfo.GetCultureInfo(langLower);
        }
        catch
        {
        }

        if (ret is null || string.IsNullOrEmpty(ret.ThreeLetterISOLanguageName))
        {
            if (Iso639_2BTo2T.TryGetValue(langLower, out var iso2t))
            {
                try
                {
                    ret = CultureInfo.GetCultureInfo(iso2t);
                }
                catch
                {
                }
            }
        }

        return ret is { ThreeLetterISOLanguageName.Length: > 0 } ? ret : null;
    }

    internal static string? ResolvePropertiesLanguage(
        Dictionary<string, string> metadata,
        string? originalInput,
        string? resolvedLanguage)
    {
        foreach (var key in new[] { "language-ietf", "language_ietf", "language", "lang" })
        {
            var raw = metadata.FirstOrDefault(entry => entry.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value?.Trim();
            if (string.IsNullOrWhiteSpace(raw) || raw.Equals("und", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var resolved = key is "language-ietf" or "language_ietf"
                ? FormatMetadataLanguage(null, new Dictionary<string, string> { ["language"] = raw })
                : resolvedLanguage;
            return LoadedMediaMetadata.PropertiesLanguageName(raw, resolved);
        }

        return LoadedMediaMetadata.PropertiesLanguageName(originalInput, resolvedLanguage);
    }

    internal static bool IsMpegProgramStream(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return false;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> header = stackalloc byte[4];
            int read = stream.Read(header);
            if (read == 4 && header[0] == 0x00 && header[1] == 0x00 && header[2] == 0x01 && header[3] == 0xBA)
            {
                return true;
            }

            var ext = Path.GetExtension(path);
            if (string.Equals(ext, ".vob", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(ext, ".mpg", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(ext, ".mpeg", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(ext, ".m2p", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        catch
        {
        }

        return false;
    }

    internal static string? GetAviCodecId(string? demuxerName, string fourCc) =>
        string.Equals(demuxerName, "avi", StringComparison.OrdinalIgnoreCase) && fourCc.Length > 0
            ? fourCc
            : null;

    internal static (long? Numerator, long? Denominator) GetSourceDisplayAspectRatio(
        int width,
        int height,
        AVRational streamSar,
        AVRational codecSar,
        ReadOnlySpan<byte> crop)
    {
        var sar = streamSar.Num > 0 && streamSar.Den > 0 ? streamSar : codecSar;
        if (width <= 0 || height <= 0 || sar.Num <= 0 || sar.Den <= 0)
        {
            return (null, null);
        }

        long visibleWidth = width;
        long visibleHeight = height;
        if (!crop.IsEmpty)
        {
            if (crop.Length != 16)
            {
                return (null, null);
            }

            visibleHeight -= (long)BinaryPrimitives.ReadUInt32LittleEndian(crop) + BinaryPrimitives.ReadUInt32LittleEndian(crop[4..]);
            visibleWidth -= (long)BinaryPrimitives.ReadUInt32LittleEndian(crop[8..]) + BinaryPrimitives.ReadUInt32LittleEndian(crop[12..]);
        }

        return visibleWidth > 0 && visibleHeight > 0
            ? (visibleWidth * sar.Num, visibleHeight * sar.Den)
            : (null, null);
    }

    private static int? Positive(int value) => value > 0 ? value : null;
    private static long? Positive(long value) => value > 0 ? value : null;

    private sealed unsafe class RawStreamData(
        AVStream* stream,
        int streamIndex,
        int nativeId,
        string? codec,
        string? profile,
        string? rawLanguage,
        string? title,
        Dictionary<string, string> metadata,
        bool isDefault,
        bool isForced)
    {
        public AVStream* Stream { get; } = stream;
        public int StreamIndex { get; } = streamIndex;
        public int NativeId { get; } = nativeId;
        public string? Codec { get; } = codec;
        public string? Profile { get; } = profile;
        public string? RawLanguage { get; } = rawLanguage;
        public string? Title { get; } = title;
        public Dictionary<string, string> Metadata { get; } = metadata;
        public bool IsDefault { get; } = isDefault;
        public bool IsForced { get; } = isForced;
    }
}

internal sealed record FFmpegVideoStreamInfo(
    int StreamIndex,
    int NativeId,
    string? Codec,
    string CodecName,
    string FourCc,
    string? AviCodecId,
    int Width,
    int Height,
    int DisplayWidth,
    int DisplayHeight,
    double? FramesPerSecond,
    long CodecBitrate,
    string? Language,
    string? Title,
    VideoStreamProperties Properties);

internal sealed record FFmpegAudioStreamInfo(
    int StreamIndex,
    int NativeId,
    string? Codec,
    string? Profile,
    AudioCodecVariant CodecVariant,
    string? Language,
    string? Title,
    bool IsDefault,
    bool IsForced,
    int? Channels,
    int? SampleRate,
    long CodecBitrate,
    long? StreamBitrate,
    string? NativeChannelLayout,
    FileStreamProperties FileStream)
{
    public AudioStreamProperties ToAudioStreamProperties(bool isActive) =>
        new(
            FileStream,
            CodecVariant,
            Channels,
            ChannelLayout: null,
            IsChannelLayoutConfirmed: false,
            SampleRate: SampleRate,
            Bitrate: StreamBitrate,
            EffectiveChannelLayout: isActive ? NativeChannelLayout : null);
}

internal sealed record FFmpegSubtitleStreamInfo(
    int StreamIndex,
    int NativeId,
    string? Language,
    string? Title,
    bool IsBitmap,
    SubtitleStreamProperties Properties);
