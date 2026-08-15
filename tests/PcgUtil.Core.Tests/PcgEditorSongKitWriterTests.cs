using PcgUtil.Core;
using Xunit;
using Xunit.Abstractions;

namespace PcgUtil.Core.Tests;

/// <summary>
/// The two writers Song Kit needed that nothing else had: a combi's tempo, and a timbre's
/// MIDI channel. Both write into bytes that other fields share or sit beside, so the tests
/// that matter are the ones proving the neighbours came through untouched.
/// </summary>
public class PcgEditorSongKitWriterTests
{
    private readonly ITestOutputHelper _output;
    public PcgEditorSongKitWriterTests(ITestOutputHelper output) => _output = output;

    // "Let's Go Crazy", combi USER-A #057 in the sample — a real gig combi with live timbres.
    private const int Bank = 7;
    private const int Index = 57;

    private static Combi Read(byte[] edited) =>
        CombiReader.Read(PcgReader.Parse(edited)).Single(c => c.Bank == Bank && c.Index == Index);

    [Fact]
    public void SetCombiTempo_round_trips_including_the_two_decimal_places()
    {
        var pcg = Sample.Parse();
        var before = CombiReader.Read(pcg).Single(c => c.Bank == Bank && c.Index == Index);

        foreach (decimal bpm in new[] { 40m, 126m, 126.5m, 173.25m, 300m })
        {
            var after = Read(PcgEditor.SetCombiTempo(pcg, Bank, Index, bpm));
            _output.WriteLine($"wrote {bpm} read {after.Tempo}");
            Assert.Equal(bpm, after.Tempo);
            // Everything else about the combi is untouched.
            Assert.Equal(before.Name, after.Name);
            Assert.Equal(before.Category, after.Category);
            Assert.Equal(before.Timbres.Select(t => t.ProgramNumber), after.Timbres.Select(t => t.ProgramNumber));
            Assert.Equal(before.Effects.Select(e => e.TypeId), after.Effects.Select(e => e.TypeId));
            Assert.Equal(before.KarmaGeIds, after.KarmaGeIds);
        }

        AssertChecksumsValid(pcg, PcgEditor.SetCombiTempo(pcg, Bank, Index, 126m));
    }

    [Fact]
    public void SetCombiTempo_touches_only_the_two_bytes_it_owns()
    {
        var pcg = Sample.Parse();
        var edited = PcgEditor.SetCombiTempo(pcg, Bank, Index, 126m);

        int differing = 0;
        for (int i = 0; i < pcg.Data.Length; i++)
            if (pcg.Data[i] != edited[i]) differing++;

        var patch = PcgBytePatch.Compute(pcg.Data, edited);
        _output.WriteLine($"{differing} bytes differ across {patch.Segments.Count} run(s): "
            + string.Join(", ", patch.Segments.Select(s => $"@{s.Offset}×{s.NewBytes.Length}")));

        // Two tempo bytes at most, plus the leaf checksum for the bank they live in.
        Assert.InRange(differing, 1, 3);
        // And they are all inside this one combi's record, not scattered.
        Assert.InRange(patch.Segments.Count, 1, 2);
    }

    [Fact]
    public void SetCombiTempo_refuses_tempos_the_hardware_cannot_hold()
    {
        var pcg = Sample.Parse();
        Assert.Throws<ArgumentOutOfRangeException>(() => PcgEditor.SetCombiTempo(pcg, Bank, Index, 39.99m));
        Assert.Throws<ArgumentOutOfRangeException>(() => PcgEditor.SetCombiTempo(pcg, Bank, Index, 300.01m));
        Assert.Throws<ArgumentOutOfRangeException>(() => PcgEditor.SetCombiTempo(pcg, Bank, Index, 0m));
    }

