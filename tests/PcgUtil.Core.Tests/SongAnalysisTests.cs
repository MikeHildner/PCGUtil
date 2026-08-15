using PcgUtil.Core;
using Xunit;
using Xunit.Abstractions;

namespace PcgUtil.Core.Tests;

/// <summary>
/// The analysis engine, tested against audio the test builds itself. Synthesizing the signal
/// means the right answer is known exactly — this music is 126 BPM in A major playing a
/// four-bar loop because the test made it so — and it keeps the suite free of audio fixtures
/// the repo would otherwise have to carry.
/// </summary>
public class SongAnalysisTests
{
    private readonly ITestOutputHelper _output;

    public SongAnalysisTests(ITestOutputHelper output) => _output = output;

    private const int Rate = 22050;

    /// <summary>
    /// Builds a song: a chord loop of sine triads over a click track, at a chosen tempo.
    /// Crude, but it has the two properties the analysis relies on — a periodic percussive
    /// attack and a harmony that repeats every few bars.
    /// </summary>
    private static (short[] Left, short[] Right) Synthesize(
        string[] chordRoots, bool[] minor, double bpm = 126, int loops = 8)
    {
        double barSeconds = 60.0 / bpm * 4;
        int barSamples = (int)(barSeconds * Rate);
        int total = barSamples * chordRoots.Length * loops;
        var left = new short[total];
        var right = new short[total];
        var names = new[] { "C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B" };

        for (int bar = 0; bar < chordRoots.Length * loops; bar++)
        {
            int root = Array.IndexOf(names, chordRoots[bar % chordRoots.Length]);
            bool isMinor = minor[bar % minor.Length];
            int[] semitones = { root, root + (isMinor ? 3 : 4), root + 7 };
            for (int i = 0; i < barSamples; i++)
            {
                int at = bar * barSamples + i;
                if (at >= total) break;
                double t = i / (double)Rate;
                double value = 0;
                foreach (int semi in semitones)
                {
                    // Two octaves of each chord tone, so chroma sees a real harmonic spread.
                    double f3 = 220.0 * Math.Pow(2, (semi - 9) / 12.0);
                    value += Math.Sin(2 * Math.PI * f3 * t) * 0.18;
                    value += Math.Sin(2 * Math.PI * f3 * 2 * t) * 0.09;
                }
                // A click on every eighth note gives the tempo detector something to find.
                double beat = t * bpm / 60 * 2;
                double intoBeat = beat - Math.Floor(beat);
                if (intoBeat < 0.02) value += (1 - intoBeat / 0.02) * 0.5 * Math.Sin(2 * Math.PI * 3000 * t);
                short sample = (short)(Math.Clamp(value, -1, 1) * 12000);
                left[at] = sample;
                right[at] = sample;
            }
        }
        return (left, right);
    }

    [Fact]
    public void It_finds_the_tempo_it_was_given()
    {
        foreach (double bpm in new[] { 100.0, 126.0, 140.0 })
        {
            var (l, r) = Synthesize(new[] { "A", "E", "F#", "D" }, new[] { false, false, true, false }, bpm, 6);
            var profile = SongAnalysis.Analyse(l, r, Rate);
            _output.WriteLine($"asked {bpm}, measured {profile.Bpm} (confidence {profile.BpmConfidence})");
            Assert.InRange(profile.Bpm, bpm - 1.5, bpm + 1.5);
            Assert.True(profile.BpmConfidence > 0.15, "a click track should give a confident pulse");
        }
    }

    [Fact]
    public void It_names_the_key_the_chords_are_in()
    {
        var (l, r) = Synthesize(new[] { "A", "E", "F#", "D" }, new[] { false, false, true, false });
        var profile = SongAnalysis.Analyse(l, r, Rate);

        Assert.NotEmpty(profile.Sections);
        var key = profile.Sections[0].Key;
        _output.WriteLine($"key: {key}, journey: {string.Join(" -> ", profile.KeyJourney)}");
        // A-E-F#m-D is A major; its relative minor is the acceptable near miss.
        Assert.True(key.StartsWith("A major", StringComparison.Ordinal)
                 || key.StartsWith("F# minor", StringComparison.Ordinal), $"got {key}");
    }

