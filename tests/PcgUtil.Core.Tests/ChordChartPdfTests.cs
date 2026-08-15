using System.Text;
using PcgUtil.Core;
using Xunit;
using Xunit.Abstractions;

namespace PcgUtil.Core.Tests;

/// <summary>
/// The chord chart. The assertions worth having are about honesty — that a chord the
/// analysis doubted looks doubtful on the page, that a key it could not establish is not
/// printed as though it had been — and about the encoding, because a character outside
/// WinAnsi does not fail loudly, it prints as a question mark and looks like data.
/// </summary>
public class ChordChartPdfTests
{
    private readonly ITestOutputHelper _output;
    public ChordChartPdfTests(ITestOutputHelper output) => _output = output;

    private static SongSection Section(string name, double start, int bars, string key, double keyMatch,
                                       params (string Name, double Match)[] chords) =>
        new(name, start, bars, key, keyMatch, chords.Length,
            chords.Select(c => new SongChord(c.Name, c.Match)).ToList(), -3);

    private static SongProfile Profile(params SongSection[] sections) => new(
        Bpm: 126, BpmConfidence: 0.56, BarPhaseSeconds: 0.24, TuningCents: 0, DurationSeconds: 226,
        Sections: sections, Layers: Array.Empty<SongLayerEvidence>(),
        LowEndCorrelation: 0.13, Width: 19.8, HasLowHook: true, Warning: null);

    /// <summary>
    /// Everything the page draws, as text, the way a reader's eye gets it. The strings in the
    /// stream are WinAnsi, so the bytes that differ from Latin-1 are mapped back by hand —
    /// decoding as Latin-1 alone turns the dashes into invisible control characters and makes
    /// a correctly-encoded page look like it dropped them.
    /// </summary>
    private static string TextOf(byte[] pdf)
    {
        var raw = Encoding.Latin1.GetString(pdf)
            .Replace((char)0x85, '\u2026').Replace((char)0x96, '\u2013').Replace((char)0x97, '\u2014');
        var text = new StringBuilder();
        int at = 0;
        while ((at = raw.IndexOf('(', at)) >= 0)
        {
            int end = at + 1;
            while (end < raw.Length && (raw[end] != ')' || raw[end - 1] == '\\')) end++;
            text.Append(raw[(at + 1)..end]).Append('\n');
            at = end + 1;
        }
        return text.ToString();
    }

    /// <summary>Page objects, not the single /Pages node that lists them.</summary>
    private static int PageCount(byte[] pdf) =>
        System.Text.RegularExpressions.Regex.Matches(
            Encoding.Latin1.GetString(pdf), @"/Type\s*/Page(?!s)").Count;

