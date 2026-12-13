using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using SubEdit.Player.Core.Configuration;
using SubEdit.Player.Core.Playback;
using SubEdit.Player.UI.DesignSystem;
using SubEdit.Player.WinForms;
using SubEdit.Player.WinForms.Playback;
using SubEdit.Player.WinForms.Playback.MPV;
using Xunit;

namespace SubEdit.Player.Tests;

[Collection("Window title UI")]
public sealed class MpvEngineIntegrationTests
{
    [Fact]
    public void EditorOptionsDialog_FlyleafForcesOsdModeAAndDisablesSwitch_MpvEnablesBothAndDefaultsToModeB() =>
        SubtitleDialogLayoutTests.Sta(() =>
        {
            var settings = new AppSettings();
            Assert.Equal(VideoEngineKind.Mpv, settings.Playback.VideoEngine);
            Assert.Equal(MpvOsdOverlayMode.NativeGpu, settings.Playback.MpvOsdOverlayMode);
            Assert.False(settings.Editor.AutoSaveEnabled);
            Assert.False(settings.Editor.CreateBackupFile);

            using var dialog = CreateOptionsDialog(settings);
            dialog.Show();
            SubtitleDialogLayoutTests.Pump();

            // libmpv is selected by default: Mode A/B radios are enabled and Mode B (NativeGpu) is checked.
            Assert.True(dialog.MpvEngine.Checked);
            Assert.False(dialog.FlyleafEngine.Checked);
            Assert.Equal(VideoEngineKind.Mpv, dialog.SelectedVideoEngine);
            Assert.True(dialog.OsdModeA.Enabled);
            Assert.True(dialog.OsdModeB.Enabled);
            Assert.True(dialog.OsdModeB.Checked);
            Assert.False(dialog.OsdModeA.Checked);
            Assert.Equal(MpvOsdOverlayMode.NativeGpu, dialog.SelectedMpvOsdOverlayMode);

            // Switching to Flyleaf forces Mode A checked and disables both Mode A/B radios.
            dialog.FlyleafEngine.Checked = true;
            Assert.True(dialog.FlyleafEngine.Checked);
            Assert.False(dialog.MpvEngine.Checked);
            Assert.Equal(VideoEngineKind.Flyleaf, dialog.SelectedVideoEngine);
            Assert.True(dialog.OsdModeA.Checked);
            Assert.False(dialog.OsdModeB.Checked);
            Assert.False(dialog.OsdModeA.Enabled);
            Assert.False(dialog.OsdModeB.Enabled);

            // Switching back to libmpv enables Mode A/B radios and restores Mode B (NativeGpu).
            dialog.MpvEngine.Checked = true;
            Assert.Equal(VideoEngineKind.Mpv, dialog.SelectedVideoEngine);
            Assert.True(dialog.OsdModeA.Enabled);
            Assert.True(dialog.OsdModeB.Enabled);
            Assert.True(dialog.OsdModeB.Checked);
            Assert.False(dialog.OsdModeA.Checked);
            Assert.Equal(MpvOsdOverlayMode.NativeGpu, dialog.SelectedMpvOsdOverlayMode);

            // Switching to Mode A under libmpv updates SelectedMpvOsdOverlayMode.
            dialog.OsdModeA.Checked = true;
            Assert.Equal(MpvOsdOverlayMode.WinFormsLayered, dialog.SelectedMpvOsdOverlayMode);

            // Switching to Flyleaf locks Mode A checked & disabled, while preserving remembered libmpv preference if re-selected.
            dialog.FlyleafEngine.Checked = true;
            Assert.True(dialog.OsdModeA.Checked);
            Assert.False(dialog.OsdModeB.Checked);
            Assert.False(dialog.OsdModeA.Enabled);
            Assert.False(dialog.OsdModeB.Enabled);

            dialog.MpvEngine.Checked = true;
            Assert.True(dialog.OsdModeA.Enabled);
            Assert.True(dialog.OsdModeB.Enabled);
            Assert.True(dialog.OsdModeA.Checked);
            Assert.Equal(MpvOsdOverlayMode.WinFormsLayered, dialog.SelectedMpvOsdOverlayMode);

            dialog.Close();
        });

    [Fact]
    public void ApplyOptions_WhenEngineChangedAndCancelClicked_DoesNotRestartAndRevertsToActiveEngine()
    {
        var initialSettings = new AppSettings
        {
            Playback = new PlaybackSettings { VideoEngine = VideoEngineKind.Flyleaf }
        };
        WithForm(initialSettings, capabilityEngine: true, (form, engine, store, _) =>
        {
            var promptCount = 0;
            var restartCount = 0;
            form.ConfirmVideoEngineRestartOverride = _ =>
            {
                promptCount++;
                return false; // User clicked "Anuluj"
            };
            form.RestartApplicationOverride = () => restartCount++;

            var currentSettings = GetSettings(form);
            using var dialog = CreateOptionsDialog(currentSettings);
            dialog.MpvEngine.Checked = true;
            Assert.Equal(VideoEngineKind.Mpv, dialog.SelectedVideoEngine);

            form.ApplyOptions(dialog);

            Assert.Equal(1, promptCount);
            Assert.Equal(0, restartCount);
            Assert.Equal(VideoEngineKind.Flyleaf, currentSettings.Playback.VideoEngine);
            Assert.Equal(VideoEngineKind.Flyleaf, dialog.SelectedVideoEngine);
            Assert.True(dialog.FlyleafEngine.Checked);
            Assert.False(dialog.MpvEngine.Checked);
            Assert.False(dialog.OsdModeA.Enabled);
            Assert.False(dialog.OsdModeB.Enabled);
            Assert.Equal(VideoEngineKind.Flyleaf, store.Load().Playback.VideoEngine);
        });
    }

    [Fact]
    public void ApplyOptions_WhenEngineChangedAndOkClicked_PersistsNewEngineAndRestarts()
    {
        var initialSettings = new AppSettings
        {
            Playback = new PlaybackSettings { VideoEngine = VideoEngineKind.Flyleaf }
        };
        WithForm(initialSettings, capabilityEngine: true, (form, _, store, _) =>
        {
            var promptCount = 0;
            var restartCount = 0;
            form.ConfirmVideoEngineRestartOverride = _ =>
            {
                promptCount++;
                return true; // User clicked "OK"
            };
            form.RestartApplicationOverride = () => restartCount++;

            var currentSettings = GetSettings(form);
            using var dialog = CreateOptionsDialog(currentSettings);
            dialog.MpvEngine.Checked = true;
            dialog.OsdModeB.Checked = true;

            form.ApplyOptions(dialog);

            Assert.Equal(1, promptCount);
            Assert.Equal(VideoEngineKind.Mpv, currentSettings.Playback.VideoEngine);
            Assert.Equal(VideoEngineKind.Mpv, store.Load().Playback.VideoEngine);

            Invoke(form, "RestartApplicationForEngineChange");
            Assert.Equal(1, restartCount);
            Assert.Equal(VideoEngineKind.Mpv, store.Load().Playback.VideoEngine);
        });
    }

