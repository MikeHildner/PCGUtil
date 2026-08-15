using PcgUtil.Core;
using Xunit;
using Xunit.Abstractions;

namespace PcgUtil.Core.Tests;

/// <summary>
/// The build step, which is the only part of Song Kit that writes to a file. The
/// load-bearing test is the containment one: everything it changes must lie inside the one
/// combi record it was asked to fill. That proof is what made it safe to run the hand-built
/// version against a real backup, and it belongs in the suite rather than in a transcript.
/// </summary>
public class SongKitBuildTests
{
    private readonly ITestOutputHelper _output;
    public SongKitBuildTests(ITestOutputHelper output) => _output = output;

    /// <summary>An init or empty combi slot to build into — the only kind Song Kit accepts.</summary>
    private static (int Bank, int Index) FreeSlot(PcgFile pcg) =>
        CombiReader.Read(pcg).Where(c => c.IsEmptyOrInit)
            .Select(c => (c.Bank, c.Index)).First();

    private static IReadOnlyList<SongKitSelection> ThreeLayers(PcgFile pcg)
    {
        var programs = ProgramReader.Read(pcg).Where(p => !p.IsEmpty).ToList();
        var bass = programs.First(p => p.Category == 8);
        var strings = programs.First(p => p.Category == 3);
        var brass = programs.First(p => p.Category == 5);
        return new[]
        {
            new SongKitSelection("Bass", bass.Bank, bass.Index, 0, 47, 1, 127, 127, CopyEffects: false),
            new SongKitSelection("Strings", strings.Bank, strings.Index, 48, 127, 1, 127, 90, false),
            new SongKitSelection("Stabs", brass.Bank, brass.Index, 60, 127, 96, 127, 110, false),
        };
    }

    [Fact]
    public void A_built_combi_reads_back_exactly_as_it_was_specified()
    {
        var pcg = Sample.Parse();
        var (bank, index) = FreeSlot(pcg);
        var layers = ThreeLayers(pcg);

        var result = SongKitBuild.Apply(pcg, bank, index, "IT'S MY LIFE", 126m, layers);
        var built = CombiReader.Read(PcgReader.Parse(result.Data))
            .Single(c => c.Bank == bank && c.Index == index);

        _output.WriteLine(result.Summary);
        foreach (var step in result.Steps)
            _output.WriteLine($"  T{step.Timbre + 1} {step.Role,-8} {step.Program,-40} {step.Outcome}");

        Assert.Equal("IT'S MY LIFE", built.Name);
        Assert.Equal(126m, built.Tempo);
        for (int t = 0; t < layers.Count; t++)
        {
            var timbre = built.Timbres[t];
            var wanted = layers[t];
            Assert.Equal(TimbreStatus.Int, timbre.Status);
            Assert.Equal(SongKitBuild.GlobalChannel, timbre.MidiChannel);
            Assert.Equal(wanted.ProgramIndex, timbre.ProgramNumber);
            Assert.Equal(PcgCatalog.ProgramBankPcgIdForIndex(wanted.ProgramBank), timbre.ProgramBankPcgId);
            Assert.Equal(wanted.BottomKey, timbre.BottomKey);
            Assert.Equal(wanted.TopKey, timbre.TopKey);
            Assert.Equal(wanted.BottomVelocity, timbre.BottomVelocity);
            Assert.Equal(wanted.TopVelocity, timbre.TopVelocity);
            Assert.Equal(wanted.Volume, timbre.Volume);
        }
    }

    [Fact]
    public void Timbres_beyond_the_layers_are_silenced()
    {
        var pcg = Sample.Parse();
        var (bank, index) = FreeSlot(pcg);

        var result = SongKitBuild.Apply(pcg, bank, index, "THREE LAYERS", 120m, ThreeLayers(pcg));
        var built = CombiReader.Read(PcgReader.Parse(result.Data))
            .Single(c => c.Bank == bank && c.Index == index);

        for (int t = 3; t < CombiReader.TimbresPerCombi; t++)
            Assert.Equal(TimbreStatus.Off, built.Timbres[t].Status);
        Assert.DoesNotContain(built.Timbres.Skip(3), t => t.UsesInternalProgram);
    }

