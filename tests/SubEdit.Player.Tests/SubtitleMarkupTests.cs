using System.Drawing;
using SubEdit.Player.WinForms;
using SubEdit.Player.WinForms.Playback;
using Xunit;

namespace SubEdit.Player.Tests;

public sealed class SubtitleMarkupTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MultilineItalicSurvivesSrtAndMicroDvdConversion(bool useMicroDvd)
    {
        const string srt = "1312\n01:59:07,816 --> 01:59:10,444\n<i>Teraz tym bardziej\nchciałbym go poznać.</i>";
        var text = useMicroDvd ? SubtitleFormatConverter.ConvertSrtToMicroDvd(srt, 24) : srt;
        var document = SubtitleDocument.Parse(text, 24);
        var cue = Assert.Single(document.Cues);
        Assert.Collection(cue.Lines,
            line => Assert.Equal(("Teraz tym bardziej", SubtitleTextStyle.Italic), Run(line)),
            line => Assert.Equal(("chciałbym go poznać.", SubtitleTextStyle.Italic), Run(line)));
        if (useMicroDvd)
        {
            var exported = SrtSubtitleExporter.Export(document);
            var roundTrip = Assert.Single(SubtitleDocument.Parse(exported, 24).Cues);
            Assert.Equal(cue.Lines.Select(Run), roundTrip.Lines.Select(Run));
        }
    }

    [Fact]
    public void ExplicitStylesCoverOnlyTheirOwnTextAcrossLines()
    {
        var lines = SubtitleMarkup.ParseLines("Bez stylu <i>A\nB\nC</i> i <b><u>D\nE</u></b>\n<i>F</i>\nG");
        Assert.Equal(
            new (string, SubtitleTextStyle)[]
            {
                ("Bez stylu ", SubtitleTextStyle.None), ("A", SubtitleTextStyle.Italic),
                ("B", SubtitleTextStyle.Italic), ("C", SubtitleTextStyle.Italic),
                (" i ", SubtitleTextStyle.None), ("D", SubtitleTextStyle.Bold | SubtitleTextStyle.Underline),
                ("E", SubtitleTextStyle.Bold | SubtitleTextStyle.Underline),
                ("F", SubtitleTextStyle.Italic), ("G", SubtitleTextStyle.None)
            },
            lines.SelectMany(line => line.Runs).Select(run => (run.Text, run.Style)));
    }

    [Theory]
    [InlineData("{172951}{173034}<i>Jest w niebezpieczeństwie,|a ja nie mogę go ocalić.",
        "Jest w niebezpieczeństwie,", "a ja nie mogę go ocalić.", (int)SubtitleTextStyle.Italic)]
    [InlineData("{171376}{171439}<b>Teraz tym bardziej|chciałbym go poznać.</i>",
        "Teraz tym bardziej", "chciałbym go poznać.", (int)SubtitleTextStyle.Bold)]
    public void UnclosedOrMismatchedMicroDvdTagsApplyOnlyToTheirOwnLine(
        string text, string first, string second, int style)
    {
        var cue = Assert.Single(SubtitleDocument.Parse(text, 24).Cues);
        Assert.Equal([(first, (SubtitleTextStyle)style), (second, SubtitleTextStyle.None)], cue.Lines.Select(Run));
    }

    [Theory]
    [InlineData("<i>A<i>B</i>C\nD</i>E", true)]
    [InlineData("<i>A<i>B</i>C\nDE", false)]
    public void ClosingInnerPairDoesNotClearOuterStyle(string text, bool outerIsPaired)
    {
        var lines = SubtitleMarkup.ParseLines(text);
        Assert.Equal("ABC", string.Concat(lines[0].Runs.Select(run => run.Text)));
        Assert.All(lines[0].Runs, run => Assert.Equal(SubtitleTextStyle.Italic, run.Style));
        if (outerIsPaired)
        {
            Assert.Collection(lines[1].Runs,
                run => Assert.Equal(("D", SubtitleTextStyle.Italic), (run.Text, run.Style)),
                run => Assert.Equal(("E", SubtitleTextStyle.None), (run.Text, run.Style)));
        }
        else
        {
            Assert.Equal(("DE", SubtitleTextStyle.None), Run(lines[1]));
        }
    }

    [Theory]
    [InlineData("<i>A</b>\nB", (int)SubtitleTextStyle.Italic)]
    [InlineData("<b>A</u>\nB", (int)SubtitleTextStyle.Bold)]
    [InlineData("<u>A</i>\nB", (int)SubtitleTextStyle.Underline)]
    public void MismatchedCloserDoesNotEndOrExtendAnotherStyle(string text, int style)
    {
        var lines = SubtitleMarkup.ParseLines(text);
        Assert.Equal([("A", (SubtitleTextStyle)style), ("B", SubtitleTextStyle.None)], lines.Select(Run));
    }

    [Theory]
    [InlineData("<i><b><u>A\nB</u></i>\nC", (int)(SubtitleTextStyle.Italic | SubtitleTextStyle.Underline))]
    [InlineData("<b><u><i>A\nB</i></b>\nC", (int)(SubtitleTextStyle.Bold | SubtitleTextStyle.Italic))]
    [InlineData("<u><i><b>A\nB</b></u>\nC", (int)(SubtitleTextStyle.Underline | SubtitleTextStyle.Bold))]
    public void EachStyleMustHaveItsOwnClosingTagToContinue(string text, int secondLineStyle)
    {
        var lines = SubtitleMarkup.ParseLines(text);
        Assert.Equal(
            [("A", SubtitleTextStyle.Italic | SubtitleTextStyle.Bold | SubtitleTextStyle.Underline),
             ("B", (SubtitleTextStyle)secondLineStyle), ("C", SubtitleTextStyle.None)],
            lines.Select(Run));
    }

    [Fact]
    public void UnclosedStyleDoesNotCarryToNextCue()
    {
        const string srt = "1\n00:00:00,000 --> 00:00:01,000\n<i>A\nB\n\n2\n00:00:02,000 --> 00:00:03,000\nC</i>";
        var cues = SubtitleDocument.Parse(srt, 24).Cues;
        Assert.Equal(2, cues.Count);
        Assert.Equal([("A", SubtitleTextStyle.Italic), ("B", SubtitleTextStyle.None)], cues[0].Lines.Select(Run));
        Assert.Equal(("C", SubtitleTextStyle.None), Run(Assert.Single(cues[1].Lines)));
    }

    [Fact]
    public void MicroDvdAndLegacyMarkersRetainTheirScopeAndOptions()
    {
        const string source = "{Y:b}{P:12,34}{y:i}A|/B|C";
        var cue = SubtitleMarkup.ParseCue(source, default);
        Assert.Equal(new Point(12, 34), cue.Position);
        Assert.Equal(
            [("A", SubtitleTextStyle.Italic), ("B", SubtitleTextStyle.Bold | SubtitleTextStyle.Italic), ("C", SubtitleTextStyle.Bold)],
            cue.Lines.Select(Run));

        var options = SubtitleRenderOptions.Default with { InterpretMicroDvdControlCodes = false, ItalicLinesStartingWithSlash = false };
        Assert.Equal(
            [("{Y:b}{P:12,34}{y:i}A", SubtitleTextStyle.None), ("/B", SubtitleTextStyle.None), ("C", SubtitleTextStyle.None)],
            SubtitleMarkup.ParseCue(source, default, options).Lines.Select(Run));
    }

    [Fact]
    public void EmbeddedAssResetsBetweenEventsAndIgnoresGeometryAndDrawing()
    {
        var markup = EmbeddedSubtitleMarkup.FromAssEvents(
            "{\\pos(50,80)\\i1}A\\NB\n{\\p1}m 0 0 l 3 3{\\p0}\n{\\t(0,10,\\i1)\\b1\\u1}C{\\r}D");
        var lines = SubtitleMarkup.ParseLines(markup);
        Assert.Equal(3, lines.Count);
        Assert.Equal(("A", SubtitleTextStyle.Italic), Run(lines[0]));
        Assert.Equal(("B", SubtitleTextStyle.Italic), Run(lines[1]));
        Assert.Collection(lines[2].Runs,
            run => Assert.Equal(("C", SubtitleTextStyle.Bold | SubtitleTextStyle.Underline), (run.Text, run.Style)),
            run => Assert.Equal(("D", SubtitleTextStyle.None), (run.Text, run.Style)));
    }

    private static (string Text, SubtitleTextStyle Style) Run(SubtitleLine line)
    {
        var run = Assert.Single(line.Runs);
        return (run.Text, run.Style);
    }
}
