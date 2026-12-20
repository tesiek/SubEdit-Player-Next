using FlyleafLib.MediaFramework.MediaFrame;
using FlyleafLib.Plugins;

namespace SubEdit.Player.WinForms.Playback;

public sealed class SubEditTextSubtitleProvider : PluginBase, ISubtitlesRenderer
{
    public ISubtitlesRenderSession Open(SubtitlesRenderTrack track) => new TextSession();

    private sealed class TextSession : ISubtitlesTextRenderSession
    {
        public string ParseCue(string text, bool isAss, out List<SubStyle> styles)
        {
            styles = [];
            if (!isAss)
                return text;

            // FFmpeg exposes eight packet fields before the ASS Text field.
            var fields = text.Split(',', 9);
            return fields.Length == 9 ? EmbeddedSubtitleMarkup.FromAssEvents(fields[8].Trim()) : text;
        }

        public void Dispose() { }
    }
}
