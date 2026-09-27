using PcgUtil.Core;
using Xunit;
using Xunit.Abstractions;

namespace PcgUtil.Core.Tests;

/// <summary>
/// "What moves what" on the gig sheet, held to two promises: a control is listed only when
/// what it reaches is in the signal path, and a control that does respond is never called
/// unused. The TOM SAWYER combi broke both (2026-09-10): SW2 was credited with an envelope
/// amount on a Filter B that the patch's 24dB/oct routing switches out, and Knob 6, which
/// sweeps a wave morph at full depth, was cut by the eight-row cap and then reported as doing
/// nothing at all.
///
/// The filter cases are real programs in the sample, one per engine and routing, and each is
/// first checked to be what it claims — the routing value it names, and routings genuinely
/// sitting on Filter B — so a changed sample fails loudly instead of passing on nothing.
/// </summary>
public class GigControlsTests
{
    private readonly ITestOutputHelper _output;
    public GigControlsTests(ITestOutputHelper output) => _output = output;

    // One parse for the class: the sample is large, and the routing cache keys on its bytes.
    private static readonly Lazy<PcgFile> SampleFile = new(Sample.Parse);

    private const string Unused = "nothing in this patch responds";

    private static (int Bank, ProgramInfo Info) Find(PcgFile pcg, string bankLabel, int index)
    {
        int bank = Enumerable.Range(0, 20).First(i => PcgBankLabels.Program(i) == bankLabel);
        return (bank, ProgramReader.Read(pcg).Single(p => p.Bank == bank && p.Index == index));
    }

    private static List<(string Section, string Moves, string Source)> Routings(
        PcgFile pcg, string bankLabel, int index)
    {
        var (bank, info) = Find(pcg, bankLabel, index);
        return GigControls.ProgramRoutings(pcg, bank, index, GigControls.Engines(info)).ToList();
    }

    private static IReadOnlyList<RecordSection> Sections(PcgFile pcg, string bankLabel, int index) =>
        RecordParams.ReadProgram(pcg, Find(pcg, bankLabel, index).Bank, index);

    private static long Setting(PcgFile pcg, string bankLabel, int index, string section, string field) =>
        Sections(pcg, bankLabel, index).Single(s => s.Title == section)
            .Values.First(v => v.Field.Name == field).Raw;

    // USER-A #116 is one of two TOM SAWYER combis in this file; set list 000 loads the other
    // (USER-F #008). These tests pin USER-A #116's layout, so it is found by address and its
    // name checked, never looked up by name alone.
    private static GigSheet TomSawyerSheet(PcgFile pcg)
    {
        int bank = Enumerable.Range(0, 14).First(i => PcgBankLabels.Combi(i) == "USER-A");
        var combi = CombiReader.Read(pcg).Single(c => c.Bank == bank && c.Index == 116);
        Assert.Equal("TOM SAWYER", combi.Name);
        return GigSheet.BuildCombi(pcg, PcgCatalog.Build(pcg), combi.Bank, combi.Index);
    }

    private static (string Source, string Moves, string Where) Row(string source) =>
        (source, "Cutoff", "T1 LEAD");

    // ----- Bug 1: routings on parts of the patch that are switched out -----