    [Fact]
    public void Everything_it_changes_lies_inside_the_one_combi_record()
    {
        // The safety proof. A build touches a combi record, and the leaf checksums of the
        // chunks those bytes live in. Nothing else in the file may move.
        var pcg = Sample.Parse();
        var (bank, index) = FreeSlot(pcg);

        var result = SongKitBuild.Apply(pcg, bank, index, "CONTAINMENT", 126m, ThreeLayers(pcg));

        var chunk = PcgBankIdentity.CanonicalBanks(pcg, "CMB1")[bank]!;
        int recordSize = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(
            pcg.Data.AsSpan((int)chunk.DataOffset + 4, 4));
        long recordStart = chunk.DataOffset + 12 + (long)index * recordSize;
        long recordEnd = recordStart + recordSize;

        // Every chunk's leaf checksum sits in the byte before its data, and any of them may
        // legitimately move. Checked byte by byte rather than by run, because a run coalesces
        // across small gaps and would otherwise smear a checksum into its neighbouring record.
        var checksums = pcg.EnumerateChunks()
            .Where(c => !c.HasChildren && c.DataOffset >= 1)
            .Select(c => c.DataOffset - 1)
            .ToHashSet();

        int inside = 0, checksum = 0;
        var strays = new List<long>();
        for (long i = 0; i < pcg.Data.Length; i++)
        {
            if (pcg.Data[i] == result.Data[i]) continue;
            if (i >= recordStart && i < recordEnd) inside++;
            else if (checksums.Contains(i)) checksum++;
            else strays.Add(i);
        }
        _output.WriteLine($"combi record spans {recordStart}..{recordEnd}: "
            + $"{inside} bytes changed inside it, {checksum} leaf checksums, {strays.Count} elsewhere");

        Assert.Empty(strays);
        Assert.True(inside > 0, "the build has to have written something");
    }

    [Fact]
    public void It_refuses_to_overwrite_a_patch_somebody_made()
    {
        var pcg = Sample.Parse();
        var occupied = CombiReader.Read(pcg).First(c => !c.IsEmptyOrInit);

        var refused = Assert.Throws<InvalidOperationException>(() =>
            SongKitBuild.Apply(pcg, occupied.Bank, occupied.Index, "NOPE", 126m, ThreeLayers(pcg)));
        _output.WriteLine(refused.Message);

        Assert.Contains(occupied.Name, refused.Message, StringComparison.Ordinal);
        Assert.Contains("empty or init", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Effects_are_all_or_nothing_and_the_layer_says_which_it_got()
    {
        var pcg = Sample.Parse();
        var (bank, index) = FreeSlot(pcg);

        // Every layer asks for its effects; a fresh combi has all twelve insert slots free,
        // so early layers fit and later ones may not — either way each reports honestly.
        var layers = ThreeLayers(pcg).Select(l => l with { CopyEffects = true }).ToList();
        var result = SongKitBuild.Apply(pcg, bank, index, "WITH FX", 126m, layers);

        var built = CombiReader.Read(PcgReader.Parse(result.Data))
            .Single(c => c.Bank == bank && c.Index == index);
        int slotsUsed = built.Effects.Count(e => e.Slot <= EffectSlot.Ifx12 && e.HasEffect);
        foreach (var step in result.Steps) _output.WriteLine($"  {step.Role,-8} {step.Outcome}");
        _output.WriteLine($"{slotsUsed} insert slots in use afterwards");

        foreach (var step in result.Steps)
        {
            Assert.NotEmpty(step.Outcome);
            // A layer that could not fit its effects must say so rather than half-apply.
            if (!step.EffectsCopied && step.Outcome.Contains("left behind", StringComparison.Ordinal))
                Assert.Contains("plays dry", step.Outcome, StringComparison.Ordinal);
        }
        Assert.True(slotsUsed <= 12, "a combi has twelve insert slots");
    }

    [Fact]
    public void The_result_survives_a_round_trip_with_its_checksums_intact()
    {
        var pcg = Sample.Parse();
        var (bank, index) = FreeSlot(pcg);
        var result = SongKitBuild.Apply(pcg, bank, index, "ROUND TRIP", 126m, ThreeLayers(pcg));

        // Re-parsing is what the instrument effectively does; a stale leaf checksum shows up
        // there as "File unavailable" and nowhere earlier.
        var reparsed = PcgReader.Parse(result.Data);
        Assert.NotNull(reparsed);
        foreach (var chunk in pcg.EnumerateChunks())
        {
            if (chunk.HasChildren || chunk.DataOffset < 1 || chunk.Size <= 0) continue;
            if (chunk.DataEnd > pcg.Data.Length) continue;
            byte stored = pcg.Data[chunk.DataOffset - 1];
            if (stored != PcgChecksum.Sum(pcg.Data, chunk.DataOffset, chunk.Size)) continue;
            Assert.Equal(PcgChecksum.Sum(result.Data, chunk.DataOffset, chunk.Size),
                         result.Data[chunk.DataOffset - 1]);
        }
    }

    [Fact]
    public void More_layers_than_a_combi_holds_is_refused_before_anything_is_written()
    {
        var pcg = Sample.Parse();
        var (bank, index) = FreeSlot(pcg);
        var one = ThreeLayers(pcg)[0];
        var tooMany = Enumerable.Repeat(one, 17).ToList();

        Assert.Throws<ArgumentException>(() => SongKitBuild.Apply(pcg, bank, index, "X", 126m, tooMany));
        Assert.Throws<ArgumentException>(() =>
            SongKitBuild.Apply(pcg, bank, index, "X", 126m, Array.Empty<SongKitSelection>()));
    }
}