    public static IEnumerable<object[]> GpuProfileCombinations =>
        from profile in Enum.GetValues<MpvGpuProfile>()
        from decoding in Enum.GetValues<VideoDecodingMode>()
        from overlay in Enum.GetValues<MpvOsdOverlayMode>()
        select new object[] { profile, decoding, overlay };

    [Theory]
    [MemberData(nameof(GpuProfileCombinations))]
    public void GpuProfile_CoexistsWithEveryDecodingAndOverlayMode(
        MpvGpuProfile profile, VideoDecodingMode decoding, MpvOsdOverlayMode osd)
    {
        var settings = new AppSettings
        {
            Playback = new PlaybackSettings
            {
                MpvGpuProfile = profile == MpvGpuProfile.Fast ? MpvGpuProfile.Default : MpvGpuProfile.Fast
            }
        };
        WithForm(settings, capabilityEngine: true, (form, engine, store, _) =>
        {
            using var dialog = CreateOptionsDialog(settings);
            dialog.SetSelectedMpvGpuProfile(profile);
            dialog.Software.Checked = decoding == VideoDecodingMode.Software;
            (osd == MpvOsdOverlayMode.NativeGpu ? dialog.OsdModeB : dialog.OsdModeA).Checked = true;

            form.ApplyOptions(dialog);
            var saved = store.Load().Playback;
            Assert.Equal(profile, saved.MpvGpuProfile);
            Assert.Equal(decoding, saved.VideoDecodingMode);
            Assert.Equal(osd, saved.MpvOsdOverlayMode);
            Assert.Equal(new[] { profile }, engine.AppliedRenderingProfiles);
            Assert.Equal(osd == MpvOsdOverlayMode.NativeGpu, (bool)typeof(Form1).GetProperty("IsNativeVideoOverlayActive", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!);

            using var reopened = CreateOptionsDialog(store.Load());
            Assert.Equal(profile, reopened.SelectedMpvGpuProfile);
            Assert.Equal(decoding, reopened.SelectedVideoDecodingMode);
            Assert.Equal(osd, reopened.SelectedMpvOsdOverlayMode);
            Assert.False(dialog.Visible);
            Assert.False(form.Visible);
        });
    }

    [Fact]
    public void GpuProfile_RadiosPreserveSelectionForFlyleafAndHonorDialogActions()
    {
        WithForm(new AppSettings(), capabilityEngine: true, (form, engine, store, _) =>
        {
            using var dialog = CreateOptionsDialog(GetSettings(form));
            dialog.ApplyRequested += (_, _) => form.ApplyOptions(dialog);
            Assert.Equal(MpvGpuProfile.Fast, dialog.SelectedMpvGpuProfile);
            var section = SubtitleDialogLayoutTests.Descendants(dialog.LayoutView.Pages[6].Page).OfType<GroupBox>()
                .Single(group => group.Text == "Jakość renderowania i profil GPU (libmpv)");
            var radios = SubtitleDialogLayoutTests.Descendants(section).OfType<RadioButton>().ToArray();
            Assert.Equal(4, radios.Length);
            dialog.SetSelectedMpvGpuProfile(MpvGpuProfile.Balanced);
            dialog.SetSelectedVideoEngine(VideoEngineKind.Flyleaf);
            Assert.All(radios, radio => Assert.False(radio.Enabled));
            Assert.Equal(MpvGpuProfile.Balanced, dialog.SelectedMpvGpuProfile);
            dialog.SetSelectedVideoEngine(VideoEngineKind.Mpv);
            Assert.All(radios, radio => Assert.True(radio.Enabled));
            dialog.LayoutView.Tabs.SelectedIndex = 6;
            dialog.Show();
            dialog.LayoutView.Actions.Button(DialogActionRole.Apply).PerformClick();
            Assert.Equal(MpvGpuProfile.Balanced, store.Load().Playback.MpvGpuProfile);
            dialog.SetSelectedMpvGpuProfile(MpvGpuProfile.HighQuality);
            dialog.LayoutView.Actions.Button(DialogActionRole.Cancel).PerformClick();
            Assert.Equal(MpvGpuProfile.Balanced, store.Load().Playback.MpvGpuProfile);
            Assert.Equal(new[] { MpvGpuProfile.Balanced }, engine.AppliedRenderingProfiles);

            using var reopened = CreateOptionsDialog(store.Load());
            reopened.ApplyRequested += (_, _) => form.ApplyOptions(reopened);
            reopened.SetSelectedMpvGpuProfile(MpvGpuProfile.Default);
            reopened.Show();
            reopened.LayoutView.Actions.Button(DialogActionRole.Ok).PerformClick();
            Assert.Equal(MpvGpuProfile.Default, store.Load().Playback.MpvGpuProfile);
            Assert.Equal(new[] { MpvGpuProfile.Balanced, MpvGpuProfile.Default }, engine.AppliedRenderingProfiles);
        });
    }

    [Fact]
    public void NativeVideoOverlayModeB_RoutesToEngineAndSwitchesInFlightToModeA()
    {
        var initialSettings = new AppSettings
        {
            Playback = new PlaybackSettings
            {
                VideoEngine = VideoEngineKind.Mpv,
                MpvOsdOverlayMode = MpvOsdOverlayMode.NativeGpu
            }
        };

        WithForm(initialSettings, capabilityEngine: true, (form, engine, _, _) =>
        {
            var overlayForm = GetVideoOverlay(form);

            // Trigger OSD update in Mode B (NativeGpu):
            Invoke(form, "ShowPlaybackOsd", "Odtwarzanie");
            Assert.False(overlayForm.Visible);
            Assert.NotNull(engine.LastNativeOverlayState);
            Assert.Equal("Odtwarzanie", engine.LastNativeOverlayState!.PlaybackText);

            // Switch in-flight to Mode A (WinFormsLayered) via ApplyOptions without changing engine:
            using var dialog = CreateOptionsDialog(GetSettings(form));
            dialog.OsdModeA.Checked = true;
            form.ApplyOptions(dialog);

            Assert.Equal(MpvOsdOverlayMode.WinFormsLayered, GetSettings(form).Playback.MpvOsdOverlayMode);
            Assert.True(engine.ClearNativeOverlayCount > 0);
            Assert.True(overlayForm.Visible);

            // Switch back in-flight to Mode B (NativeGpu):
            dialog.OsdModeB.Checked = true;
            form.ApplyOptions(dialog);

            Assert.Equal(MpvOsdOverlayMode.NativeGpu, GetSettings(form).Playback.MpvOsdOverlayMode);
            Assert.False(overlayForm.Visible);
            Assert.NotNull(engine.LastNativeOverlayState);
        });
    }

    [Theory]
    [InlineData(VideoEngineKind.Mpv, MpvOsdOverlayMode.NativeGpu)]
    [InlineData(VideoEngineKind.Mpv, MpvOsdOverlayMode.WinFormsLayered)]
    [InlineData(VideoEngineKind.Flyleaf, MpvOsdOverlayMode.WinFormsLayered)]
    public void FullScreenTransitionsPreserveExistingPlaybackOsd(VideoEngineKind backend, MpvOsdOverlayMode mode)
    {
        var settings = new AppSettings
        {
            Playback = new PlaybackSettings { VideoEngine = backend, MpvOsdOverlayMode = mode }
        };
        WithForm(settings, capabilityEngine: backend == VideoEngineKind.Mpv, (form, _, _, _) =>
        {
            const string message = "Odtwarzanie";
            Invoke(form, "ShowPlaybackOsd", message);
            var overlay = GetVideoOverlay(form);
            Assert.Equal(message, overlay.PlaybackText);

            Invoke(form, "ToggleFullScreen");
            Assert.True(overlay.IsFullScreen);
            Assert.Equal(message, overlay.PlaybackText);

            Invoke(form, "ToggleFullScreen");
            Assert.False(overlay.IsFullScreen);
            Assert.Equal(message, overlay.PlaybackText);
        });
    }

    [Fact]
    public void M2tsNearEndSeekGuard_IsEnforcedWhenRequiredAndBypassedForMpvCapability()
    {
        var settings = new AppSettings();
        WithForm(settings, capabilityEngine: true, (form, engine, _, directory) =>
        {
            var m2tsPath = Path.Combine(directory, "00001.m2ts");
            File.WriteAllBytes(m2tsPath, []);
            Assert.True(((Task<bool>)Invoke(form, "LoadVideoFile", m2tsPath, null, null)!).GetAwaiter().GetResult());

            // When RequiresM2tsNearEndSeekGuard is false (libmpv):
            engine.RequiresM2tsNearEndSeekGuard = false;
            var blockedForMpv = (bool)Invoke(form, "IsUnsafeManualSeekNearEnd", 99_600L, 100_000L)!;
            var normalizedForMpv = (long)Invoke(form, "NormalizeManualSeekTarget", 100_000L, 100_000L)!;
            Assert.False(blockedForMpv);
            Assert.Equal(99_900L, normalizedForMpv);

            // When RequiresM2tsNearEndSeekGuard is true (Flyleaf):
            engine.RequiresM2tsNearEndSeekGuard = true;
            var blockedForFlyleaf = (bool)Invoke(form, "IsUnsafeManualSeekNearEnd", 99_600L, 100_000L)!;
            var normalizedForFlyleaf = (long)Invoke(form, "NormalizeManualSeekTarget", 100_000L, 100_000L)!;
            Assert.True(blockedForFlyleaf);
            Assert.Equal(100_000L, normalizedForFlyleaf);
        });
    }

    [Fact]
    public void BothOverlayRenderersApplyOnlyPairedStylesToTheSecondLine() =>
        SubtitleDialogLayoutTests.Sta(() =>
        {
            var cue = Assert.Single(SubtitleDocument.Parse("{10}{100}<i><b><u>Pierwszy|Drugi</u></b>", 24).Cues);
            using var overlay = new VideoOverlayForm { SubtitleFontName = "Arial", SubtitleFontBold = false };
            var createFont = typeof(VideoOverlayForm).GetMethod("CreateSubtitleFont", BindingFlags.Instance | BindingFlags.NonPublic)!;
            using var first = (Font)createFont.Invoke(overlay, [Assert.Single(cue.Lines[0].Runs), 20f])!;
            using var second = (Font)createFont.Invoke(overlay, [Assert.Single(cue.Lines[1].Runs), 20f])!;
            Assert.Equal(FontStyle.Italic | FontStyle.Bold | FontStyle.Underline, first.Style);
            Assert.Equal(FontStyle.Bold | FontStyle.Underline, second.Style);

            var lines = MpvPlaybackEngine.BuildAssOverlayPayload(CreateSampleOverlayState("", "", cue)).Split('\n');
            Assert.Matches(@"\\b1\\i1\\u1[^}]*}Pierwszy", Assert.Single(lines, line => line.Contains("Pierwszy")));
            Assert.Matches(@"\\b1\\i0\\u1[^}]*}Drugi", Assert.Single(lines, line => line.Contains("Drugi")));
        });

    [Fact]
    public void BuildAssOverlayPayload_GeneratesValidAssEventsForOsdAndSubtitles()
    {
        var emptyState = CreateSampleOverlayState(osdText: string.Empty, playbackText: string.Empty, cue: null);
        Assert.Equal(string.Empty, MpvPlaybackEngine.BuildAssOverlayPayload(emptyState));

        var cue = new SubtitleCue(
            1000,
            4000,
            [
                new SubtitleLine([
                    new SubtitleTextRun("Pierwsza linia ", SubtitleTextStyle.Bold, null),
                    new SubtitleTextRun("kolorowa", SubtitleTextStyle.Italic | SubtitleTextStyle.Underline, Color.FromArgb(255, 16, 32, 240))
                ]),
                new SubtitleLine([
                    new SubtitleTextRun("Druga linia", SubtitleTextStyle.None, null)
                ])
            ]);

        var activeState = CreateSampleOverlayState(
            osdText: "0:01:23 / 1:45:00",
            playbackText: "Głośność: 75%",
            cue: cue,
            transparentSubtitles: false);

        var ass = MpvPlaybackEngine.BuildAssOverlayPayload(activeState);
        Assert.NotEmpty(ass);
        Assert.Contains("0:01:23 / 1:45:00", ass);
        Assert.Contains("Głośność: 75%", ass);
        Assert.Contains("Pierwsza linia ", ass);
        Assert.Contains("kolorowa", ass);
        Assert.Contains("Druga linia", ass);
        Assert.Contains(@"{\an7\pos(", ass);
        Assert.Contains(@"\p1", ass);
        Assert.Contains(@"\b1", ass);
        Assert.Contains(@"\i1", ass);
        Assert.Contains(@"\u1", ass);
        Assert.Contains(@"\1c&HF02010&", ass); // BGR for RGB(16, 32, 240)
    }

    [Theory]
    [InlineData(1280, 100)]
    [InlineData(1280, 150)]
    [InlineData(1280, 199)]
    [InlineData(1280, 200)]
    [InlineData(1920, 1080)]
    [InlineData(240, 100)]
    public void BuildAssOverlayPayload_OsdBoxWidthFollowsRenderedText(int width, int height)
    {
        var baseline = CreateSampleOverlayState("0:01:23 / 1:45:00", "Pauza", cue: null) with
        {
            VolumeText = "Głośność: 100%"
        };
        var expectedWidths = ReadBoxWidths(MpvPlaybackEngine.BuildAssOverlayPayload(baseline));
        var resized = baseline with { CanvasSize = new Size(width, height) };
        var actualWidths = ReadBoxWidths(MpvPlaybackEngine.BuildAssOverlayPayload(resized));
        var scaleX = width / (double)Math.Max(320, width);
        var scaleY = height / (double)Math.Max(200, height);
        for (var i = 0; i < expectedWidths.Length; i++)
        {
            Assert.InRange(actualWidths[i] * scaleX - expectedWidths[i] * scaleY, -2, 2);
        }

        static int[] ReadBoxWidths(string payload)
        {
            var boxes = System.Text.RegularExpressions.Regex.Matches(payload, @"\\p1\}m (\d+) \d+ l (\d+).*?\{\\p0\}");
            Assert.Equal(6, boxes.Count); // Border and background for each message.
            return boxes.Where((_, i) => i % 2 == 0)
                .Select(box => int.Parse(box.Groups[2].Value) - int.Parse(box.Groups[1].Value))
                .ToArray();
        }
    }
    [Fact]
    public void GetAssFontSize_UsesTrueTypeOs2CellHeightMetricsForSegoeUiAndArial()
    {
        using var segoe = new Font("Segoe UI", 14f * 96f / 72f, FontStyle.Regular, GraphicsUnit.Pixel);
        using var arial = new Font("Arial", 35f * 96f / 72f, FontStyle.Italic, GraphicsUnit.Pixel);

        var segoeAssSize = MpvPlaybackEngine.GetAssFontSize(segoe);
        var arialAssSize = MpvPlaybackEngine.GetAssFontSize(arial);

        var segoeExpected = segoe.Size * (segoe.FontFamily.GetCellAscent(FontStyle.Regular) + segoe.FontFamily.GetCellDescent(FontStyle.Regular))
            / segoe.FontFamily.GetEmHeight(FontStyle.Regular);
        var arialExpected = arial.Size * (arial.FontFamily.GetCellAscent(FontStyle.Italic) + arial.FontFamily.GetCellDescent(FontStyle.Italic))
            / arial.FontFamily.GetEmHeight(FontStyle.Italic);

        Assert.Equal(segoeExpected, segoeAssSize, 3);
        Assert.Equal(arialExpected, arialAssSize, 3);

        var cue = new SubtitleCue(
            1000,
            4000,
            [
                new SubtitleLine([new SubtitleTextRun("Wiedzieliśmy, że niektórzy z was", SubtitleTextStyle.Italic, null)]),
                new SubtitleLine([new SubtitleTextRun("przerosną podziały frakcyjne.", SubtitleTextStyle.Italic, null)])
            ]);

        var state = CreateSampleOverlayState(
            osdText: "0:00:48 / 2:00:33",
            playbackText: "Głośność: 25%",
            cue: cue,
            transparentSubtitles: true) with
        {
            OsdFontSize = 14
        };

        var ass = MpvPlaybackEngine.BuildAssOverlayPayload(state);
        Assert.Contains($@"\fnSegoe UI\fs{segoeAssSize.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}", ass);
    }

    [Fact]
    public void CreateEngineFactory_SelectsFlyleafOrMpvAccordingToSettings()
    {
        var createFactory = typeof(Program).GetMethod(
            "CreateEngineFactory",
            BindingFlags.Static | BindingFlags.NonPublic)!;

        var flyleafSettings = new AppSettings
        {
            Playback = new PlaybackSettings { VideoEngine = VideoEngineKind.Flyleaf }
        };
        var flyleafFactory = createFactory.Invoke(null, [flyleafSettings]);
        Assert.IsType<FlyleafEngineFactory>(flyleafFactory);

        var mpvSettings = new AppSettings
        {
            Playback = new PlaybackSettings { VideoEngine = VideoEngineKind.Mpv }
        };
        var mpvFactory = createFactory.Invoke(null, [mpvSettings]);
        if (MpvBootstrap.IsAvailable())
        {
            Assert.IsType<MpvEngineFactory>(mpvFactory);
        }
        else
        {
            Assert.IsType<FlyleafEngineFactory>(mpvFactory);
        }
    }

    [Fact]
    public void ZeroBackendKnowledge_Form1DoesNotDeclareConcreteBackendFields()
    {
        var formType = typeof(Form1);
        var concreteBackendTypes = new[]
        {
            typeof(FlyleafPlaybackEngine),
            typeof(MpvPlaybackEngine),
            typeof(FlyleafVideoHost),
            typeof(MpvVideoHost),
            typeof(FlyleafEngineFactory),
            typeof(MpvEngineFactory)
        };

        var fields = formType.GetFields(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        foreach (var field in fields)
        {
            Assert.DoesNotContain(field.FieldType, concreteBackendTypes);
        }
    }

    [Fact]
    public void ProgramDiagnosticsCollector_ReportsLibmpvLibraryEntry()
    {
        var request = SubEdit.Player.WinForms.Diagnostics.ProgramDiagnosticsCollector.Capture(
            new FakeMpvCapableEngine(),
            null,
            "Automatic",
            null,
            null);
        var resolved = SubEdit.Player.WinForms.Diagnostics.ProgramDiagnosticsCollector.ReadKnownLibraryFiles(request.Snapshot.Libraries);
        string[] expectedOrder =
        [
            "libmpv-2.dll", "FlyleafLib", "Flyleaf.FFmpeg.Bindings", "FFmpeg",
            "avcodec", "avformat", "avutil", "avfilter", "swresample", "swscale",
            "Scintilla.NET", "Scintilla.dll", "Lexilla.dll", "Vortice.D3DCompiler", "Vortice.Direct3D11",
            "Vortice.DirectComposition", "Vortice.MediaFoundation", "Vortice.XAudio2", "Vortice.Mathematics",
            "Vortice.Direct2D1", "Vortice.DirectX", "Vortice.DXGI", "SharpGen.Runtime", "SharpGen.Runtime.COM"
        ];
        Assert.Equal(expectedOrder, resolved.Select(library => library.Name));
        var mpvLib = Assert.Single(resolved, lib => lib.Name == "libmpv-2.dll");
        if (File.Exists(MpvBootstrap.MpvDllPath))
        {
            Assert.False(string.IsNullOrWhiteSpace(mpvLib.Version));
            Assert.DoesNotContain("client API", mpvLib.Version, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(mpvLib.Details, new[] { "załadowana; metadane modułu", "dostarczona; metadane pliku" });

            var report = SubEdit.Player.Core.Diagnostics.ProgramDiagnosticsFormatter.Format(
                new SubEdit.Player.Core.Diagnostics.ProgramDiagnosticsSnapshot(
                    request.Snapshot.Program,
                    resolved,
                    request.Snapshot.Media,
                    request.Snapshot.CreatedAt,
                    request.Snapshot.TimeZoneId,
                    request.Snapshot.System));
            var librarySection = report[(report.IndexOf("[BIBLIOTEKI]", StringComparison.Ordinal) + "[BIBLIOTEKI]".Length)
                ..report.IndexOf("[SYSTEM I SPRZĘT]", StringComparison.Ordinal)];
            Assert.Equal(expectedOrder, librarySection.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => line.Split(':', 2)[0]));
            Assert.DoesNotContain("libmpv-2.dll: niedostępne", report, StringComparison.Ordinal);
            Assert.DoesNotContain("libmpv-2.dll: client API", report, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void ProgramDiagnosticsCollector_ResolvesUnloadedFfmpegAndManagedLibraryMetadataFromFiles()
    {
        var unloaded = new SubEdit.Player.Core.Diagnostics.DiagnosticLibrary[]
        {
            new("FlyleafLib", null, "niezaładowana"),
            new("FFmpeg", null),
            new("avcodec", null),
            new("avformat", null),
            new("avutil", null),
            new("avfilter", null),
            new("swresample", null),
            new("swscale", null),
            new("libmpv-2.dll", null, "niezaładowana")
        };

        var resolved = SubEdit.Player.WinForms.Diagnostics.ProgramDiagnosticsCollector.ReadKnownLibraryFiles(unloaded);
        Assert.Equal(unloaded.Length, resolved.Count);

        foreach (var library in resolved)
        {
            Assert.False(string.IsNullOrWhiteSpace(library.Version), $"Expected non-empty version for {library.Name}");
            Assert.Contains(library.Details, new[] { "załadowana; metadane modułu", "dostarczona; metadane pliku" });
        }
    }

    [Fact]
    public void KeyI_TogglesPlaybackStatistics_OnlyWhenEditorIsHiddenOrFullScreen()
    {
        var settings = new AppSettings
        {
            TimeDisplayMode = TimeDisplayMode.Elapsed,
            Playback = new PlaybackSettings
            {
                VideoEngine = VideoEngineKind.Mpv,
                MpvOsdOverlayMode = MpvOsdOverlayMode.NativeGpu
            }
        };

        WithForm(settings, capabilityEngine: true, (form, engine, _, _) =>
        {
            var processCmdKey = typeof(Form1).GetMethod(
                "ProcessCmdKey",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            var msg = new Message();

            // 1. Przy widocznym edytorze klawisz I nie przełącza statystyk (trafia do edytora jako znak 'i')
            var handledWithEditor = (bool)processCmdKey.Invoke(form, [msg, Keys.I])!;
            Assert.False(handledWithEditor);
            Assert.False(engine.IsStatisticsOverlayVisible);

            // 2. Po wyłączeniu edytora klawisz I włącza statystyki, pozostawiając widoczny licznik czasu u góry
            Invoke(form, "UpdatePlaybackUi");
            Invoke(form, "ToggleEditor");
            var handledWithoutEditor = (bool)processCmdKey.Invoke(form, [msg, Keys.I])!;
            Assert.True(handledWithoutEditor);
            Assert.True(engine.IsStatisticsOverlayVisible);
            Assert.NotEqual(string.Empty, GetVideoOverlay(form).OsdText);

            // Ponowne naciśnięcie I wyłącza statystyki
            var handledToggleOff = (bool)processCmdKey.Invoke(form, [msg, Keys.I])!;
            Assert.True(handledToggleOff);
            Assert.False(engine.IsStatisticsOverlayVisible);
            Assert.NotEqual(string.Empty, GetVideoOverlay(form).OsdText);

            // 3. Ponowne włączenie statystyk w trybie bez edytora i powrót do edytora automatycznie chowa statystyki
            _ = (bool)processCmdKey.Invoke(form, [msg, Keys.I])!;
            Assert.True(engine.IsStatisticsOverlayVisible);
            Invoke(form, "ToggleEditor");
            Assert.False(engine.IsStatisticsOverlayVisible);
        });
    }

    [Fact]
    public void FlyleafPlaybackEngine_ToggleStatisticsOverlay_BuildsShowDebugSections() =>
        RunOnPersistentSta(() =>
        {
            using var engine = new FlyleafPlaybackEngine();
            Assert.False(engine.IsStatisticsOverlayVisible);
            Assert.Null(engine.GetDebugOverlayData(isFullScreen: false));

            engine.ToggleStatisticsOverlay();
            Assert.True(engine.IsStatisticsOverlayVisible);

            var data = engine.GetDebugOverlayData(isFullScreen: true);
            Assert.NotNull(data);
            Assert.Equal("Player", data.PlayerSection.Title);
            Assert.Equal("Audio", data.AudioSection.Title);
            Assert.Equal("Video", data.VideoSection.Title);
            Assert.Equal("Subtitles", data.SubtitlesSection.Title);
            Assert.Equal("Stats", data.StatsSection.Title);
            Assert.NotEmpty(data.PlayerSection.Rows);
            Assert.NotEmpty(data.StatsSection.Rows);

            engine.HideStatisticsOverlay();
            Assert.False(engine.IsStatisticsOverlayVisible);
        });

    [Fact]
    public void MpvPlaybackEngine_ToggleStatisticsOverlay_TogglesStateCleanly()
    {
        if (!MpvBootstrap.IsAvailable())
        {
            return;
        }

        using var engine = new MpvPlaybackEngine();
        Assert.False(engine.IsStatisticsOverlayVisible);

        engine.ToggleStatisticsOverlay();
        Assert.True(engine.IsStatisticsOverlayVisible);
        Assert.Null(engine.GetDebugOverlayData(isFullScreen: false));

        engine.HideStatisticsOverlay();
        Assert.False(engine.IsStatisticsOverlayVisible);
    }

    [Fact]
    public void ResolveTrackLanguage_UsesSharedFlyleafLanguageDatabaseAndBluRayClpi()
    {
        Assert.Equal("Polish", MpvPlaybackEngine.ResolveTrackLanguage("pol", null, null));
        Assert.Equal("French", MpvPlaybackEngine.ResolveTrackLanguage("fre", null, null));
        Assert.Equal("Norwegian Bokmål", MpvPlaybackEngine.ResolveTrackLanguage("nor", null, null));
        Assert.Null(MpvPlaybackEngine.ResolveTrackLanguage("und", null, null));

        var clpi = new Dictionary<int, BluRayClipStreamInfo>
        {
            [0x1100] = new(0x1100, 0x81, "spa")
        };
        Assert.Equal("Spanish", MpvPlaybackEngine.ResolveTrackLanguage("und", 0x1100, clpi));
    }

    [Fact]
    public void DetectAudioCodecVariant_IgnoresTrackTitleAndUsesOnlyCodecAndProfile()
    {
        Assert.Equal(
            AudioCodecVariant.None,
            MpvPlaybackEngine.DetectAudioCodecVariant("eac3", null, "ATSC A/52B (AC-3, E-AC-3)", "English Dolby Atmos 5.1"));
        Assert.Equal(
            AudioCodecVariant.Atmos,
            MpvPlaybackEngine.DetectAudioCodecVariant("eac3", "Dolby Digital Plus + Dolby Atmos", null, null));
        Assert.Equal(
            AudioCodecVariant.DtsHdMa,
            MpvPlaybackEngine.DetectAudioCodecVariant("dts", "DTS-HD MA", null, null));
    }

    [Fact]
    public void MpvAndFlyleaf_ProduceIdenticalNormalizedMediaMetadataAndFileProperties()
    {
        if (!MpvBootstrap.IsAvailable())
        {
            return;
        }

        var testFiles = new[]
        {
            @"H:\!TEST\Hydrozagadka.avi",
            @"H:\!TEST\Night of The Living Dead (1968).avi",
            @"H:\!TEST\mtn-noldme-cd1.avi",
            @"H:\!TEST\Bad.Boys.Ride.or.Die.2024.PLSUB.1080p.MA.WEB-DL.DDP5.1.Atmos.H.264-APEX.mkv",
            @"H:\!TEST\Shipwrecked.2026.2160p.iT.WEB-DL.DDP5.1.Atmos.DV.HDR.H.265-DRX.mkv",
            @"H:\!TEST\The.Silence.of.the.Lambs.1991.720p.BluRay.DTS.x264-AXED.mkv",
            @"H:\!TEST\Allegiant.2016.720p.BluRay.x264.6CH-Pahe.in\Allegiant.2016.720p.BluRay.x264.6CH-Pahe.in.mkv",
            @"H:\!TEST\file_example_MP4_1920_18MG.mp4",
            @"H:\!TEST\BDMV\STREAM\00302.m2ts",
            @"H:\!TEST\Starship_Troopers.vob",
            @"H:\!TEST\pfa-dwc.p3.bdrip.mkv"
        };

        var existingFiles = testFiles.Where(File.Exists).ToArray();
        if (existingFiles.Length == 0)
        {
            return;
        }

        RunOnPersistentSta(() =>
        {
            using var flyEngine = new FlyleafPlaybackEngine();
            using var mpvEngine = new MpvPlaybackEngine();

            foreach (var file in existingFiles)
            {
                flyEngine.Open(file);
                WaitReady(flyEngine);
                var flyMedia = flyEngine.MediaInfo;
                var flyFps = flyEngine.MediaFramesPerSecond;
                var flyProps = flyEngine.GetVideoFileProperties();
                Assert.NotNull(flyProps);
                var flyF9 = VideoFilePropertiesFormatter.FormatText(flyProps);

                mpvEngine.Open(file);
                WaitReady(mpvEngine);
                var mpvMedia = mpvEngine.MediaInfo;
                var mpvFps = mpvEngine.MediaFramesPerSecond;
                var mpvProps = mpvEngine.GetVideoFileProperties();
                Assert.NotNull(mpvProps);
                var mpvF9 = VideoFilePropertiesFormatter.FormatText(mpvProps);

                Assert.NotNull(flyMedia);
                Assert.NotNull(mpvMedia);
                Assert.Equal(flyMedia.VideoCodecName, mpvMedia.VideoCodecName);
                Assert.Equal(flyMedia.AviCodecId, mpvMedia.AviCodecId);
                Assert.Equal(flyMedia.VideoFourCc, mpvMedia.VideoFourCc);
                Assert.Equal(flyMedia.Width, mpvMedia.Width);
                Assert.Equal(flyMedia.Height, mpvMedia.Height);
                Assert.Equal(flyMedia.DisplayWidth, mpvMedia.DisplayWidth);
                Assert.Equal(flyMedia.DisplayHeight, mpvMedia.DisplayHeight);
                Assert.Equal(flyFps.HasValue, mpvFps.HasValue);
                if (flyFps.HasValue && mpvFps.HasValue)
                {
                    Assert.Equal(flyFps.Value, mpvFps.Value, 3);
                }

                Assert.Equal(flyEngine.AudioTracks.Count, mpvEngine.AudioTracks.Count);
                Assert.Equal(flyEngine.VideoTracks.Count, mpvEngine.VideoTracks.Count);
                Assert.Equal(flyEngine.EmbeddedSubtitleTracks.Count, mpvEngine.EmbeddedSubtitleTracks.Count);
                Assert.Equal(flyEngine.Chapters.Count, mpvEngine.Chapters.Count);
                Assert.Equal(flyF9, mpvF9);

                flyEngine.Close();
                mpvEngine.Close();
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmbeddedSrt_MultilineStylesReachTheSharedOverlay(bool useMpv) => RunOnPersistentSta(() =>
    {
        // Allow Flyleaf to load its full FFmpeg profile before mpv's metadata probe.
        FlyleafBootstrap.EnsureInitialized();
        using IPlaybackEngine engine = useMpv
            ? new MpvPlaybackEngine(videoDecodingModeProvider: () => VideoDecodingMode.Software)
            : new FlyleafPlaybackEngine(videoDecodingModeProvider: () => VideoDecodingMode.Software);
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "multiline-italics.mkv");
        engine.Open(path);
        WaitReady(engine);
        Assert.True(engine.AreTracksReady);
        Assert.True(engine.SelectEmbeddedSubtitleTrack(Assert.Single(engine.EmbeddedSubtitleTracks).Id));
        engine.Play();
        var source = Assert.IsAssignableFrom<IEmbeddedTextSubtitleSource>(engine);
        var lines = WaitForSubtitle("Drugi");

        Assert.Equal(2, lines.Count);
        Assert.Collection(lines[0].Runs,
            run => Assert.Equal(("Pierwszy", SubtitleTextStyle.Italic), (run.Text, run.Style)));
        Assert.Collection(lines[1].Runs,
            run => Assert.Equal(("Drugi", SubtitleTextStyle.Italic), (run.Text, run.Style)),
            run => Assert.Equal((" bold", SubtitleTextStyle.Bold | SubtitleTextStyle.Underline), (run.Text, run.Style)));

        if (useMpv)
        {
            var state = CreateSampleOverlayState("", "", new SubtitleCue(0, 0, lines));
            var nativeLines = MpvPlaybackEngine.BuildAssOverlayPayload(state).Split('\n');
            Assert.Matches(@"\\i1[^}]*}Pierwszy", Assert.Single(nativeLines, line => line.Contains("Pierwszy")));
            var secondLine = Assert.Single(nativeLines, line => line.Contains("Drugi"));
            Assert.Matches(@"\\i1[^}]*}Drugi", secondLine);
            Assert.Matches(@"\\b1\\i0\\u1[^}]*} bold", secondLine);
        }

        var nextCue = Assert.Single(WaitForSubtitle("Następny"));
        Assert.Equal(SubtitleTextStyle.None, Assert.Single(nextCue.Runs).Style);

        IReadOnlyList<SubtitleLine> WaitForSubtitle(string expected)
        {
            string? text = null;
            Assert.True(SpinWait.SpinUntil(() =>
            {
                Application.DoEvents();
                text = source.CurrentEmbeddedSubtitleText;
                return text?.Contains(expected, StringComparison.Ordinal) == true;
            }, TimeSpan.FromSeconds(5)), $"No subtitle '{expected}' from {engine.GetType().Name}: {text}");
            return SubtitleMarkup.ParseLines(text!);
        }
    });

    private static readonly System.Collections.Concurrent.BlockingCollection<(Action Work, TaskCompletionSource<bool> Tcs)> PersistentStaQueue = new();
    private static readonly Thread PersistentStaThread = StartPersistentStaThread();

    private static Thread StartPersistentStaThread()
    {
        var thread = new Thread(() =>
        {
            foreach (var (work, tcs) in PersistentStaQueue.GetConsumingEnumerable())
            {
                try
                {
                    work();
                    tcs.SetResult(true);
                }
                catch (Exception ex)
                {
                    tcs.SetException(ex);
                }
            }
        })
        {
            IsBackground = true,
            Name = "FlyleafPersistentTestSta"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return thread;
    }

    internal static void RunOnPersistentSta(Action action)
    {
        _ = PersistentStaThread;
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        PersistentStaQueue.Add((action, tcs));
        tcs.Task.GetAwaiter().GetResult();
    }

    private static void WaitReady(IPlaybackEngine engine)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!engine.AreTracksReady && sw.ElapsedMilliseconds < 8000)
        {
            Application.DoEvents();
            Thread.Sleep(15);
        }
    }

    private static NativeVideoOverlayState CreateSampleOverlayState(
        string osdText,
        string playbackText,
        SubtitleCue? cue,
        bool transparentSubtitles = true) =>
        new(
            CanvasSize: new Size(1280, 720),
            VideoSourceSize: new Size(1920, 1080),
            DeviceDpi: 96,
            OsdText: osdText,
            PlaybackText: playbackText,
            VolumeText: string.Empty,
            OsdFontSize: 16,
            OsdTextColor: Color.Gainsboro,
            OsdBackgroundColor: Color.FromArgb(24, 30, 36),
            OsdBackgroundTransparencyPercent: 50,
            OsdBorderColor: Color.FromArgb(36, 42, 46),
            OsdBorderThickness: 1,
            SubtitleCue: cue,
            TransparentSubtitles: transparentSubtitles,
            SubtitleFontName: "Arial",
            SubtitleFontSize: 42,
            SubtitleFontBold: false,
            SubtitleFontSizeMode: SubtitleFontSizeMode.RelativeToWindow,
            MinimumSubtitleFontSize: 8,
            SubtitleTextColor: Color.White,
            SubtitleBackgroundColor: Color.Black,
            SubtitleBackgroundTransparencyPercent: 25,
            SubtitleOutlineColor: Color.Black,
            SubtitleOutlineThickness: 2,
            SubtitleAlignment: SubtitleAlignment.BottomCenter,
            SubtitleMarginLeft: 0,
            SubtitleMarginRight: 0,
            SubtitleMarginTop: 20,
            SubtitleMarginBottom: 15,
            PositionSubtitlesRelativeToVideoFrame: true,
            VideoVerticalOffset: 0,
            AdjustLineWidthToScreen: true);

    private static EditorOptionsDialog CreateOptionsDialog(AppSettings s) =>
        new(
            s.Editor,
            s.Editing,
            s.SubtitlePlayback,
            s.Playback,
            s.InformationOsd,
            s.SubtitleFontName,
            s.SubtitleFontSize,
            s.SubtitleFontBold,
            s.SubtitleFontSizeMode,
            s.MinimumSubtitleFontSize,
            s.SubtitleTextColorArgb,
            s.SubtitleBackgroundColorArgb,
            s.SubtitleBackgroundTransparencyPercent,
            s.SubtitleOutlineColorArgb,
            s.SubtitleOutlineThickness,
            s.SubtitleAlignment,
            s.SubtitleMarginLeft,
            s.SubtitleMarginRight,
            s.SubtitleMarginTop,
            s.SubtitleMarginBottom,
            s.PositionSubtitlesRelativeToVideoFrame,
            s.LastOptionsTabIndex);

    private static AppSettings GetSettings(Form1 form) =>
        (AppSettings)typeof(Form1).GetField("_settings", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;

    private static VideoOverlayForm GetVideoOverlay(Form1 form) =>
        (VideoOverlayForm)typeof(Form1).GetField("_videoOverlay", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;

    private static object? Invoke(Form1 form, string name, params object?[] args) =>
        typeof(Form1).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(form, args);

    private static void WithForm(
        AppSettings settings,
        bool capabilityEngine,
        Action<Form1, FakeMpvCapableEngine, PortableSettingsStore, string> action)
    {
        SubtitleDialogLayoutTests.Sta(() =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "SubEditMpvTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var store = new PortableSettingsStore(directory);
                store.TrySave(settings);
                var engine = new FakeMpvCapableEngine { RequiresM2tsNearEndSeekGuard = !capabilityEngine };
                using var form = new Form1(settings, store, new FakeEngineFactory(engine));
                _ = form.Handle;
                try
                {
                    action(form, engine, store, directory);
                }
                finally
                {
                    if (!form.IsDisposed)
                    {
                        form.Close();
                    }
                }
            }
            finally
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        });
    }

    private sealed class FakeEngineFactory(IPlaybackEngine engine) : IPlaybackEngineFactory
    {
        public IPlaybackEngine CreateEngine(
            Control? dispatcher,
            int initialVolume,
            Func<VideoDecodingMode> videoDecodingModeProvider) => engine;

        public IVideoHost CreateVideoHost(
            Panel container,
            IPlaybackEngine playbackEngine,
            ContextMenuStrip contextMenu) => new FakeVideoHost(container);
    }

    private sealed class FakeVideoHost : IVideoHost
    {
        private readonly Control _host = new() { Dock = DockStyle.Fill };

        public FakeVideoHost(Panel container)
        {
            container.Controls.Add(_host);
        }

        public event EventHandler? VideoResized
        {
            add { }
            remove { }
        }

        public Control HostControl => _host;
        public void ApplyVerticalOffset(int elevation) { }
        public void ApplyHorizontalOffset(int offset) { }
        public void ApplyZoom(int zoomPercent) { }
        public void ShowContextMenuCentered() { }
        public void Focus() => _host.Focus();
        public void RegisterFileDrop(DragEventHandler dragEnter, DragEventHandler dragDrop) { }
        public void Dispose() => _host.Dispose();
    }

    private sealed class FakeMpvCapableEngine :
        IPlaybackEngine,
        IEmbeddedTextSubtitleSource,
        INativeVideoOverlayRenderer,
        IVideoRenderingProfileControl,
        IPlaybackEngineCapabilities
    {
        public event EventHandler<PlaybackEndedEventArgs>? PlaybackEnded { add { } remove { } }
        public event EventHandler? MediaInfoChanged { add { } remove { } }
        public event EventHandler? TracksReady { add { } remove { } }
        public event EventHandler? StateChanged { add { } remove { } }
        public event EventHandler? EmbeddedSubtitleTextChanged { add { } remove { } }

        public long SessionId { get; private set; }
        public bool IsMediaOpen { get; private set; }
        public bool AreTracksReady => IsMediaOpen;
        public PlaybackState State { get; private set; } = PlaybackState.Stopped;
        public long PositionMilliseconds { get; private set; }
        public long DurationMilliseconds { get; set; } = 100_000;
        public double? MediaFramesPerSecond => 23.976;
        public PlaybackMediaInfo? MediaInfo => IsMediaOpen
            ? new PlaybackMediaInfo(true, 1920, 1080, 1920, 1080, "H.264", string.Empty, true)
            : null;
        public IReadOnlyList<PlaybackAudioTrack> AudioTracks => [];
        public int? ActiveAudioTrackId => null;
        public IReadOnlyList<PlaybackVideoTrack> VideoTracks => [];
        public int? ActiveVideoTrackId => null;
        public IReadOnlyList<PlaybackSubtitleTrack> EmbeddedSubtitleTracks => [];
        public int? ActiveEmbeddedSubtitleTrackId => null;
        public string? CurrentEmbeddedSubtitleText => null;
        public IReadOnlyList<PlaybackChapter> Chapters => [];
        public int? ActiveChapterIndex => null;
        public int VolumePercent { get; set; } = 100;
        public double Speed { get; set; } = 1.0;

        public bool RequiresM2tsNearEndSeekGuard { get; set; }
        public bool IsStatisticsOverlayVisible { get; private set; }
        public int InPlaceDecodeSwitchCount { get; private set; }
        public List<MpvGpuProfile> AppliedRenderingProfiles { get; } = [];

        public bool TryApplyRenderingProfile(MpvGpuProfile profile)
        {
            AppliedRenderingProfiles.Add(profile);
            return true;
        }
        public NativeVideoOverlayState? LastNativeOverlayState { get; private set; }
        public int ClearNativeOverlayCount { get; private set; }

        public bool TryApplyVideoDecodingModeInPlace()
        {
            InPlaceDecodeSwitchCount++;
            return true;
        }

        public void ToggleStatisticsOverlay() =>
            IsStatisticsOverlayVisible = !IsStatisticsOverlayVisible;

        public void HideStatisticsOverlay() =>
            IsStatisticsOverlayVisible = false;

        public PlaybackDebugOverlayData? GetDebugOverlayData(bool isFullScreen) => null;

        public void UpdateNativeOverlay(NativeVideoOverlayState state) =>
            LastNativeOverlayState = state;

        public void ClearNativeOverlay()
        {
            ClearNativeOverlayCount++;
            LastNativeOverlayState = null;
        }

        public void Open(string mediaPath)
        {
            SessionId++;
            IsMediaOpen = true;
            State = PlaybackState.Stopped;
        }

        public void Play() => State = PlaybackState.Playing;
        public void Pause() => State = PlaybackState.Paused;
        public void Stop()
        {
            State = PlaybackState.Stopped;
            PositionMilliseconds = 0;
        }

        public void Close()
        {
            IsMediaOpen = false;
            State = PlaybackState.Stopped;
            PositionMilliseconds = 0;
        }

        public void Seek(long milliseconds, bool forward = false) => PositionMilliseconds = milliseconds;
        public void SeekPrecise(long milliseconds) => PositionMilliseconds = milliseconds;
        public void SeekToEnd(long safePositionMilliseconds)
        {
            PositionMilliseconds = safePositionMilliseconds;
            State = PlaybackState.Ended;
        }
        public void StepFrameForward() => PositionMilliseconds += 42;
        public void StepFrameBackward() => PositionMilliseconds = Math.Max(0, PositionMilliseconds - 42);
        public void SetVolume(int volumePercent) { }
        public bool SelectAudioTrack(int trackId) => false;
        public bool SelectVideoTrack(int trackId) => false;
        public bool SelectEmbeddedSubtitleTrack(int? trackId) => false;
        public void SelectChapter(int chapterIndex) { }
        public VideoFileProperties? GetVideoFileProperties() => null;
        public void Dispose() => Close();
    }
}
