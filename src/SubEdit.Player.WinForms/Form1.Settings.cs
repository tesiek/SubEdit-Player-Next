using System.ComponentModel;
using System.Diagnostics;
using SubEdit.Player.Core.Configuration;
using SubEdit.Player.WinForms.Playback;

namespace SubEdit.Player.WinForms;

public partial class Form1
{
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Func<IWin32Window, bool>? ConfirmVideoEngineRestartOverride { get; set; }

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Action? RestartApplicationOverride { get; set; }

    private void ShowEditorOptionsDialog()
    {
        _pendingEngineRestart = false;
        using var dialog = new EditorOptionsDialog(
            _settings.Editor,
            _settings.Editing,
            _settings.SubtitlePlayback,
            _settings.Playback,
            _settings.InformationOsd,
            _settings.SubtitleFontName,
            _settings.SubtitleFontSize,
            _settings.SubtitleFontBold,
            _settings.SubtitleFontSizeMode,
            _settings.MinimumSubtitleFontSize,
            _settings.SubtitleTextColorArgb,
            _settings.SubtitleBackgroundColorArgb,
            _settings.SubtitleBackgroundTransparencyPercent,
            _settings.SubtitleOutlineColorArgb,
            _settings.SubtitleOutlineThickness,
            _settings.SubtitleAlignment,
            _settings.SubtitleMarginLeft,
            _settings.SubtitleMarginRight,
            _settings.SubtitleMarginTop,
            _settings.SubtitleMarginBottom,
            _settings.PositionSubtitlesRelativeToVideoFrame,
            _settings.LastOptionsTabIndex);
        dialog.ApplyRequested += (_, _) => ApplyOptions(dialog);
        dialog.ShowForOwner(this);
        RememberOptionsTab(dialog.SelectedTabIndex);
        if (_pendingEngineRestart)
        {
            _pendingEngineRestart = false;
            RestartApplicationForEngineChange();
        }
    }