    [Theory]
    //          bank     #   program                     filter pair           routing  B live?
    [InlineData("INT-A", 57, "Village Ghetto Strings",   "EXi1 AL-1: Filter",  3, false)] // 24dB/oct: one 4-pole filter
    [InlineData("INT-A", 57, "Village Ghetto Strings",   "EXi2 AL-1: Filter",  3, false)] // ...in the second slot too
    [InlineData("INT-A", 9,  "Cold As Ice Piano",        "EXi2 AL-1: Filter",  0, false)] // Single
    [InlineData("INT-A", 23, "In Your Eyes EP",          "EXi1 AL-1: Filter",  1, true)]  // Serial
    [InlineData("INT-A", 30, "Babe EP",                  "EXi1 AL-1: Filter",  2, true)]  // Parallel
    [InlineData("INT-A", 4,  "Berlin Piano & EP SW1/2",  "EXi2 MOD-7: Filter", 0, true)]  // MOD-7's 0 is Parallel, not Single
    [InlineData("INT-A", 23, "In Your Eyes EP",          "EXi2 MOD-7: Filter", 0, true)]
    [InlineData("INT-A", 11, "Faithfully Piano",         "EXi2 MOD-7: Filter", 1, false)] // MOD-7 4-Pole
    [InlineData("INT-B", 92, "With Science Comp",        "OSC1 Filter",        0, false)] // HD-1 Single
    [InlineData("INT-B", 45, "Superstition Clav",        "OSC1 Filter",        1, true)]  // HD-1 Serial
    [InlineData("INT-B", 3,  "Brass Section Sfz EXs18",  "OSC1 Filter",        2, true)]  // HD-1 Parallel
    [InlineData("INT-B", 3,  "Brass Section Sfz EXs18",  "OSC2 Filter",        2, true)]  // ...on both oscillators
    [InlineData("INT-B", 25, "NothingFromNothing Piano", "OSC1 Filter",        3, false)] // HD-1 24dB/oct
    [InlineData("INT-C", 19, "Dreamscape E.Piano Kn5&6", "EXi2 STR-1: Filter", 0, false)] // STR-1 Single
    [InlineData("INT-C", 63, "The Mist Singing Softly",  "EXi1 STR-1: Filter", 1, true)]  // STR-1 Serial
    [InlineData("INT-C", 66, "6 Steel Strings",          "EXi1 STR-1: Filter", 2, true)]  // STR-1 Parallel
    [InlineData("INT-C", 81, "Deep Finger Bass",         "EXi1 STR-1: Filter", 3, false)] // STR-1 24dB/oct
    public void Filter_B_counts_only_when_the_routing_sends_signal_through_it(
        string bankLabel, int index, string name, string pair, int routing, bool live)
    {
        var pcg = SampleFile.Value;
        string filterB = pair + " B";

        // The case is what it says: this program, this routing, and routings on Filter B to find.
        Assert.Equal(name, Find(pcg, bankLabel, index).Info.Name);
        Assert.Equal(routing, Setting(pcg, bankLabel, index, pair, "Routing"));
        Assert.Contains(Sections(pcg, bankLabel, index), s => s.Title == filterB
            && s.Values.Any(v => v.Raw != 0 && v.Field.Name.EndsWith("Mod.Source", StringComparison.Ordinal)));

        var fromB = Routings(pcg, bankLabel, index).Where(r => r.Section == filterB).ToList();
        foreach (var r in fromB) _output.WriteLine($"{r.Section}: {r.Source} -> {r.Moves}");
        Assert.Equal(live, fromB.Count > 0);
    }

    [Fact]
    public void A_bypassed_filter_moves_nothing_even_where_the_routing_would_use_it()
    {
        var pcg = SampleFile.Value;

        // STR-1, Serial: the routing would run the signal through Filter B, but it is bypassed.
        Assert.Equal(1, Setting(pcg, "INT-C", 59, "EXi1 STR-1: Filter", "Routing"));
        Assert.Equal(1, Setting(pcg, "INT-C", 59, "EXi1 STR-1: Filter B", "Bypass"));
        Assert.DoesNotContain(Routings(pcg, "INT-C", 59), r => r.Section == "EXi1 STR-1: Filter B");

        // HD-1, Double, oscillator 2 routed Serial with both its filters bypassed: their own
        // routings go, and so does the pair's shared filter modulation — while oscillator 2
        // itself still plays and keeps its pitch routings.
        Assert.Equal(1, Setting(pcg, "INT-B", 96, "Common", "Oscillator Mode"));
        Assert.Equal(1, Setting(pcg, "INT-B", 96, "OSC2 Filter", "Routing"));
        Assert.Equal(1, Setting(pcg, "INT-B", 96, "OSC2 Filter A", "Bypass"));
        Assert.Equal(1, Setting(pcg, "INT-B", 96, "OSC2 Filter B", "Bypass"));
        var poker = Routings(pcg, "INT-B", 96);
        Assert.DoesNotContain(poker, r => r.Section is "OSC2 Filter" or "OSC2 Filter A" or "OSC2 Filter B");
        Assert.Contains(poker, r => r.Section == "OSC2 Pitch");

        // MOD-7 files Filter B's bypass inside Filter A. Here the routing is Parallel, Filter A
        // is live and Filter B is bypassed: A's routings stay and B's go. Reading the second
        // flag as A's would silence the one filter that is actually working.
        Assert.Equal(0, Setting(pcg, "INT-A", 7, "EXi2 MOD-7: Filter", "Routing"));
        Assert.Equal(new long[] { 0, 1 }, Sections(pcg, "INT-A", 7).Single(s => s.Title == "EXi2 MOD-7: Filter A")
            .Values.Where(v => v.Field.Name == "Bypass").Select(v => v.Raw));
        var pianosphere = Routings(pcg, "INT-A", 7);
        Assert.Contains(pianosphere, r => r.Section == "EXi2 MOD-7: Filter A");
        Assert.DoesNotContain(pianosphere, r => r.Section == "EXi2 MOD-7: Filter B");
    }

