using SubEdit.Player.Core.Configuration;

namespace SubEdit.Player.WinForms.Playback;

/// <summary>Optional support for changing the selected rendering profile during a session.</summary>
internal interface IVideoRenderingProfileControl
{
    bool TryApplyRenderingProfile(MpvGpuProfile profile);
}