    internal void ApplyOptions(EditorOptionsDialog dialog)
    {
        var previousDecodingMode = _settings.Playback.VideoDecodingMode;
        _settings.Editor = dialog.CreateEditorSettings();
        _settings.Editing = dialog.CreateEditingSettings();
        _settings.SubtitlePlayback = dialog.CreateSubtitlePlaybackSettings();
        _settings.Playback.UserSeekBackwardSeconds = dialog.SelectedUserSeekBackwardSeconds;
        _settings.Playback.UserSeekForwardSeconds = dialog.SelectedUserSeekForwardSeconds;
        _settings.Playback.ShowSeekBarHoverPreview = dialog.SelectedShowSeekBarHoverPreview;
        _settings.Playback.PauseWhileDraggingSeekBar = dialog.SelectedPauseWhileDraggingSeekBar;
        _seekSlider.ShowHoverPreview = _settings.Playback.ShowSeekBarHoverPreview;
        _settings.Playback.PauseOnMinimize = dialog.SelectedPauseOnMinimize;
        _settings.Playback.PauseWhenDialogDisplayed = dialog.SelectedPauseWhenDialogDisplayed;
        _settings.Playback.PauseOnDeactivate = dialog.SelectedPauseOnDeactivate;
        _settings.Playback.ExitFullscreenWhenPlaybackEnds = dialog.SelectedExitFullscreenWhenPlaybackEnds;
        _settings.Playback.VideoDecodingMode = dialog.SelectedVideoDecodingMode;
        _settings.Playback.MpvOsdOverlayMode = dialog.SelectedMpvOsdOverlayMode;
        ApplyVideoRenderingProfile(dialog);
        _settings.InformationOsd = dialog.CreateInformationOsdSettings();
        _settings.SubtitleFontName = dialog.SelectedSubtitleFontName;
        _settings.SubtitleFontSize = dialog.SelectedSubtitleFontSize;
        _settings.SubtitleFontBold = dialog.SelectedSubtitleFontBold;
        _settings.SubtitleFontSizeMode = dialog.SelectedSubtitleFontSizeMode;
        _settings.MinimumSubtitleFontSize = dialog.SelectedMinimumSubtitleFontSize;
        _settings.SubtitleTextColorArgb = dialog.SelectedSubtitleTextColor.ToArgb();
        _settings.SubtitleBackgroundColorArgb = dialog.SelectedSubtitleBackgroundColor.ToArgb();
        _settings.SubtitleBackgroundTransparencyPercent = dialog.SelectedSubtitleBackgroundTransparencyPercent;
        _settings.SubtitleOutlineColorArgb = dialog.SelectedSubtitleOutlineColor.ToArgb();
        _settings.SubtitleOutlineThickness = dialog.SelectedSubtitleOutlineThickness;
        _settings.SubtitleAlignment = dialog.SelectedSubtitleAlignment;
        _settings.SubtitleMarginLeft = dialog.SelectedSubtitleMarginLeft;
        _settings.SubtitleMarginRight = dialog.SelectedSubtitleMarginRight;
        _settings.SubtitleMarginTop = dialog.SelectedSubtitleMarginTop;
        _settings.SubtitleMarginBottom = dialog.SelectedSubtitleMarginBottom;
        _settings.PositionSubtitlesRelativeToVideoFrame = dialog.SelectedPositionSubtitlesRelativeToVideoFrame;
        _settings.LastOptionsTabIndex = dialog.SelectedTabIndex;

        if (previousDecodingMode != _settings.Playback.VideoDecodingMode &&
            _playback is IPlaybackEngineCapabilities capabilities &&
            capabilities.TryApplyVideoDecodingModeInPlace() &&
            _currentVideoPath is not null)
        {
            UpdateMediaDetails();
        }

        ApplyOverlaySettings();
        if (!CanShowInformationOsd())
        {
            ClearInformationOsd();
        }
        else
        {
            UpdateOverlayVisibility();
        }
        LayoutFullScreenControls();
        ApplyEditorSettings();
        RefreshSubtitleDocument();

        if (dialog.SelectedVideoEngine != _activeVideoEngine)
        {
            if (ConfirmVideoEngineRestart(dialog))
            {
                _settings.Playback.VideoEngine = dialog.SelectedVideoEngine;
                _pendingEngineRestart = true;
                if (dialog.Visible && dialog.DialogResult == DialogResult.None)
                {
                    dialog.DialogResult = DialogResult.OK;
                }
            }
            else
            {
                _pendingEngineRestart = false;
                _settings.Playback.VideoEngine = _activeVideoEngine;
                dialog.SetSelectedVideoEngine(_activeVideoEngine);
                if (dialog.Visible && dialog.DialogResult == DialogResult.OK)
                {
                    dialog.DialogResult = DialogResult.None;
                }
            }
        }
        else
        {
            _pendingEngineRestart = false;
            _settings.Playback.VideoEngine = _activeVideoEngine;
        }

        SaveSettingsOrShowWarning();
    }