    [Fact]
    public void It_finds_the_chord_loop_and_its_length()
    {
        var (l, r) = Synthesize(new[] { "A", "E", "F#", "D" }, new[] { false, false, true, false });
        var profile = SongAnalysis.Analyse(l, r, Rate);
        var section = profile.Sections[0];

        _output.WriteLine($"loop of {section.LoopBars}: "
            + string.Join(" · ", section.Chords.Select(c => $"{c.Name} ({c.Match:0.00})")));

        Assert.Equal(4, section.LoopBars);
        Assert.Equal(new[] { "A", "E", "F#m", "D" }, section.Chords.Select(c => c.Name));
        Assert.All(section.Chords, c => Assert.True(c.Match > 0.7, $"{c.Name} matched only {c.Match}"));
    }

    [Fact]
    public void A_two_chord_loop_is_reported_as_two_bars_not_four()
    {
        var (l, r) = Synthesize(new[] { "C", "G" }, new[] { false, false });
        var section = SongAnalysis.Analyse(l, r, Rate).Sections[0];
        Assert.Equal(2, section.LoopBars);
        Assert.Equal(new[] { "C", "G" }, section.Chords.Select(c => c.Name));
    }

    [Fact]
    public void Major_and_minor_are_told_apart()
    {
        var (major, _) = Synthesize(new[] { "C", "C" }, new[] { false, false });
        var (minor, _) = Synthesize(new[] { "C", "C" }, new[] { true, true });

        Assert.Equal("C", SongAnalysis.Analyse(major, major, Rate).Sections[0].Chords[0].Name);
        Assert.Equal("Cm", SongAnalysis.Analyse(minor, minor, Rate).Sections[0].Chords[0].Name);
    }

    [Fact]
    public void A_track_with_no_pulse_says_so_rather_than_inventing_a_tempo()
    {
        // Steady tone, no attacks: there is no tempo to find, and claiming one would be noise.
        int n = Rate * 20;
        var flat = new short[n];
        for (int i = 0; i < n; i++)
            flat[i] = (short)(Math.Sin(2 * Math.PI * 440 * i / Rate) * 8000);

        var profile = SongAnalysis.Analyse(flat, flat, Rate);
        _output.WriteLine($"confidence {profile.BpmConfidence}, warning: {profile.Warning}");
        Assert.True(profile.BpmConfidence < 0.5);
        if (profile.BpmConfidence < 0.15) Assert.NotNull(profile.Warning);
    }

    [Fact]
    public void Audio_too_short_to_judge_is_refused_politely()
    {
        var tiny = new short[Rate];   // one second
        var profile = SongAnalysis.Analyse(tiny, tiny, Rate);
        Assert.Empty(profile.Sections);
        Assert.NotNull(profile.Warning);
        Assert.Equal(1.0, profile.DurationSeconds, 1);
    }

    [Fact]
    public void The_delay_grid_follows_the_measured_tempo()
    {
        var (l, r) = Synthesize(new[] { "A", "E" }, new[] { false, false }, 120, 6);
        var profile = SongAnalysis.Analyse(l, r, Rate);
        // At 120 BPM a quarter note is 500 ms; the measured tempo may differ by a hair.
        Assert.InRange(profile.DelayGrid["1/4"], 490, 510);
        Assert.InRange(profile.DelayGrid["1/8"], 245, 255);
    }

    [Fact]
    public void A_bass_free_mix_is_reported_as_having_no_low_hook()
    {
        // Nothing below A3: no bass part for a bass layer to double.
        var (l, r) = Synthesize(new[] { "A", "E" }, new[] { false, false });
        var profile = SongAnalysis.Analyse(l, r, Rate);
        var low = profile.Layers.First();
        _output.WriteLine($"{low.Band}: {low.LevelDb} dB, present {low.Present}, hook {profile.HasLowHook}");

        Assert.Contains("Low end", low.Band, StringComparison.Ordinal);
        Assert.False(profile.HasLowHook, "there is no bass part to double");
        Assert.False(low.Present);
        // The midrange, where these chords actually live, must not be called absent.
        Assert.True(profile.Layers.Any(l => l.Present), "something in the mix must register");
    }

    [Fact]
    public void A_section_sitting_on_one_chord_says_it_once()
    {
        var (l, r) = Synthesize(new[] { "D" }, new[] { true }, 126, 40);
        var section = SongAnalysis.Analyse(l, r, Rate).Sections[0];
        _output.WriteLine($"loop {section.LoopBars}: {string.Join(" ", section.Chords.Select(c => c.Name))}");

        Assert.Equal(1, section.LoopBars);
        Assert.Equal(new[] { "Dm" }, section.Chords.Select(c => c.Name));
    }
}