    [Fact]
    public void Oscillator_2_of_a_one_oscillator_HD1_program_moves_nothing()
    {
        var pcg = SampleFile.Value;

        // Single (mode 0): routings all through OSC2 — pitch, filters, amp — and none of them sound.
        Assert.Equal(0, Setting(pcg, "INT-B", 12, "Common", "Oscillator Mode"));
        var humming = Routings(pcg, "INT-B", 12);
        Assert.DoesNotContain(humming, r => r.Section.StartsWith("OSC2 ", StringComparison.Ordinal));
        Assert.Contains(humming, r => r.Section == "OSC1 Filter B");   // oscillator 1 is untouched

        // Drums (mode 2) is one kit on one oscillator; Double Drums (mode 5) layers two.
        Assert.Equal(2, Setting(pcg, "USER-AA", 106, "Common", "Oscillator Mode"));
        Assert.DoesNotContain(Routings(pcg, "USER-AA", 106), r => r.Section.StartsWith("OSC2 ", StringComparison.Ordinal));
        Assert.Equal(5, Setting(pcg, "USER-AA", 112, "Common", "Oscillator Mode"));
        Assert.Contains(Routings(pcg, "USER-AA", 112), r => r.Section.StartsWith("OSC2 ", StringComparison.Ordinal));

        // Double (mode 1): oscillator 2 plays, and its routings count.
        Assert.Equal(1, Setting(pcg, "INT-B", 45, "Common", "Oscillator Mode"));
        Assert.Contains(Routings(pcg, "INT-B", 45), r => r.Section.StartsWith("OSC2 ", StringComparison.Ordinal));
    }

    [Fact]
    public void The_tom_sawyer_sheet_no_longer_credits_a_switched_out_filter()
    {
        if (TomSawyerFile.Parse() is not { } pcg) return;
        var sheet = TomSawyerSheet(pcg);
        foreach (var c in sheet.Controls) _output.WriteLine($"{c.Source,-22} {c.Moves}");

        // T3 runs its AL-1 at 24dB/oct, so SW2's pull on Filter B's envelope amount is inert.
        // Its portamento and vibrato depth are real and stay.
        var sw2 = Assert.Single(sheet.Controls, c => c.Source == "SW2");
        Assert.DoesNotContain("EG intensity", sw2.Moves, StringComparison.Ordinal);
        Assert.Contains("Portamento", sw2.Moves, StringComparison.Ordinal);
        Assert.Contains("LFO intensity", sw2.Moves, StringComparison.Ordinal);

        // T2's ribbon only ever reached Filter B, in both engine slots; the other layers put
        // theirs on Filter A, where it still counts.
        var ribbon = Assert.Single(sheet.Controls, c => c.Source == "Ribbon");
        Assert.DoesNotContain("T2", ribbon.Moves, StringComparison.Ordinal);
        Assert.Contains("T3", ribbon.Moves, StringComparison.Ordinal);
    }

    // ----- Bug 2: a control cut for space reported as unused -----

    [Fact]
    public void The_tom_sawyer_sheet_counts_knob_6_instead_of_calling_it_unused()
    {
        if (TomSawyerFile.Parse() is not { } pcg) return;
        var sheet = TomSawyerSheet(pcg);

        // Nine controls respond; eight fit, and the ninth is named rather than dropped.
        var more = Assert.Single(sheet.Controls, c => c.Source.StartsWith('+'));
        Assert.Equal("+1 more", more.Source);
        Assert.Contains("Knob 6", more.Moves, StringComparison.Ordinal);

        // The unused line keeps the knobs that really do nothing — and not Knob 6, which sweeps
        // T2's wave morph at full depth.
        var idle = Assert.Single(sheet.Controls, c => c.Moves.Contains(Unused, StringComparison.Ordinal));
        Assert.DoesNotContain("Knob 6", idle.Source, StringComparison.Ordinal);
        Assert.Contains("Knob 7", idle.Source, StringComparison.Ordinal);
        Assert.Contains("Knob 8", idle.Source, StringComparison.Ordinal);
    }