    private void ApplyVideoRenderingProfile(EditorOptionsDialog dialog)
    {
        var previous = _settings.Playback.MpvGpuProfile;
        var selected = dialog.SelectedMpvGpuProfile;
        if (selected == previous)
        {
            return;
        }

        if (_playback is IVideoRenderingProfileControl renderer && !renderer.TryApplyRenderingProfile(selected))
        {
            dialog.SetSelectedMpvGpuProfile(previous);
            MessageBox.Show(dialog.Visible ? dialog : this,
                "Nie udało się zastosować profilu renderowania libmpv.",
                "SubEdit", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _settings.Playback.MpvGpuProfile = selected;
    }

    private bool ConfirmVideoEngineRestart(EditorOptionsDialog dialog)
    {
        IWin32Window owner = dialog.Visible ? dialog : this;
        if (ConfirmVideoEngineRestartOverride is { } customConfirm)
        {
            return customConfirm(owner);
        }

        using var restartDialog = new QuestionDialog(
            "Zmiana silnika odtwarzania wideo wymaga ponownego uruchomienia programu.\r\n" +
            "Czy zrestartować program teraz?",
            includeCancel: false,
            yesText: "OK",
            noText: "Anuluj");
        return restartDialog.ShowDialog(owner) == DialogResult.Yes;
    }

    private void RestartApplicationForEngineChange()
    {
        if (!ConfirmSubtitleChanges())
        {
            _settings.Playback.VideoEngine = _activeVideoEngine;
            SaveSettingsOrShowWarning();
            return;
        }

        _subtitleChangesConfirmedForRestart = true;
        SaveWindowSettings();
        if (RestartApplicationOverride is { } customRestart)
        {
            customRestart();
            Close();
            return;
        }

        try
        {
            var executablePath = Environment.ProcessPath ?? Application.ExecutablePath;
            if (!string.IsNullOrWhiteSpace(executablePath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = executablePath,
                    WorkingDirectory = AppContext.BaseDirectory,
                    UseShellExecute = true
                });
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to start new process for engine restart: {ex.Message}");
            _subtitleChangesConfirmedForRestart = false;
            _settings.Playback.VideoEngine = _activeVideoEngine;
            SaveSettingsOrShowWarning();
            MessageBox.Show(
                this,
                "Nie udało się ponownie uruchomić programu.",
                "SubEdit",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }

        Close();
    }

    private void ApplyOverlaySettings()
    {
        _videoOverlay.TransparentSubtitles = _transparentSubtitles;
        _videoOverlay.SubtitleFontName = _settings.SubtitleFontName;
        _videoOverlay.SubtitleFontSize = _settings.SubtitleFontSize;
        _videoOverlay.SubtitleFontBold = _settings.SubtitleFontBold;
        _videoOverlay.SubtitleFontSizeMode = _settings.SubtitleFontSizeMode;
        _videoOverlay.MinimumSubtitleFontSize = _settings.MinimumSubtitleFontSize;
        _videoOverlay.SubtitleTextColor = Color.FromArgb(_settings.SubtitleTextColorArgb);
        _videoOverlay.SubtitleBackgroundColor = Color.FromArgb(_settings.SubtitleBackgroundColorArgb);
        _videoOverlay.SubtitleBackgroundTransparencyPercent = _settings.SubtitleBackgroundTransparencyPercent;
        _videoOverlay.SubtitleOutlineColor = Color.FromArgb(_settings.SubtitleOutlineColorArgb);
        _videoOverlay.SubtitleOutlineThickness = _settings.SubtitleOutlineThickness;
        _videoOverlay.SubtitleAlignment = _settings.SubtitleAlignment;
        _videoOverlay.SubtitleMarginLeft = _settings.SubtitleMarginLeft;
        _videoOverlay.SubtitleMarginRight = _settings.SubtitleMarginRight;
        _videoOverlay.SubtitleMarginTop = _settings.SubtitleMarginTop;
        _videoOverlay.SubtitleMarginBottom = _settings.SubtitleMarginBottom;
        _videoOverlay.PositionSubtitlesRelativeToVideoFrame = _settings.PositionSubtitlesRelativeToVideoFrame;
        _videoOverlay.AdjustLineWidthToScreen = _settings.SubtitlePlayback.AdjustLineWidthToScreen;
        _videoOverlay.OsdFontSize = _settings.InformationOsd.FontSize;
        _videoOverlay.OsdTextColor = Color.FromArgb(_settings.InformationOsd.TextColorArgb);
        _videoOverlay.OsdBackgroundColor = Color.FromArgb(_settings.InformationOsd.BackgroundColorArgb);
        _videoOverlay.OsdBackgroundTransparencyPercent = _settings.InformationOsd.BackgroundTransparencyPercent;
        _videoOverlay.OsdBorderColor = Color.FromArgb(_settings.InformationOsd.BorderColorArgb);
        _videoOverlay.OsdBorderThickness = _settings.InformationOsd.BorderThickness;
    }

    private void RememberOptionsTab(int tabIndex)
    {
        if (_settings.LastOptionsTabIndex == tabIndex)
        {
            return;
        }

        _settings.LastOptionsTabIndex = tabIndex;
        SaveSettingsOrShowWarning();
    }

    private void SaveSettingsOrShowWarning()
    {
        if (_settingsStore.TrySave(_settings))
        {
            return;
        }

        MessageBox.Show(
            this,
            "Nie udało się zapisać ustawień w pliku SubEdit.Player.Next.json.",
            "SubEdit",
            MessageBoxButtons.OK,
            MessageBoxIcon.Warning);
    }

    private void ApplyEditorSettings()
    {
        _subtitleEditor.ApplyEditorSettings(_settings.Editor);
        ConfigureAutoSaveTimer();
    }
}
