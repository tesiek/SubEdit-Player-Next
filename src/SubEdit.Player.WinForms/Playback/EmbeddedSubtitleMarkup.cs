using System.Text;
using System.Text.RegularExpressions;

namespace SubEdit.Player.WinForms.Playback;

internal static class EmbeddedSubtitleMarkup
{
    private const string InlineStyles = "ibus";
    private static readonly Regex AssTokens = new(@"\{[^}]*\}|\\[Nnh{}]", RegexOptions.Compiled);

    // mpv separates simultaneous events with actual newlines. Within an event,
    // ASS uses \N or \n, across which the inline style remains active.
    public static string FromAssEvents(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var assEvent in text.Split('\n'))
        {
            var eventStart = result.Length;
            if (eventStart > 0)
            {
                result.Append('\n');
            }

            var styles = 0;
            var drawing = false;
            var hasText = false;
            var start = 0;
            foreach (var token in AssTokens.EnumerateMatches(assEvent))
            {
                AppendText(assEvent.AsSpan(start, token.Index - start));
                var value = assEvent.AsSpan(token.Index, token.Length);
                if (value[0] == '{')
                {
                    ApplyOverrides(value[1..^1], result, ref styles, ref drawing);
                }
                else
                {
                    AppendText(value[1] switch
                    {
                        'N' or 'n' => "\n",
                        'h' => " ",
                        _ => value[1..]
                    });
                }

                start = token.Index + token.Length;
            }

            AppendText(assEvent.AsSpan(start));
            if (hasText)
            {
                CloseStyles(result, styles);
            }
            else
            {
                result.Length = eventStart;
            }

            void AppendText(ReadOnlySpan<char> value)
            {
                if (!drawing)
                {
                    result.Append(value);
                    hasText |= !value.Trim().IsEmpty;
                }
            }
        }

        return result.ToString();
    }

    private static void ApplyOverrides(ReadOnlySpan<char> value, StringBuilder result, ref int styles, ref bool drawing)
    {
        // Skip arguments of unsupported commands (such as animations and clips).
        var depth = 0;
        var start = -1;
        for (var i = 0; i <= value.Length; i++)
        {
            if (i == value.Length || (depth == 0 && value[i] == '\\'))
            {
                if (start >= 0)
                {
                    ApplyOverride(value[start..i].Trim(), result, ref styles, ref drawing);
                }

                start = i + 1;
            }
            else if (value[i] == '(')
            {
                depth++;
            }
            else if (value[i] == ')' && depth > 0)
            {
                depth--;
            }
        }
    }

    private static void ApplyOverride(ReadOnlySpan<char> command, StringBuilder result, ref int styles, ref bool drawing)
    {
        if (command.IsEmpty)
        {
            return;
        }

        var style = InlineStyles.IndexOf(command[0]);
        if (style >= 0 && command.Length == 2 && command[1] is '0' or '1')
        {
            var bit = 1 << style;
            var enabled = command[1] == '1';
            if (enabled != ((styles & bit) != 0))
            {
                AppendStyleTag(result, command[0], enabled);
                styles ^= bit;
            }
        }
        else if (command[0] == 'r')
        {
            CloseStyles(result, styles);
            styles = 0;
        }
        else if (command[0] == 'p' && (command.Length == 1 || int.TryParse(command[1..], out _)))
        {
            drawing = !command[1..].Trim('0').IsEmpty;
        }
    }

    private static void CloseStyles(StringBuilder result, int styles)
    {
        for (var i = 0; i < InlineStyles.Length; i++)
        {
            if ((styles & (1 << i)) != 0)
            {
                AppendStyleTag(result, InlineStyles[i], enabled: false);
            }
        }
    }

    private static void AppendStyleTag(StringBuilder result, char tag, bool enabled) =>
        result.Append(enabled ? "<" : "</").Append(tag).Append('>');
}