    [Fact]
    public void SetTimbreMidiChannel_round_trips_every_channel_and_keeps_the_status()
    {
        var pcg = Sample.Parse();
        var before = CombiReader.Read(pcg)
            .Single(c => c.Bank == Bank && c.Index == Index).Timbres[0];

        for (int channel = 0; channel <= 16; channel++)
        {
            var after = Read(PcgEditor.SetTimbreMidiChannel(pcg, Bank, Index, 0, channel)).Timbres[0];
            Assert.Equal(channel, after.MidiChannel);
            // The channel shares its byte with the status in bits 5–7 — the point of masking.
            Assert.Equal(before.Status, after.Status);
            Assert.Equal(before.ProgramNumber, after.ProgramNumber);
            Assert.Equal(before.ProgramBankPcgId, after.ProgramBankPcgId);
            Assert.Equal(before.Volume, after.Volume);
            Assert.Equal(before.BottomKey, after.BottomKey);
            Assert.Equal(before.TopKey, after.TopKey);
        }

        AssertChecksumsValid(pcg, PcgEditor.SetTimbreMidiChannel(pcg, Bank, Index, 0, 16));
    }

    [Fact]
    public void Status_and_channel_survive_each_other_in_either_order()
    {
        // Both writers own one byte between them, so writing one must not undo the other
        // whichever way round a caller does it.
        var pcg = Sample.Parse();

        var channelFirst = PcgEditor.SetTimbreMidiChannel(pcg, Bank, Index, 1, 16);
        channelFirst = PcgEditor.SetTimbreStatus(PcgReader.Parse(channelFirst), Bank, Index, 1, TimbreStatus.Both);

        var statusFirst = PcgEditor.SetTimbreStatus(pcg, Bank, Index, 1, TimbreStatus.Both);
        statusFirst = PcgEditor.SetTimbreMidiChannel(PcgReader.Parse(statusFirst), Bank, Index, 1, 16);

        var a = Read(channelFirst).Timbres[1];
        var b = Read(statusFirst).Timbres[1];
        _output.WriteLine($"channel-first: ch{a.MidiChannel} {a.Status}; status-first: ch{b.MidiChannel} {b.Status}");

        Assert.Equal(16, a.MidiChannel);
        Assert.Equal(TimbreStatus.Both, a.Status);
        Assert.Equal(a.MidiChannel, b.MidiChannel);
        Assert.Equal(a.Status, b.Status);
        Assert.Equal(channelFirst, statusFirst);
    }

    [Fact]
    public void Gch_is_the_channel_that_makes_a_layer_sound_from_the_keyboard()
    {
        // A Song Kit layer is set to Gch so it follows whatever the instrument's global
        // channel is, rather than a fixed channel that may not be the one being played.
        var pcg = Sample.Parse();
        var timbre = Read(PcgEditor.SetTimbreMidiChannel(pcg, Bank, Index, 2, 16)).Timbres[2];

        Assert.Equal(16, timbre.MidiChannel);
        int global = GlobalReader.Read(pcg)?.MidiChannel ?? 0;
        _output.WriteLine($"timbre on Gch, instrument's global channel is {global + 1}");
    }

    [Fact]
    public void SetTimbreMidiChannel_refuses_channels_that_do_not_exist()
    {
        var pcg = Sample.Parse();
        Assert.Throws<ArgumentOutOfRangeException>(() => PcgEditor.SetTimbreMidiChannel(pcg, Bank, Index, 0, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => PcgEditor.SetTimbreMidiChannel(pcg, Bank, Index, 0, 17));
        Assert.Throws<ArgumentOutOfRangeException>(() => PcgEditor.SetTimbreMidiChannel(pcg, Bank, Index, 16, 0));
    }

    private static void AssertChecksumsValid(PcgFile pcg, byte[] edited)
    {
        foreach (var chunk in pcg.EnumerateChunks())
        {
            if (chunk.HasChildren || chunk.DataOffset < 1 || chunk.Size <= 0) continue;
            if (chunk.DataEnd > pcg.Data.Length) continue;
            byte stored = pcg.Data[chunk.DataOffset - 1];
            if (stored != PcgChecksum.Sum(pcg.Data, chunk.DataOffset, chunk.Size)) continue;
            Assert.Equal(PcgChecksum.Sum(edited, chunk.DataOffset, chunk.Size), edited[chunk.DataOffset - 1]);
        }
    }
}