    [Fact]
    public void Past_eight_controls_the_rest_are_named_rather_than_dropped()
    {
        var found = new[] { "Knob 5", "Aftertouch", "SW2", "SW1", "Slider", "Ribbon",
                            "Vector joystick", "Joystick left/right", "Joystick down", "Joystick up" }
            .Select(Row).ToList();
        var controls = GigControls.Summarize(found, Array.Empty<(string, string)>());

        // The eight that fit come in the order a player reaches for them; the other two are named.
        Assert.Equal(new[] { "Joystick up", "Joystick down", "Joystick left/right", "Vector joystick",
                             "Ribbon", "Slider", "SW1", "SW2", "+2 more" },
                     controls.Select(c => c.Source));
        Assert.Equal("Aftertouch, Knob 5 also move something in this patch", controls[^1].Moves);
    }

    [Fact]
    public void A_control_cut_for_space_is_never_reported_as_unused()
    {
        // Tom Sawyer's shape: eight controls fill the list, Knob 6 is the ninth, and the combi
        // also assigns Knob 7, which nothing listens to.
        var found = new[] { "Joystick up", "Joystick down", "Vector joystick", "Ribbon", "SW1", "SW2",
                            "Aftertouch", "Knob 5", "Knob 6" }.Select(Row).ToList();
        var assigned = new[] { ("Knob 6", "Knob Mod. 6 (CC#19)"), ("Knob 7", "Knob Mod. 7 (CC#20)") };
        var controls = GigControls.Summarize(found, assigned);

        Assert.Equal(new[] { "Joystick up", "Joystick down", "Vector joystick", "Ribbon", "SW1", "SW2",
                             "Aftertouch", "Knob 5", "+1 more", "Knob 7" },
                     controls.Select(c => c.Source));
        Assert.Equal("Knob 6 also moves something in this patch", controls[^2].Moves);
        Assert.Equal("assigned, but nothing in this patch responds to them", controls[^1].Moves);
    }

    [Fact]
    public void Eight_controls_fit_without_an_overflow_row()
    {
        var found = new[] { "Joystick up", "Joystick down", "Vector joystick", "Ribbon", "SW1", "SW2",
                            "Aftertouch", "Knob 5" }.Select(Row).ToList();
        var controls = GigControls.Summarize(found, new[] { ("Knob 6", "Knob Mod. 6 (CC#19)") });

        Assert.Equal(9, controls.Count);
        Assert.DoesNotContain(controls, c => c.Source.StartsWith('+'));
        Assert.Equal("Knob 6", controls[^1].Source);   // assigned, and genuinely unused
    }

    [Fact]
    public void No_sheet_in_the_sample_calls_a_responding_control_unused()
    {
        var pcg = SampleFile.Value;
        var catalog = PcgCatalog.Build(pcg);
        var combis = CombiReader.Read(pcg);
        var programs = ProgramReader.Read(pcg);
        int sheets = 0, overflowed = 0;

        foreach (var list in SetListReader.Read(pcg))
            foreach (var slot in list.NamedSlots)
            {
                var controls = GigSheet.Build(pcg, catalog, list, slot, combis, programs).Controls;
                sheets++;
                var listed = controls.Where(c => !c.Source.StartsWith('+')
                                              && !c.Moves.Contains(Unused, StringComparison.Ordinal))
                                     .Select(c => c.Source).ToList();
                var overflow = controls.Where(c => c.Source.StartsWith('+'))
                    .SelectMany(c => c.Moves[..c.Moves.IndexOf(" also ", StringComparison.Ordinal)].Split(", "))
                    .ToList();
                var idle = controls.Where(c => c.Moves.Contains(Unused, StringComparison.Ordinal))
                                   .SelectMany(c => c.Source.Split(", ")).ToList();

                Assert.Empty(idle.Intersect(listed.Concat(overflow)));
                Assert.True(listed.Count <= 8, $"{slot.Name}: {listed.Count} control rows");
                if (overflow.Count > 0)
                {
                    overflowed++;
                    Assert.Equal(8, listed.Count);
                }
            }

        _output.WriteLine($"{sheets} sheets, {overflowed} with more controls than rows");
        Assert.True(sheets > 0);
    }
}
