using System.Text;
using PcgUtil.Core;
using Xunit;

namespace PcgUtil.Core.Tests;

/// <summary>The set-list name directory (SDB1) must stay equal to the names in the set-list
/// records after every edit — the instrument's file browser reads its names from it.</summary>
public class SetListNameDirectoryTests
{
    [Fact]
    public void Sample_directory_agrees_with_the_records()
    {
        var pcg = Sample.Parse();
        Assert.NotNull(pcg.FindFirst(SetListNameDirectory.ChunkId));
        Assert.Empty(SetListNameDirectory.Mismatches(pcg));
    }

    [Fact]
    public void Rename_set_list_writes_the_directory_too()
    {
        var edited = PcgReader.Parse(PcgEditor.RenameSetList(Sample.Parse(), 9, "Directory List Zz9"));

        Assert.Equal("Directory List Zz9", DirectoryName(edited, 9, 0));
        Assert.Empty(SetListNameDirectory.Mismatches(edited));
        AssertDirectoryChecksum(edited);
    }

    [Fact]
    public void Rename_slot_writes_the_directory_too()
    {
        var edited = PcgReader.Parse(PcgEditor.RenameSetListSlot(Sample.Parse(), 0, 3, "Directory Slot Zz9"));

        Assert.Equal("Directory Slot Zz9", DirectoryName(edited, 0, 4)); // entry 0 is the list name
        Assert.Empty(SetListNameDirectory.Mismatches(edited));
        AssertDirectoryChecksum(edited);
    }

    [Fact]
    public void Slot_moves_copies_and_clears_keep_the_directory_in_step()
    {
        var pcg = PcgReader.Parse(PcgEditor.RenameSetListSlot(Sample.Parse(), 0, 0, "Dir Mover Zz9"));

        var swapped = PcgReader.Parse(PcgEditor.SwapSetListSlots(pcg, 0, 0, 5));
        Assert.Equal("Dir Mover Zz9", DirectoryName(swapped, 0, 6));
        Assert.Empty(SetListNameDirectory.Mismatches(swapped));

        var moved = PcgReader.Parse(PcgOrganizer.MoveSetListSlot(pcg, 0, 0, 7)!);
        Assert.Equal("Dir Mover Zz9", DirectoryName(moved, 0, 8));
        Assert.Empty(SetListNameDirectory.Mismatches(moved));

        var copied = PcgReader.Parse(PcgEditor.CopySetListSlot(pcg, 0, 0, 12, 100));
        Assert.Equal("Dir Mover Zz9", DirectoryName(copied, 12, 101));
        Assert.Empty(SetListNameDirectory.Mismatches(copied));

        var cleared = PcgReader.Parse(PcgEditor.ClearSetListSlot(pcg, 0, 0));
        Assert.Equal(string.Empty, DirectoryName(cleared, 0, 1));
        Assert.Empty(SetListNameDirectory.Mismatches(cleared));
        AssertDirectoryChecksum(cleared);
    }

    [Fact]
    public void Cross_file_slot_copy_updates_the_destination_directory()
    {
        var source = PcgReader.Parse(PcgEditor.RenameSetListSlot(Sample.Parse(), 0, 2, "Dir Xfile Zz9"));
        var destination = Sample.Parse();

        var edited = PcgReader.Parse(PcgEditor.CopySetListSlotAcross(source, 0, 2, destination, 20, 64));

        Assert.Equal("Dir Xfile Zz9", DirectoryName(edited, 20, 65));
        Assert.Empty(SetListNameDirectory.Mismatches(edited));
    }

    [Fact]
    public void Only_the_touched_names_change_in_the_directory()
    {
        var before = Sample.Parse();
        var after = PcgReader.Parse(PcgEditor.RenameSetListSlot(before, 0, 3, "Directory Slot Zz9"));
        var chunk = before.FindFirst(SetListNameDirectory.ChunkId)!;

        long entry = chunk.DataOffset + 12 + 4L * SetListNameDirectory.EntrySize; // list 0, entry 4
        for (long i = chunk.DataOffset; i < chunk.DataEnd; i++)
        {
            bool insideName = i >= entry && i < entry + SetListNameDirectory.NameLength;
            if (!insideName)
                Assert.True(before.Data[i] == after.Data[i], $"directory byte 0x{i:X} changed");
        }
    }

    [Fact]
    public void Any_edit_repairs_a_directory_left_stale_by_an_older_version()
    {
        // Rebuild what older versions wrote: a renamed slot in the records, the old name in the
        // directory (checksum fixed up so the file is otherwise valid).
        var original = Sample.Parse();
        var renamed = PcgEditor.RenameSetListSlot(original, 0, 3, "Stale Slot Zz9");
        var chunk = original.FindFirst(SetListNameDirectory.ChunkId)!;
        Array.Copy(original.Data, chunk.DataOffset, renamed, chunk.DataOffset, chunk.Size);
        renamed[chunk.DataOffset - 1] = PcgChecksum.Sum(renamed, chunk.DataOffset, chunk.Size);
        var stale = PcgReader.Parse(renamed);
        Assert.Equal([(0, 4)], SetListNameDirectory.Mismatches(stale));

        // An unrelated edit (a combi rename) brings it back in step.
        var healed = PcgReader.Parse(PcgEditor.RenameCombi(stale, 7, 57, "Unrelated"));

        Assert.Empty(SetListNameDirectory.Mismatches(healed));
        Assert.Equal("Stale Slot Zz9", DirectoryName(healed, 0, 4));
        AssertDirectoryChecksum(healed);
    }

    // The 24-byte name of one directory entry: entry 0 = list name, entry n = slot n-1.
    private static string DirectoryName(PcgFile pcg, int setList, int entry)
    {
        var chunk = pcg.FindFirst(SetListNameDirectory.ChunkId)!;
        int entriesPerList = PcgEditor.SetListSlotsPerList(pcg) + 1;
        long offset = chunk.DataOffset + 12
            + (long)setList * entriesPerList * SetListNameDirectory.EntrySize
            + (long)entry * SetListNameDirectory.EntrySize;
        var bytes = pcg.Data.AsSpan((int)offset, SetListNameDirectory.NameLength);
        int end = bytes.IndexOf((byte)0);
        return Encoding.ASCII.GetString(end < 0 ? bytes : bytes[..end]);
    }

    private static void AssertDirectoryChecksum(PcgFile pcg)
    {
        var chunk = pcg.FindFirst(SetListNameDirectory.ChunkId)!;
        Assert.Equal(PcgChecksum.Sum(pcg.Data, chunk.DataOffset, chunk.Size), pcg.Data[chunk.DataOffset - 1]);
    }
}
