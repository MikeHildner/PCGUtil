using PcgUtil.Core;
using Xunit;

namespace PcgUtil.Core.Tests;

/// <summary>An empty program bank can switch engine type in the file: the chunk id flips and
/// every record becomes an instrument-written Init program of the new type.</summary>
public class ProgramBankTypeChangeTests
{
    private const int UserG = 19;   // USER-GG: an HD-1 bank, emptied by EmptiedSample()
    private const int IntA = 0;     // full EXi bank

    // The sample has no fully empty bank, so make one: paste an Init program over whatever
    // USER-GG still holds (it is nearly empty already).
    private static PcgFile EmptiedSample()
    {
        var pcg = Sample.Parse();
        var names = PcgCatalog.Build(pcg).ProgramBanks[UserG];
        int init = Enumerable.Range(0, names.Count).First(i => PcgOrganizer.IsProgramPlaceholder(names[i]));
        for (int i = 0; i < names.Count; i++)
            if (!PcgOrganizer.IsProgramPlaceholder(names[i]))
                pcg = PcgReader.Parse(PcgEditor.CopyProgram(pcg, UserG, init, UserG, i));
        return pcg;
    }

    [Fact]
    public void Empty_bank_switches_type_and_fills_with_init_programs_of_the_new_type()
    {
        var before = EmptiedSample();
        Assert.Equal(ProgramBankType.Hd1, PcgBankIdentity.ProgramBankType(before, UserG));
        Assert.Null(PcgEditor.WhyProgramBankTypeCannotChange(before, UserG));

        var after = PcgReader.Parse(PcgEditor.ChangeEmptyProgramBankType(before, UserG));

        Assert.Equal(ProgramBankType.Exi, PcgBankIdentity.ProgramBankType(after, UserG));
        var names = PcgCatalog.Build(after).ProgramBanks[UserG];
        Assert.Equal(128, names.Count);
        Assert.All(names, n => Assert.Equal("Init EXi Program", n.Trim()));
    }

    [Fact]
    public void Only_that_bank_changes_and_its_checksum_stays_valid()
    {
        var before = EmptiedSample();
        var edited = PcgEditor.ChangeEmptyProgramBankType(before, UserG);
        var chunk = PcgBankIdentity.CanonicalBanks(before, "PRG1")[UserG]!;

        Assert.Equal(before.Data.Length, edited.Length);
        for (long i = 0; i < edited.Length; i++)
            if (i < chunk.Offset || i >= chunk.DataEnd)
                Assert.True(before.Data[i] == edited[i], $"byte 0x{i:X} outside the bank changed");
        Assert.Equal(PcgChecksum.Sum(edited, chunk.DataOffset, chunk.Size), edited[chunk.DataOffset - 1]);
        // Size word and bank identity are untouched; only the 4-character id differs in the header.
        Assert.Equal(before.Data.AsSpan((int)chunk.Offset + 4, 7).ToArray(), edited.AsSpan((int)chunk.Offset + 4, 7).ToArray());
        Assert.Equal(before.Data.AsSpan((int)chunk.DataOffset, 12).ToArray(), edited.AsSpan((int)chunk.DataOffset, 12).ToArray());
    }

    [Fact]
    public void Switching_back_restores_the_original_file()
    {
        var before = EmptiedSample();
        var there = PcgReader.Parse(PcgEditor.ChangeEmptyProgramBankType(before, UserG));
        var back = PcgEditor.ChangeEmptyProgramBankType(there, UserG);
        Assert.Equal(before.Data, back);
    }

    [Fact]
    public void A_bank_that_holds_programs_is_refused()
    {
        var pcg = Sample.Parse();
        Assert.NotNull(PcgEditor.WhyProgramBankTypeCannotChange(pcg, IntA));
        Assert.Throws<InvalidOperationException>(() => PcgEditor.ChangeEmptyProgramBankType(pcg, IntA));
    }

    [Fact]
    public void A_program_of_the_new_type_can_then_be_copied_in()
    {
        var pcg = EmptiedSample();
        Assert.Throws<InvalidOperationException>(() => PcgEditor.CopyProgram(pcg, IntA, 0, UserG, 5));

        var converted = PcgReader.Parse(PcgEditor.ChangeEmptyProgramBankType(pcg, UserG));
        var copied = PcgReader.Parse(PcgEditor.CopyProgram(converted, IntA, 0, UserG, 5));

        Assert.Equal(PcgCatalog.Build(pcg).ProgramBanks[IntA][0], PcgCatalog.Build(copied).ProgramBanks[UserG][5]);
    }
}
