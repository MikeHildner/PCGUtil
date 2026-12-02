using System.Buffers.Binary;

namespace PcgUtil.Core;

/// <summary>
/// The set-list name directory (chunk <c>SDB1</c>, inside <c>SLS1/SLD1</c>) — a second copy of
/// every set list's name and its slot names, kept beside the set-list records (<c>SBK1</c>).
///
/// Layout: a 12-byte big-endian sub-header (count, record size, 0), then one record per set
/// list. A record is <c>slots + 1</c> entries of 28 bytes, each <c>[24-byte name][u32 LE size]</c>:
/// entry 0 is the list's name followed by the set-list record size, entries 1..N are the slot
/// names followed by the slot size. The names are the same 24 bytes as in the records, NUL
/// padded. It holds no references, colours or notes.
///
/// The hardware writes both copies in step. On a load it takes names from the records and
/// rebuilds the directory at the next save, so a stale directory never reaches memory — but
/// the instrument's file browser lists the insides of a file from the directory, so a stale
/// one shows old names there when picking a single set list or slot to load (hardware-checked
/// 2026-12-01). <see cref="Sync"/> keeps the two copies equal after every edit.
/// </summary>
public static class SetListNameDirectory
{
    public const string ChunkId = "SDB1";
    public const int EntrySize = 28;
    public const int NameLength = 24;
    private const int SubHeaderSize = 12;

    /// <summary>
    /// Copies every list name and slot name from the set-list records into the directory, in
    /// <paramref name="edited"/>. Only name bytes that differ are written; the size fields and
    /// everything else stay. Does nothing when the file has no directory or its shape is not
    /// the one described above. Returns the number of names rewritten. The caller recomputes
    /// checksums afterwards.
    /// </summary>
    public static int Sync(PcgFile original, byte[] edited)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(edited);

        if (Locate(original, edited.Length) is not { } where)
            return 0;

        int rewritten = 0;
        for (int list = 0; list < where.Layout.Count; list++)
        {
            long record = where.Layout.RecordsStart + (long)list * where.Layout.RecordSize;
            long entries = where.DirectoryStart + (long)list * where.DirectoryRecordSize;
            for (int entry = 0; entry <= where.Layout.SlotsPerList; entry++)
            {
                long source = entry == 0
                    ? record
                    : record + SetListReader.RecordHeaderSize + (long)(entry - 1) * SetListReader.SlotSize
                             + SetListReader.SlotNameOffset;
                long target = entries + (long)entry * EntrySize;
                if (edited.AsSpan((int)source, NameLength).SequenceEqual(edited.AsSpan((int)target, NameLength)))
                    continue;
                Array.Copy(edited, source, edited, target, NameLength);
                rewritten++;
            }
        }
        return rewritten;
    }

    /// <summary>
    /// The names in the directory that differ from the set-list records, as (set list, entry)
    /// pairs — entry 0 is the list name, entry n is slot n−1. Empty when the copies agree or
    /// the file has no directory in the expected shape.
    /// </summary>
    public static IReadOnlyList<(int SetList, int Entry)> Mismatches(PcgFile pcg)
    {
        ArgumentNullException.ThrowIfNull(pcg);
        var result = new List<(int, int)>();
        if (Locate(pcg, pcg.Data.Length) is not { } where)
            return result;

        var data = pcg.Data;
        for (int list = 0; list < where.Layout.Count; list++)
        {
            long record = where.Layout.RecordsStart + (long)list * where.Layout.RecordSize;
            long entries = where.DirectoryStart + (long)list * where.DirectoryRecordSize;
            for (int entry = 0; entry <= where.Layout.SlotsPerList; entry++)
            {
                long source = entry == 0
                    ? record
                    : record + SetListReader.RecordHeaderSize + (long)(entry - 1) * SetListReader.SlotSize
                             + SetListReader.SlotNameOffset;
                long target = entries + (long)entry * EntrySize;
                if (!data.AsSpan((int)source, NameLength).SequenceEqual(data.AsSpan((int)target, NameLength)))
                    result.Add((list, entry));
            }
        }
        return result;
    }

    private readonly record struct Location(PcgEditor.SetListLayout Layout, long DirectoryStart, int DirectoryRecordSize);

    private static Location? Locate(PcgFile pcg, int dataLength)
    {
        var sdb = pcg.FindFirst(ChunkId);
        if (sdb is null || pcg.FindFirst("SBK1") is null)
            return null;
        if (sdb.Size < SubHeaderSize || sdb.DataEnd > dataLength || sdb.DataEnd > pcg.Data.Length)
            return null;

        var layout = PcgEditor.GetLayout(pcg);
        if (layout.Count <= 0 || layout.SlotsPerList <= 0)
            return null;

        var header = pcg.Data.AsSpan((int)sdb.DataOffset, SubHeaderSize);
        uint count = BinaryPrimitives.ReadUInt32BigEndian(header);
        uint recordSize = BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
        if (count != layout.Count || recordSize != (uint)((layout.SlotsPerList + 1) * EntrySize))
            return null;
        if (SubHeaderSize + (long)count * recordSize > sdb.Size)
            return null;
        // The records must reach as far as the last slot name we would read.
        if (layout.RecordsStart + (long)layout.Count * layout.RecordSize > dataLength)
            return null;

        return new Location(layout, sdb.DataOffset + SubHeaderSize, (int)recordSize);
    }
}
