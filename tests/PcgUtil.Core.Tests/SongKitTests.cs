using PcgUtil.Core;
using Xunit;
using Xunit.Abstractions;

namespace PcgUtil.Core.Tests;

/// <summary>
/// The suggestion layer, against a real file. Assertions are about the shape of the advice —
/// that a role only offers programs that could plausibly play it, that a layer nothing
/// measured is off and says so — rather than about which patch wins, because the ranking is
/// a starting point the player is expected to overrule.
/// </summary>
public class SongKitTests
{
    private readonly ITestOutputHelper _output;
    public SongKitTests(ITestOutputHelper output) => _output = output;

    /// <summary>A profile shaped like a full band mix: bass, midrange and top all present.</summary>
    private static SongProfile FullMix(bool hasBass = true, double growl = -13) => new(
        Bpm: 126, BpmConfidence: 0.56, BarPhaseSeconds: 0.24, TuningCents: 0, DurationSeconds: 226,
        Sections: new[]
        {
            new SongSection("Section 1", 0, 16, "A major", 0.85, 4,
                new[] { new SongChord("A", 0.9), new SongChord("E", 0.88),
                        new SongChord("F#m", 0.8), new SongChord("D", 0.85) }, -5),
        },
        Layers: new[]
        {
            new SongLayerEvidence("Low end 55–250 Hz", 13.4, -5.9, growl, hasBass, "Round and sub-forward."),
            new SongLayerEvidence("Middle 0.7–2 kHz", 6, 0, 0, true, "Comp and pad."),
            new SongLayerEvidence("Top 2–8 kHz", -7.6, 0, 0, true, "Stabs and air."),
        },
        LowEndCorrelation: 0.13, Width: 19.8, HasLowHook: hasBass, Warning: null);

    private static SongKitPlan Plan(SongProfile profile)
    {
        var pcg = Sample.Parse();
        return SongKit.Suggest(profile, pcg, PcgCatalog.Build(pcg));
    }

    [Fact]
    public void Every_role_is_offered_programs_that_could_play_it()
    {
        var plan = Plan(FullMix());
        var pcg = Sample.Parse();
        var catalog = PcgCatalog.Build(pcg);
        var byPosition = ProgramReader.Read(pcg).ToDictionary(p => (p.Bank, p.Index));

        foreach (var layer in plan.Layers)
        {
            _output.WriteLine($"{layer.Role,-8} {layer.ZoneLabel,-10} {layer.VelocityLabel,-18} "
                            + $"on={layer.On} measured={layer.Measured}  best: {layer.Best?.Label}");
            Assert.NotEmpty(layer.Candidates);

            // Ranked, and every candidate really is filed under a category the role asked for.
            Assert.Equal(layer.Candidates.OrderByDescending(c => c.Score).Select(c => c.Score),
                         layer.Candidates.Select(c => c.Score));
            foreach (var candidate in layer.Candidates)
            {
                var program = byPosition[(candidate.Bank, candidate.Index)];
                Assert.Equal(candidate.Name, program.Name);
                Assert.Contains(catalog.ProgramCategoryName(program.Category), candidate.Why);
                Assert.NotEmpty(candidate.Why);
            }
        }
    }

    [Fact]
    public void The_bass_role_offers_bass_programs_and_sits_under_the_split()
    {
        var bass = Plan(FullMix()).Layers.Single(l => l.Role == "Bass");
        _output.WriteLine($"{bass.ZoneLabel}: {string.Join(", ", bass.Candidates.Take(5).Select(c => c.Label))}");

        Assert.True(bass.On, "the mix has a bass part");
        Assert.Equal(0, bass.BottomKey);
        Assert.Equal(SongKit.SplitKey - 1, bass.TopKey);
        Assert.Equal("C-1–B2", bass.ZoneLabel);
        Assert.All(bass.Candidates, c => Assert.Contains("Bass", c.Why, StringComparison.Ordinal));
    }

    [Fact]
    public void A_mix_with_no_bass_part_gets_the_bass_layer_switched_off()
    {
        var bass = Plan(FullMix(hasBass: false)).Layers.Single(l => l.Role == "Bass");
        _output.WriteLine(bass.Why);

        Assert.False(bass.On);
        Assert.NotEmpty(bass.Candidates);   // still offered, in case the player wants one
        Assert.Contains("No bass part", bass.Why, StringComparison.Ordinal);
    }

    [Fact]
    public void The_bass_character_reading_changes_which_basses_rank_first()
    {
        var round = Plan(FullMix(growl: -13)).Layers.Single(l => l.Role == "Bass");
        var growly = Plan(FullMix(growl: 2)).Layers.Single(l => l.Role == "Bass");
        _output.WriteLine($"round  -> {string.Join(", ", round.Candidates.Take(3).Select(c => c.Name))}");
        _output.WriteLine($"growly -> {string.Join(", ", growly.Candidates.Take(3).Select(c => c.Name))}");

        // Same pool, different ordering: the measurement has to actually matter.
        Assert.NotEqual(round.Candidates.Select(c => c.Name), growly.Candidates.Select(c => c.Name));
    }

    [Fact]
    public void The_layer_nothing_measured_is_off_and_admits_it()
    {
        // The question this answers is the one that got asked out loud the first time: a comp
        // was included that no measurement argued for, and it went in without saying so.
        var comp = Plan(FullMix()).Layers.Single(l => l.Role == "Comp");
        _output.WriteLine(comp.Why);

        Assert.False(comp.On);
        Assert.False(comp.Measured);
        Assert.Contains("Nothing in the recording argues for this", comp.Why, StringComparison.Ordinal);
    }

    [Fact]
    public void Stabs_are_velocity_gated_where_the_hardware_said_not_where_the_design_did()
    {
        var stabs = Plan(FullMix()).Layers.Single(l => l.Role == "Stabs");
        _output.WriteLine($"{stabs.VelocityLabel}, {stabs.ZoneLabel}");

        // 108 was the design's number and the brass never sounded; 96 is what the keybed taught.
        Assert.Equal(96, stabs.BottomVelocity);
        Assert.Equal(96, SongKit.StabVelocityGate);
        Assert.Equal(127, stabs.TopVelocity);
    }

    [Fact]
    public void The_tempo_carried_forward_is_the_measured_one_and_writable()
    {
        var plan = Plan(FullMix());
        Assert.Equal(126m, plan.Tempo);
        // Whatever the analysis reports must survive the writer's range check.
        Assert.InRange(plan.Tempo, 40m, 300m);
    }

    [Fact]
    public void An_unmeasurable_tempo_is_flagged_rather_than_passed_off_as_fact()
    {
        var profile = FullMix() with { Bpm = 120, BpmConfidence = 0.02, Warning = "No convincing pulse." };
        var plan = Plan(profile);
        _output.WriteLine(plan.Note ?? "(no note)");

        Assert.NotNull(plan.Note);
        Assert.Contains("guess", plan.Note!, StringComparison.OrdinalIgnoreCase);
    }
}