    [Fact]
    public void A_chord_the_analysis_doubted_is_marked_on_the_page()
    {
        var pdf = ChordChartPdf.Render(Profile(
            Section("Verse", 0, 16, "A major", 0.85,
                ("A", 0.9), ("E", 0.88), ("F#m", 0.55), ("D", 0.85))), "Test Song");
        var text = TextOf(pdf);
        _output.WriteLine(text);

        // Confident chords print plainly; the doubtful one carries its question mark.
        Assert.Contains("\nA\n", text, StringComparison.Ordinal);
        Assert.Contains("F#m?", text, StringComparison.Ordinal);
        Assert.DoesNotContain("A?", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_character_the_page_prints_survives_the_encoding()
    {
        // The trap this pins: WinAnsi has no arrow, so "→" would have printed as "?" and read
        // as data rather than as a missing glyph. Anything the page emits must be in CP1252.
        var pdf = ChordChartPdf.Render(Profile(
            Section("Verse", 0, 16, "A major", 0.85, ("A", 0.9), ("E", 0.88)),
            Section("Chorus", 30.5, 16, "C# major", 0.82, ("C#", 0.9), ("G#", 0.88))),
            "It's My Life", "It's My Life - No Doubt.mp3");
        var text = TextOf(pdf);
        _output.WriteLine(text);

        Assert.Contains("Keys in order: A major – C# major.", text, StringComparison.Ordinal);
        Assert.Contains("·", text, StringComparison.Ordinal);          // middle dot, 0xB7
        Assert.Contains("—", text, StringComparison.Ordinal);          // em dash, 0x97

        // A question mark may only appear where a weak chord put it, or in the footer line
        // that explains the marker — never from a character the encoder could not carry.
        foreach (var line in text.Split('\n'))
        {
            if (!line.Contains('?')) continue;
            if (line.StartsWith("Heard from the recording", StringComparison.Ordinal)) continue;
            Assert.True(line.EndsWith('?') && line.Length <= 5,
                $"unexpected question mark in \"{line}\" — a character failed to encode");
        }
    }

    [Fact]
    public void A_key_the_analysis_could_not_establish_is_left_out_rather_than_asserted()
    {
        var pdf = ChordChartPdf.Render(Profile(
            Section("Verse", 0, 16, "A major", 0.85, ("A", 0.9)),
            Section("Bridge", 30.5, 8, "D# minor", 0.43, ("D#m", 0.7)),
            Section("Chorus", 46, 16, "C# major", 0.82, ("C#", 0.9))), "Test Song");
        var text = TextOf(pdf);
        _output.WriteLine(text);

        Assert.Contains("Keys in order: A major – C# major.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("D# minor", text, StringComparison.Ordinal);
        // The section itself still appears — only its unproven key is withheld.
        Assert.Contains("Bridge", text, StringComparison.Ordinal);
        Assert.Contains("D#m", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_song_in_one_key_says_so_plainly()
    {
        var pdf = ChordChartPdf.Render(Profile(
            Section("Verse", 0, 16, "A major", 0.85, ("A", 0.9)),
            Section("Chorus", 30.5, 16, "A major", 0.88, ("D", 0.9))), "Test Song");
        Assert.Contains("In A major throughout.", TextOf(pdf), StringComparison.Ordinal);
    }

    [Fact]
    public void An_unmeasurable_tempo_is_printed_as_a_warning_on_the_chart_itself()
    {
        var profile = Profile(Section("Verse", 0, 16, "A major", 0.85, ("A", 0.9)))
            with { Warning = "No convincing pulse — tempo, bars and chords are guesses." };
        var text = TextOf(ChordChartPdf.Render(profile, "Test Song"));
        _output.WriteLine(text);

        Assert.Contains("No convincing pulse", text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_delay_grid_lands_on_the_songs_own_tempo()
    {
        var text = TextOf(ChordChartPdf.Render(
            Profile(Section("Verse", 0, 16, "A major", 0.85, ("A", 0.9))) with { Bpm = 120 },
            "Test Song"));
        _output.WriteLine(text);

        Assert.Contains("500 ms", text, StringComparison.Ordinal);   // 1/4 at 120 BPM
        Assert.Contains("250 ms", text, StringComparison.Ordinal);   // 1/8
        Assert.Contains("1/8T", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_song_with_nothing_to_chart_says_so_instead_of_printing_an_empty_grid()
    {
        var empty = new SongProfile(0, 0, 0, 0, 3.2, Array.Empty<SongSection>(),
            Array.Empty<SongLayerEvidence>(), 0, 0, false, "Too short to analyse.");
        var text = TextOf(ChordChartPdf.Render(empty, "Fragment"));
        _output.WriteLine(text);

        Assert.Contains("Nothing to chart", text, StringComparison.Ordinal);
        Assert.Contains("Too short to analyse.", text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_same_song_always_produces_the_same_bytes()
    {
        // No dates and no file ids, so a chart can be diffed and cached.
        var profile = Profile(Section("Verse", 0, 16, "A major", 0.85, ("A", 0.9), ("E", 0.88)));
        Assert.Equal(ChordChartPdf.Render(profile, "Test Song", "x.mp3"),
                     ChordChartPdf.Render(profile, "Test Song", "x.mp3"));
    }

    [Fact]
    public void It_stays_on_one_page_however_many_sections_there_are()
    {
        // A stand gets one page. Sections past the fold are announced, not silently dropped.
        var many = Enumerable.Range(0, 40)
            .Select(i => Section($"Section {i + 1}", i * 30, 8, "A major", 0.85,
                                 ("A", 0.9), ("E", 0.88), ("F#m", 0.8), ("D", 0.85)))
            .ToArray();
        var pdf = ChordChartPdf.Render(Profile(many), "Long Song");
        var text = TextOf(pdf);

        _output.WriteLine($"{PageCount(pdf)} page(s)");
        Assert.Equal(1, PageCount(pdf));
        Assert.Contains("more sections than fit", text, StringComparison.Ordinal);
    }
}
