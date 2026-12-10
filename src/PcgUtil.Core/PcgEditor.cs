using System.Buffers.Binary;

namespace PcgUtil.Core;

/// <summary>
/// Minimal, surgical edits to a PCG byte image. Each edit works on a copy of the
/// bytes and only touches the affected fixed-size record blocks (plus, where needed,
/// the reference bytes that point at them), leaving every other byte — including
/// fields we have not decoded — exactly as it was.
/// </summary>
public static class PcgEditor
{
    // ----- Set List slots -----

    /// <summary>
    /// Returns a copy with two Set List slots swapped. The whole 542-byte slot block
    /// moves, so the name, reference, and comment travel together.
    /// </summary>
    public static byte[] SwapSetListSlots(PcgFile pcg, int setListIndex, int slotA, int slotB)
    {
        var layout = GetLayout(pcg);
        ValidateSlot(layout, setListIndex, slotA, nameof(slotA));
        ValidateSlot(layout, setListIndex, slotB, nameof(slotB));

        var data = (byte[])pcg.Data.Clone();
        if (slotA != slotB)
        {
            long a = SlotOffset(layout, setListIndex, slotA);
            long b = SlotOffset(layout, setListIndex, slotB);
            for (int i = 0; i < SetListReader.SlotSize; i++)
                (data[a + i], data[b + i]) = (data[b + i], data[a + i]);
        }
        return Finalized(pcg, data);
    }

    /// <summary>
    /// Returns a copy with one set list's slots rearranged in a single pass: the slot at
    /// position <c>i</c> afterwards is the one that was at <c>newOrder[i]</c> (a permutation
    /// of 0..slotsPerList-1). Whole 542-byte blocks move, so name, reference, notes, and
    /// settings travel together; nothing in the file references a slot, so unlike the
    /// bank reorders there is no retargeting pass.
    /// </summary>
    public static byte[] ReorderSetListSlots(PcgFile pcg, int setListIndex, IReadOnlyList<int> newOrder)
    {
        var layout = GetLayout(pcg);
        ValidateSetList(layout, setListIndex);
        _ = InverseOf(newOrder, layout.SlotsPerList); // permutation validation; inverse unused

        var data = (byte[])pcg.Data.Clone();
        for (int i = 0; i < layout.SlotsPerList; i++)
            if (newOrder[i] != i)
                Array.Copy(pcg.Data, SlotOffset(layout, setListIndex, newOrder[i]),
                           data, SlotOffset(layout, setListIndex, i), SetListReader.SlotSize);
        return Finalized(pcg, data);
    }

    /// <summary>
    /// Returns a copy with a Set List slot copied over another (within or across set
    /// lists). The destination slot is overwritten.
    /// </summary>
    public static byte[] CopySetListSlot(PcgFile pcg, int srcSetList, int srcSlot, int dstSetList, int dstSlot)
    {
        var layout = GetLayout(pcg);
        ValidateSlot(layout, srcSetList, srcSlot, nameof(srcSlot));
        ValidateSlot(layout, dstSetList, dstSlot, nameof(dstSlot));

        var data = (byte[])pcg.Data.Clone();
        long src = SlotOffset(layout, srcSetList, srcSlot);
        long dst = SlotOffset(layout, dstSetList, dstSlot);
        if (src != dst)
            Array.Copy(data, src, data, dst, SetListReader.SlotSize);
        return Finalized(pcg, data);
    }

    /// <summary>
    /// Returns a copy of <paramref name="destination"/> with one Set List slot overwritten by a
    /// slot from another file. The 542-byte block carries the name and reference verbatim; the
    /// reference will resolve against whatever lives in the destination's banks.
    /// </summary>
    public static byte[] CopySetListSlotAcross(PcgFile source, int srcSetList, int srcSlot,
                                               PcgFile destination, int dstSetList, int dstSlot)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        var srcLayout = GetLayout(source);
        var dstLayout = GetLayout(destination);
        ValidateSlot(srcLayout, srcSetList, srcSlot, nameof(srcSlot));
        ValidateSlot(dstLayout, dstSetList, dstSlot, nameof(dstSlot));
        RequireSameRecordSize("Set List", srcLayout.RecordSize, dstLayout.RecordSize);

        var data = (byte[])destination.Data.Clone();
        Array.Copy(source.Data, SlotOffset(srcLayout, srcSetList, srcSlot),
                   data, SlotOffset(dstLayout, dstSetList, dstSlot), SetListReader.SlotSize);
        return Finalized(destination, data);
    }

    /// <summary>
    /// Returns a copy with a slot cleared to "empty" as the app defines it: the name and
    /// description blanked in one write (one undo entry). The reference, color, volume,
    /// transpose, and hold bytes stay — empty slots always carry decodable reference
    /// bytes; the blank name alone is what makes a slot empty.
    /// </summary>
    public static byte[] ClearSetListSlot(PcgFile pcg, int setListIndex, int slot)
    {
        var layout = GetLayout(pcg);
        ValidateSlot(layout, setListIndex, slot, nameof(slot));

        var data = (byte[])pcg.Data.Clone();
        long slotBase = SlotOffset(layout, setListIndex, slot);
        PcgText.WriteFixedString(data, slotBase + SetListReader.SlotNameOffset,
                                 SetListReader.SlotNameLength, string.Empty);
        PcgText.WriteFixedString(data, slotBase + SetListReader.SlotDescriptionOffset,
                                 SetListReader.SlotDescriptionLength, string.Empty);
        return Finalized(pcg, data);
    }

    /// <summary>Returns a copy with a slot's name field rewritten (24 chars, ASCII).</summary>
    public static byte[] RenameSetListSlot(PcgFile pcg, int setListIndex, int slot, string name)
    {
        var layout = GetLayout(pcg);
        ValidateSlot(layout, setListIndex, slot, nameof(slot));

        var data = (byte[])pcg.Data.Clone();
        long offset = SlotOffset(layout, setListIndex, slot) + SetListReader.SlotNameOffset;
        PcgText.WriteFixedString(data, offset, SetListReader.SlotNameLength, name);
        return Finalized(pcg, data);
    }

    /// <summary>Returns a copy with a slot's color (0–15) rewritten. The color shares its byte
    /// with the slot's 2-bit kind (bits 0–1) and two undecoded high bits — both preserved.</summary>
    public static byte[] SetSetListSlotColor(PcgFile pcg, int setListIndex, int slot, int color)
    {
        if (color is < 0 or > 15)
            throw new ArgumentOutOfRangeException(nameof(color), color, "Slot colors are 0–15.");
        var layout = GetLayout(pcg);
        ValidateSlot(layout, setListIndex, slot, nameof(slot));

        var data = (byte[])pcg.Data.Clone();
        long offset = SlotOffset(layout, setListIndex, slot) + SetListReader.SlotRefOffset;
        data[offset] = (byte)((data[offset] & 0xC3) | (color << 2));
        return Finalized(pcg, data);
    }

    /// <summary>Returns a copy with a slot's volume (0–127) rewritten.</summary>
    public static byte[] SetSetListSlotVolume(PcgFile pcg, int setListIndex, int slot, int volume)
    {
        if (volume is < 0 or > 127)
            throw new ArgumentOutOfRangeException(nameof(volume), volume, "Slot volume is 0–127.");
        var layout = GetLayout(pcg);
        ValidateSlot(layout, setListIndex, slot, nameof(slot));

        var data = (byte[])pcg.Data.Clone();
        data[SlotOffset(layout, setListIndex, slot) + SetListReader.SlotRefOffset + 4] = (byte)volume;
        return Finalized(pcg, data);
    }

    /// <summary>Returns a copy with the volume (0–127) of every slot in one set list rewritten:
    /// the slots that hold a sound, and — with <paramref name="includeEmpty"/> — the empty ones
    /// too, so a slot filled later starts at the same level. Nothing else in a slot changes.</summary>
    public static byte[] SetSetListVolume(PcgFile pcg, int setListIndex, int volume, bool includeEmpty = false)
    {
        if (volume is < 0 or > 127)
            throw new ArgumentOutOfRangeException(nameof(volume), volume, "Slot volume is 0–127.");
        var layout = GetLayout(pcg);
        ValidateSlot(layout, setListIndex, 0, nameof(setListIndex));

        var slots = SetListReader.Read(pcg)[setListIndex].Slots;
        var data = (byte[])pcg.Data.Clone();
        foreach (var slot in slots)
        {
            if (slot.IsEmpty && !includeEmpty) continue;
            data[SlotOffset(layout, setListIndex, slot.Index) + SetListReader.SlotRefOffset + 4] = (byte)volume;
        }
        return Finalized(pcg, data);
    }

    /// <summary>Returns a copy with a slot's hold time rewritten (an index into
    /// <see cref="SetListHoldTimes"/>, 0–22).</summary>
    public static byte[] SetSetListSlotHoldTime(PcgFile pcg, int setListIndex, int slot, int holdTimeIndex)
    {
        if (holdTimeIndex < 0 || holdTimeIndex >= SetListHoldTimes.Count)
            throw new ArgumentOutOfRangeException(nameof(holdTimeIndex), holdTimeIndex,
                $"Hold time is an index 0–{SetListHoldTimes.Count - 1}.");
        var layout = GetLayout(pcg);
        ValidateSlot(layout, setListIndex, slot, nameof(slot));

        var data = (byte[])pcg.Data.Clone();
        data[SlotOffset(layout, setListIndex, slot) + SetListReader.SlotRefOffset + 3] = (byte)holdTimeIndex;
        return Finalized(pcg, data);
    }

    /// <summary>
    /// Returns a copy with a slot's transpose (−12..+12 semitones) rewritten. Transpose is an
    /// 11-bit signed field (semitones ×32) split across the reference's byte 5 (low) and the
    /// bank byte's top 3 bits (high) — the bank's low 5 bits are preserved (probe-verified:
    /// +8 stores B1 0x20 with byte 5 zero, −1 stores 0xE0/0xE0).
    /// </summary>
    public static byte[] SetSetListSlotTranspose(PcgFile pcg, int setListIndex, int slot, int semitones)
    {
        if (semitones is < -12 or > 12)
            throw new ArgumentOutOfRangeException(nameof(semitones), semitones, "Slot transpose is −12..+12 semitones.");
        var layout = GetLayout(pcg);
        ValidateSlot(layout, setListIndex, slot, nameof(slot));

        var data = (byte[])pcg.Data.Clone();
        long refOffset = SlotOffset(layout, setListIndex, slot) + SetListReader.SlotRefOffset;
        int value = semitones * 32;
        if (value < 0)
            value += 2048; // 11-bit two's-complement space
        // The low 5 bits of this byte are the comment font, not transpose — writing the
        // whole byte used to wipe a slot's font setting (found by the 2026-07-25 probe).
        data[refOffset + 5] = (byte)((data[refOffset + 5] & SetListReader.CommentFontMask)
                                     | (value & ~SetListReader.CommentFontMask & 0xFF));
        data[refOffset + 1] = (byte)((data[refOffset + 1] & 0x1F) | (((value >> 8) & 0x07) << 5));
        return Finalized(pcg, data);
    }

    /// <summary>Returns a copy with a slot's description (comment) field rewritten
    /// (up to 512 ASCII chars, line breaks allowed).</summary>
    public static byte[] SetSetListSlotDescription(PcgFile pcg, int setListIndex, int slot, string description)
    {
        var layout = GetLayout(pcg);
        ValidateSlot(layout, setListIndex, slot, nameof(slot));

        var data = (byte[])pcg.Data.Clone();
        long offset = SlotOffset(layout, setListIndex, slot) + SetListReader.SlotDescriptionOffset;
        PcgText.WriteFixedString(data, offset, SetListReader.SlotDescriptionLength, description ?? string.Empty);
        return Finalized(pcg, data);
    }

    /// <summary>
    /// Returns a copy with a slot re-pointed at a different Program or Combi — the slot's name,
    /// description, and other settings stay put; only the reference bytes change. For programs,
    /// <paramref name="bank"/> is the bank <em>list index</em> (mapped to the hardware PcgId here);
    /// for combis it's the direct bank index.
    /// </summary>
    public static byte[] RepointSetListSlot(PcgFile pcg, int setListIndex, int slot,
                                            PcgItemKind kind, int bank, int index)
    {
        var layout = GetLayout(pcg);
        ValidateSlot(layout, setListIndex, slot, nameof(slot));

        int bankByte;
        if (kind == PcgItemKind.Program)
        {
            var (_, _, count) = LocateBank(pcg, "PRG1", bank); // validates the bank list index
            if (index < 0 || index >= count)
                throw new ArgumentOutOfRangeException(nameof(index));
            bankByte = PcgCatalog.ProgramBankPcgIdForIndex(bank);
        }
        else if (kind == PcgItemKind.Combi)
        {
            var (_, _, count) = LocateBank(pcg, "CMB1", bank);
            if (index < 0 || index >= count)
                throw new ArgumentOutOfRangeException(nameof(index));
            bankByte = bank;
        }
        else
        {
            throw new ArgumentException("Slots can only be re-pointed at a Program or Combi.", nameof(kind));
        }

        var data = (byte[])pcg.Data.Clone();
        long refOffset = SlotOffset(layout, setListIndex, slot) + SetListReader.SlotRefOffset;
        data[refOffset] = (byte)((data[refOffset] & ~0x03) | (int)kind); // type in B0's low 2 bits
        WriteSlotReference(data, refOffset, bankByte, index);
        return Finalized(pcg, data);
    }

    /// <summary>Returns a copy with a set list's name field rewritten (24 chars, ASCII).</summary>
    public static byte[] RenameSetList(PcgFile pcg, int setListIndex, string name)
    {
        var layout = GetLayout(pcg);
        ValidateSetList(layout, setListIndex);

        var data = (byte[])pcg.Data.Clone();
        PcgText.WriteFixedString(data, RecordOffset(layout, setListIndex), SetListReader.SetListNameLength, name);
        return Finalized(pcg, data);
    }

    // ----- Combis -----
    //
    // A combi is referenced only by combi-type Set List slots, so reorganizing combis
    // is safe as long as those slot references are retargeted to follow the combi.

    /// <summary>
    /// Returns a copy with two combis swapped. The combi records are exchanged and the
    /// combi-type Set List slot references are retargeted (A↔B), so every set list keeps
    /// loading the same combi.
    /// </summary>
    public static byte[] SwapCombis(PcgFile pcg, int bankA, int indexA, int bankB, int indexB)
    {
        ArgumentNullException.ThrowIfNull(pcg);
        var (offsetA, size) = LocateCombi(pcg, bankA, indexA);
        var (offsetB, sizeB) = LocateCombi(pcg, bankB, indexB);

        var data = (byte[])pcg.Data.Clone();
        if (offsetA != offsetB && size == sizeB)
        {
            for (int i = 0; i < size; i++)
                (data[offsetA + i], data[offsetB + i]) = (data[offsetB + i], data[offsetA + i]);

            if (pcg.FindFirst("SBK1") is not null)
                RetargetCombiReferences(data, GetLayout(pcg), bankA, indexA, bankB, indexB);
        }
        return Finalized(pcg, data);
    }

    /// <summary>Returns a copy with one combi copied over another. The destination is overwritten.</summary>
    public static byte[] CopyCombi(PcgFile pcg, int srcBank, int srcIndex, int dstBank, int dstIndex)
    {
        ArgumentNullException.ThrowIfNull(pcg);
        var (src, size) = LocateCombi(pcg, srcBank, srcIndex);
        var (dst, dstSize) = LocateCombi(pcg, dstBank, dstIndex);

        var data = (byte[])pcg.Data.Clone();
        if (src != dst && size == dstSize)
            Array.Copy(data, src, data, dst, size);
        return Finalized(pcg, data);
    }

    /// <summary>
    /// Returns a copy of <paramref name="destination"/> with one combi overwritten by a combi
    /// from another file. The whole record travels — name, timbres, parameters — but the timbre
    /// program references resolve against the destination's banks, so the combi plays whatever
    /// lives at those slots there.
    /// </summary>
    public static byte[] CopyCombiAcross(PcgFile source, int srcBank, int srcIndex,
                                         PcgFile destination, int dstBank, int dstIndex)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        var (srcOffset, srcSize) = LocateCombi(source, srcBank, srcIndex);
        var (dstOffset, dstSize) = LocateCombi(destination, dstBank, dstIndex);
        RequireSameRecordSize("Combi", srcSize, dstSize);

        var data = (byte[])destination.Data.Clone();
        Array.Copy(source.Data, srcOffset, data, dstOffset, dstSize);
        return Finalized(destination, data);
    }

    /// <summary>
    /// Applies a <see cref="DeepCopyPlan"/>: copies the plan's combi <em>and</em> the programs
    /// its timbres reference (planned copies into free slots; planned reuses point at programs
    /// the destination already holds), then rewrites the copied combi's timbre bytes to the new
    /// addresses so the copy keeps its sound. All writes land in one buffer with one checksum
    /// recompute. Timbres the plan skipped, and all KARMA settings, travel byte-for-byte.
    /// </summary>
    public static byte[] CopyCombiDeepAcross(PcgFile source, PcgFile destination,
                                             int dstBank, int dstIndex, DeepCopyPlan plan)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Error is not null)
            throw new InvalidOperationException(plan.Error);

        var (srcCombiOffset, srcCombiSize) = LocateCombi(source, plan.SourceBank, plan.SourceIndex);
        var (dstCombiOffset, dstCombiSize) = LocateCombi(destination, dstBank, dstIndex);
        RequireSameRecordSize("Combi", srcCombiSize, dstCombiSize);

        // Locate and re-validate every program mapping against the *current* destination —
        // a stale plan (slots filled or records changed since planning) must fail loudly
        // rather than overwrite something real.
        var writes = new List<(long SrcOffset, long DstOffset, int Size)>();
        var claimed = new HashSet<(int Bank, int Index)>();
        foreach (var m in plan.Programs)
        {
            if (PcgBankIdentity.ProgramBankType(destination, m.DestinationBank) != m.Type)
                throw new InvalidOperationException(
                    $"{PcgBankLabels.Program(m.DestinationBank)} is not a {PcgBankIdentity.TypeLabel(m.Type)} bank — " +
                    "recompute the plan and try again.");
            var (srcOffset, srcSize) = LocateProgram(source, m.SourceBank, m.SourceIndex);
            var (dstOffset, dstSize) = LocateProgram(destination, m.DestinationBank, m.DestinationIndex);
            RequireSameRecordSize("Program", srcSize, dstSize);

            if (m.Action == DeepCopyProgramAction.Copy)
            {
                var occupant = PcgText.ReadFixedString(destination.Data, dstOffset, BankNameLength);
                if (!PcgOrganizer.IsProgramPlaceholder(occupant) || !claimed.Add((m.DestinationBank, m.DestinationIndex)))
                    throw new InvalidOperationException(
                        "The plan no longer matches the destination file — recompute it and try again.");
                writes.Add((srcOffset, dstOffset, srcSize));
            }
            else if (m.KeepsDestinationVersion)
            {
                // Same name at the same address, by request — the bytes are allowed to differ.
                if (m.DestinationBank != m.SourceBank || m.DestinationIndex != m.SourceIndex ||
                    !string.Equals(PcgText.ReadFixedString(source.Data, srcOffset, BankNameLength).Trim(),
                                   PcgText.ReadFixedString(destination.Data, dstOffset, BankNameLength).Trim(),
                                   StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        "The plan no longer matches the destination file — recompute it and try again.");
            }
            else if (!source.Data.AsSpan((int)srcOffset, srcSize)
                         .SequenceEqual(destination.Data.AsSpan((int)dstOffset, dstSize)))
            {
                throw new InvalidOperationException(
                    "The plan no longer matches the destination file — recompute it and try again.");
            }
        }

        var data = (byte[])destination.Data.Clone();
        foreach (var (srcOffset, dstOffset, size) in writes)
            Array.Copy(source.Data, srcOffset, data, dstOffset, size);
        Array.Copy(source.Data, srcCombiOffset, data, dstCombiOffset, dstCombiSize);

        // Re-point the copied combi's timbres at where their programs landed. Writes go by
        // the plan's timbre indices, never by byte matching, so skipped timbres that happen
        // to share an address are left alone.
        foreach (var m in plan.Programs)
        {
            byte pcgId = (byte)PcgCatalog.ProgramBankPcgIdForIndex(m.DestinationBank);
            foreach (var t in m.Timbres)
            {
                long tOff = dstCombiOffset + CombiReader.TimbresOffset + (long)t * CombiReader.TimbreStride;
                if (CombiReader.TimbresOffset + (t + 1) * CombiReader.TimbreStride > dstCombiSize)
                    throw new InvalidOperationException($"Timbre {t + 1} lies outside the combi record.");
                data[tOff] = (byte)m.DestinationIndex;
                data[tOff + 1] = pcgId;
            }
        }

        return Finalized(destination, data);
    }

    /// <summary>Returns a copy with a combi's name field rewritten (24 chars, ASCII).</summary>
    public static byte[] RenameCombi(PcgFile pcg, int bank, int index, string name)
    {
        ArgumentNullException.ThrowIfNull(pcg);
        var (offset, _) = LocateCombi(pcg, bank, index);

        var data = (byte[])pcg.Data.Clone();
        PcgText.WriteFixedString(data, offset, BankNameLength, name);
        return Finalized(pcg, data);
    }

    /// <summary>
    /// Returns a copy with a combi's tempo rewritten. Stored as beats per minute ×100 in a
    /// little-endian pair at record+1304, which is why two decimal places survive and a third
    /// does not. Anything BPM-synced in the combi — delays, KARMA, LFOs set to tempo — follows
    /// this number, so setting it is what makes a delay land on the song's grid.
    /// </summary>
    public static byte[] SetCombiTempo(PcgFile pcg, int bank, int index, decimal bpm)
    {
        ArgumentNullException.ThrowIfNull(pcg);
        if (bpm is < 40m or > 300m)
            throw new ArgumentOutOfRangeException(nameof(bpm), bpm, "Tempo is 40.00–300.00 BPM.");
        var (offset, recordSize) = LocateCombi(pcg, bank, index);
        if (CombiReader.TempoOffset + 2 > recordSize)
            throw new InvalidOperationException("This file's combi records have no tempo field.");

        var data = (byte[])pcg.Data.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(
            data.AsSpan((int)offset + CombiReader.TempoOffset, 2),
            (ushort)decimal.Round(bpm * 100, 0, MidpointRounding.AwayFromZero));
        return Finalized(pcg, data);
    }

    /// <summary>
    /// Returns a copy with one timbre's MIDI channel rewritten. Channels are 0–15 for 1–16,
    /// and 16 means Gch — follow whatever the global channel is set to, which is what a layer
    /// wants if it is to sound from the keyboard on any instrument the file is loaded into.
    ///
    /// The channel shares its byte with the timbre's status in bits 5–7; this preserves it,
    /// mirroring <see cref="SetTimbreStatus"/>, which preserves the channel.
    /// </summary>
    public static byte[] SetTimbreMidiChannel(PcgFile pcg, int bank, int index, int timbre, int channel)
    {
        var (data, tOff) = CloneWithTimbre(pcg, bank, index, timbre);
        WriteMidiChannel(data, tOff, channel);
        return Finalized(pcg, data);
    }

    // ----- Combi timbre fields (188-byte timbre blocks at combi offset 4802) -----
    // NOTE: within each zone pair the TOP byte comes first (+37 key top / +38 key bottom;
    // +40 velocity top / +41 velocity bottom).

    /// <summary>Returns a copy with one timbre's key zone rewritten (notes 0–127,
    /// bottom ≤ top). Every other timbre byte is preserved.</summary>
    public static byte[] SetTimbreKeyZone(PcgFile pcg, int bank, int index, int timbre, int bottomKey, int topKey)
    {
        var (data, tOff) = CloneWithTimbre(pcg, bank, index, timbre);
        WriteKeyZone(data, tOff, bottomKey, topKey);
        return Finalized(pcg, data);
    }

    /// <summary>Returns a copy with one timbre's velocity zone rewritten (1–127,
    /// bottom ≤ top — the hardware's velocity floor is 1, not 0).</summary>
    public static byte[] SetTimbreVelocityZone(PcgFile pcg, int bank, int index, int timbre, int bottomVelocity, int topVelocity)
    {
        var (data, tOff) = CloneWithTimbre(pcg, bank, index, timbre);
        WriteVelocityZone(data, tOff, bottomVelocity, topVelocity);
        return Finalized(pcg, data);
    }

    /// <summary>Returns a copy with one timbre's volume (0–127) rewritten.</summary>
    public static byte[] SetTimbreVolume(PcgFile pcg, int bank, int index, int timbre, int volume)
    {
        var (data, tOff) = CloneWithTimbre(pcg, bank, index, timbre);
        WriteVolume(data, tOff, volume);
        return Finalized(pcg, data);
    }

    /// <summary>
    /// Returns a copy with every field of one timbre rewritten together — the whole layer in
    /// one pass. A <c>null</c> <see cref="TimbreSpec.ProgramBank"/> leaves the program
    /// reference alone, which is what a caller wants when something else has already pointed
    /// the timbre.
    ///
    /// This exists because each single-field setter clones the entire image, and building a
    /// combi means setting six fields on each of six layers. On a file of any size that is
    /// dozens of full-image copies for one user action, all of them large enough to land on
    /// the large object heap of a 32-bit host.
    /// </summary>
    public static byte[] SetTimbre(PcgFile pcg, int bank, int index, int timbre, TimbreSpec spec)
    {
        ArgumentNullException.ThrowIfNull(pcg);
        ArgumentNullException.ThrowIfNull(spec);
        int? pcgId = null;
        if (spec.ProgramBank is int programBank)
        {
            var (_, _, programCount) = LocateBank(pcg, "PRG1", programBank); // throws if absent
            if (spec.ProgramNumber < 0 || spec.ProgramNumber >= programCount)
                throw new ArgumentOutOfRangeException(nameof(spec), spec.ProgramNumber,
                    $"{PcgBankLabels.Program(programBank)} holds {programCount} programs.");
            pcgId = PcgCatalog.ProgramBankPcgIdForIndex(programBank);
        }

        var (data, tOff) = CloneWithTimbre(pcg, bank, index, timbre);
        if (pcgId is int id)
        {
            data[tOff] = (byte)spec.ProgramNumber;
            data[tOff + 1] = (byte)id;
        }
        WriteStatus(data, tOff, spec.Status);
        WriteMidiChannel(data, tOff, spec.MidiChannel);
        WriteKeyZone(data, tOff, spec.BottomKey, spec.TopKey);
        WriteVelocityZone(data, tOff, spec.BottomVelocity, spec.TopVelocity);
        WriteVolume(data, tOff, spec.Volume);
        return Finalized(pcg, data);
    }

    // One place per field where its bytes and its limits are written down, shared by the
    // single-field setters and the whole-timbre one.

    private static void WriteKeyZone(byte[] data, long tOff, int bottomKey, int topKey)
    {
        if (bottomKey is < 0 or > 127)
            throw new ArgumentOutOfRangeException(nameof(bottomKey), bottomKey, "Keys are 0–127.");
        if (topKey is < 0 or > 127)
            throw new ArgumentOutOfRangeException(nameof(topKey), topKey, "Keys are 0–127.");
        if (bottomKey > topKey)
            throw new ArgumentException("The bottom key must not be above the top key.", nameof(bottomKey));

        data[tOff + 37] = (byte)topKey;
        data[tOff + 38] = (byte)bottomKey;
    }

    private static void WriteVelocityZone(byte[] data, long tOff, int bottomVelocity, int topVelocity)
    {
        if (bottomVelocity is < 1 or > 127)
            throw new ArgumentOutOfRangeException(nameof(bottomVelocity), bottomVelocity, "Velocities are 1–127.");
        if (topVelocity is < 1 or > 127)
            throw new ArgumentOutOfRangeException(nameof(topVelocity), topVelocity, "Velocities are 1–127.");
        if (bottomVelocity > topVelocity)
            throw new ArgumentException("The bottom velocity must not exceed the top velocity.", nameof(bottomVelocity));

        data[tOff + 40] = (byte)topVelocity;
        data[tOff + 41] = (byte)bottomVelocity;
    }

    private static void WriteVolume(byte[] data, long tOff, int volume)
    {
        if (volume is < 0 or > 127)
            throw new ArgumentOutOfRangeException(nameof(volume), volume, "Timbre volume is 0–127.");
        data[tOff + 5] = (byte)volume;
    }

    private static void WriteStatus(byte[] data, long tOff, TimbreStatus status)
    {
        if (status is < TimbreStatus.Off or > TimbreStatus.Ex2)
            throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown timbre status.");
        data[tOff + 2] = (byte)((data[tOff + 2] & 0x1F) | ((int)status << 5));
    }

    private static void WriteMidiChannel(byte[] data, long tOff, int channel)
    {
        if (channel is < 0 or > 16)
            throw new ArgumentOutOfRangeException(nameof(channel), channel,
                "Channels are 0–15 for MIDI 1–16, or 16 for Gch.");
        data[tOff + 2] = (byte)((data[tOff + 2] & 0xE0) | channel);
    }

    /// <summary>Returns a copy with one timbre's transpose (−60..+60 semitones) rewritten.</summary>
    public static byte[] SetTimbreTranspose(PcgFile pcg, int bank, int index, int timbre, int semitones)
    {
        if (semitones is < -60 or > 60)
            throw new ArgumentOutOfRangeException(nameof(semitones), semitones, "Timbre transpose is −60..+60 semitones.");

        var (data, tOff) = CloneWithTimbre(pcg, bank, index, timbre);
        data[tOff + 7] = unchecked((byte)(sbyte)semitones);
        return Finalized(pcg, data);
    }

    /// <summary>
    /// Returns a copy with one timbre pointed at a different program. The timbre stores the
    /// program's bank as a hardware PcgId, not a list index. Any bank may be referenced —
    /// the HD-1/EXi rule governs moving program <em>records</em> between banks, not which
    /// bank a timbre plays from.
    /// </summary>
    public static byte[] SetTimbreProgram(PcgFile pcg, int bank, int index, int timbre,
                                          int programBank, int programNumber)
    {
        ArgumentNullException.ThrowIfNull(pcg);
        var (_, _, programCount) = LocateBank(pcg, "PRG1", programBank); // throws if absent
        if (programNumber < 0 || programNumber >= programCount)
            throw new ArgumentOutOfRangeException(nameof(programNumber), programNumber,
                $"{PcgBankLabels.Program(programBank)} holds {programCount} programs.");

        var (data, tOff) = CloneWithTimbre(pcg, bank, index, timbre);
        data[tOff] = (byte)programNumber;
        data[tOff + 1] = (byte)PcgCatalog.ProgramBankPcgIdForIndex(programBank);
        return Finalized(pcg, data);
    }

    /// <summary>
    /// Returns a copy with one timbre's status rewritten — Off silences the layer, Int plays
    /// it from an internal program. The status shares its byte with the timbre's MIDI
    /// channel (bits 0–4), which is preserved.
    /// </summary>
    public static byte[] SetTimbreStatus(PcgFile pcg, int bank, int index, int timbre, TimbreStatus status)
    {
        var (data, tOff) = CloneWithTimbre(pcg, bank, index, timbre);
        WriteStatus(data, tOff, status);
        return Finalized(pcg, data);
    }

    // Clones the image and returns it with the validated absolute offset of one timbre block.
    private static (byte[] Data, long TimbreOffset) CloneWithTimbre(PcgFile pcg, int bank, int index, int timbre)
    {
        ArgumentNullException.ThrowIfNull(pcg);
        if (timbre is < 0 or >= CombiReader.TimbresPerCombi)
            throw new ArgumentOutOfRangeException(nameof(timbre), timbre, "Timbres are 0–15.");
        var (offset, recordSize) = LocateCombi(pcg, bank, index);
        if (CombiReader.TimbresOffset + (timbre + 1) * CombiReader.TimbreStride > recordSize)
            throw new InvalidOperationException($"Timbre {timbre + 1} lies outside the combi record.");

        var data = (byte[])pcg.Data.Clone();
        return (data, offset + CombiReader.TimbresOffset + (long)timbre * CombiReader.TimbreStride);
    }

    /// <summary>
    /// Returns a copy with one combi bank's records rearranged in a single pass: the record at
    /// position <c>i</c> afterwards is the one that was at <c>newOrder[i]</c> (<paramref name="newOrder"/>
    /// must be a permutation of 0..count-1). Combi-type Set List slot references into the bank are
    /// retargeted to follow their records, so every set list keeps loading the same combi.
    /// </summary>
    public static byte[] ReorderCombis(PcgFile pcg, int bank, IReadOnlyList<int> newOrder)
    {
        ArgumentNullException.ThrowIfNull(pcg);
        var (recordsStart, recordSize, count) = LocateBank(pcg, "CMB1", bank);
        var newIndexOfOld = InverseOf(newOrder, count);

        var data = (byte[])pcg.Data.Clone();
        for (int i = 0; i < count; i++)
            if (newOrder[i] != i)
                Array.Copy(pcg.Data, recordsStart + (long)newOrder[i] * recordSize,
                           data, recordsStart + (long)i * recordSize, recordSize);

        if (pcg.FindFirst("SBK1") is not null)
            RetargetCombiReferences(data, GetLayout(pcg), bank, newIndexOfOld);
        return Finalized(pcg, data);
    }

    // Retargets combi-type slot references after a whole-bank permutation. newIndexOfOld maps each
    // record's old index to its new one; references into other banks are untouched.
    private static void RetargetCombiReferences(byte[] data, SetListLayout layout, int bank, int[] newIndexOfOld)
    {
        for (int setList = 0; setList < layout.Count; setList++)
        {
            long record = layout.RecordsStart + (long)setList * layout.RecordSize;
            for (int slot = 0; slot < layout.SlotsPerList; slot++)
            {
                long refOffset = record + SetListReader.RecordHeaderSize
                    + (long)slot * SetListReader.SlotSize + SetListReader.SlotRefOffset;
                if (refOffset + 3 > data.Length)
                    continue;
                if ((data[refOffset] & 0x03) != 0) // combi-type slots only
                    continue;
                if ((data[refOffset + 1] & 0x1F) != bank)
                    continue;

                int index = data[refOffset + 2] & 0x7F;
                if (index < newIndexOfOld.Length && newIndexOfOld[index] != index)
                    data[refOffset + 2] = (byte)((data[refOffset + 2] & 0x80) | (newIndexOfOld[index] & 0x7F));
            }
        }
    }

    // Validates that newOrder is a permutation of 0..count-1 and returns its inverse
    // (old record index → new record index).
    // Internal so SongEditor can derive the identical mapping when applying a program
    // reorder to a companion .SNG (mirrors LocateBank's internal precedent).
    internal static int[] InverseOf(IReadOnlyList<int> newOrder, int count)
    {
        ArgumentNullException.ThrowIfNull(newOrder);
        if (newOrder.Count != count)
            throw new ArgumentException($"Expected {count} entries, got {newOrder.Count}.", nameof(newOrder));

        var inverse = new int[count];
        Array.Fill(inverse, -1);
        for (int i = 0; i < count; i++)
        {
            int old = newOrder[i];
            if (old < 0 || old >= count || inverse[old] != -1)
                throw new ArgumentException("newOrder must be a permutation of 0..count-1.", nameof(newOrder));
            inverse[old] = i;
        }
        return inverse;
    }

    private const int BankSubHeaderSize = 12;
    private const int BankNameLength = 24;

    // Combi name is at record offset 0; bank data is a 12-byte sub-header then records.
    internal static (long Offset, int RecordSize) LocateCombi(PcgFile pcg, int bank, int index)
    {
        var (recordsStart, recordSize, count) = LocateBank(pcg, "CMB1", bank);
        if (index < 0 || index >= count)
            throw new ArgumentOutOfRangeException(nameof(index));
        return (recordsStart + (long)index * recordSize, recordSize);
    }

    // Locates one bank's fixed-size record table (12-byte sub-header: count, record size).
    // Banks are addressed by canonical list index; partial files may not carry every bank.
    // Internal so PcgDeepCopy can address records without re-parsing sub-headers.
    internal static (long RecordsStart, int RecordSize, int Count) LocateBank(PcgFile pcg, string sectionId, int bank)
    {
        if (pcg.FindFirst(sectionId) is null)
            throw new InvalidOperationException($"This file has no {SectionNoun(sectionId)} data.");
        var banks = PcgBankIdentity.CanonicalBanks(pcg, sectionId);
        if (bank < 0 || bank >= banks.Count)
            throw new ArgumentOutOfRangeException(nameof(bank));
        var chunk = banks[bank]
            ?? throw new InvalidOperationException(
                $"This file doesn't carry {SectionNoun(sectionId)} bank {SectionBankLabel(sectionId, bank)}.");

        long baseOffset = chunk.DataOffset;
        int count = (int)BinaryPrimitives.ReadUInt32BigEndian(pcg.Data.AsSpan((int)baseOffset, 4));
        int recordSize = (int)BinaryPrimitives.ReadUInt32BigEndian(pcg.Data.AsSpan((int)baseOffset + 4, 4));
        long recordsStart = baseOffset + BankSubHeaderSize;
        if (count < 0 || recordSize <= 0 || recordsStart + (long)count * recordSize > pcg.Data.Length)
            throw new InvalidOperationException(
                $"{SectionNoun(sectionId)} bank {SectionBankLabel(sectionId, bank)} looks damaged — try re-exporting the backup.");
        return (recordsStart, recordSize, count);
    }

    // Musician-facing names for the sections whose errors can surface in the UI.
    private static string SectionNoun(string sectionId) => sectionId switch
    {
        "PRG1" => "program",
        "CMB1" => "combi",
        "DKT1" => "drum kit",
        "WSQ1" => "wave sequence",
        _ => sectionId,
    };

    private static string SectionBankLabel(string sectionId, int bank) => sectionId switch
    {
        "PRG1" => PcgBankLabels.Program(bank),
        "CMB1" => PcgBankLabels.Combi(bank),
        "DKT1" => PcgBankLabels.DrumKit(bank),
        "WSQ1" => PcgBankLabels.WaveSequence(bank),
        _ => bank.ToString(),
    };

    private static void RetargetCombiReferences(byte[] data, SetListLayout layout, int bankA, int indexA, int bankB, int indexB)
    {
        for (int setList = 0; setList < layout.Count; setList++)
        {
            long record = layout.RecordsStart + (long)setList * layout.RecordSize;
            for (int slot = 0; slot < layout.SlotsPerList; slot++)
            {
                long refOffset = record + SetListReader.RecordHeaderSize
                    + (long)slot * SetListReader.SlotSize + SetListReader.SlotRefOffset;
                if (refOffset + 3 > data.Length)
                    continue;

                // Only retarget true Combi-type slots. Type = B0 & 0x03 (Combi=0,
                // Program=1, Song=2); Program and Song slots must be left untouched.
                if ((data[refOffset] & 0x03) != 0)
                    continue;

                int bank = data[refOffset + 1] & 0x1F;
                int index = data[refOffset + 2] & 0x7F;
                if (bank == bankA && index == indexA)
                    WriteSlotReference(data, refOffset, bankB, indexB);
                else if (bank == bankB && index == indexB)
                    WriteSlotReference(data, refOffset, bankA, indexA);
            }
        }
    }

    // Rewrites bank (B1, low 5 bits) and number (B2, low 7 bits), preserving the other bits.
    internal static void WriteSlotReference(byte[] data, long refOffset, int bank, int index)
    {
        data[refOffset + 1] = (byte)((data[refOffset + 1] & 0xE0) | (bank & 0x1F));
        data[refOffset + 2] = (byte)((data[refOffset + 2] & 0x80) | (index & 0x7F));
    }

    // Every edit ends here: bring the set-list name directory back in step with the set-list
    // records (so slot and list edits never leave it stale), then recompute per-chunk checksums
    // so the hardware accepts the file.
    internal static byte[] Finalized(PcgFile pcg, byte[] data)
    {
        SetListNameDirectory.Sync(pcg, data);
        PcgChecksum.Recompute(pcg, data);
        return data;
    }

    // ----- Programs -----
    //
    // A program is referenced by combi timbres (number @ timbre+0, bank PcgId @ timbre+1) and by
    // program-type Set List slots (bank PcgId @ slot+25, number @ slot+26). Reorganizing programs
    // is safe only if both reference graphs are retargeted to follow the moved records.

    /// <summary>
    /// Returns a copy with two programs swapped. The records are exchanged and every combi timbre
    /// and program-type Set List slot that referenced them is retargeted (A↔B), so the file keeps
    /// loading the same program everywhere.
    /// </summary>
    public static byte[] SwapPrograms(PcgFile pcg, int bankA, int indexA, int bankB, int indexB)
    {
        ArgumentNullException.ThrowIfNull(pcg);
        RequireSameProgramBankType(pcg, bankA, pcg, bankB);
        var (offsetA, size) = LocateProgram(pcg, bankA, indexA);
        var (offsetB, sizeB) = LocateProgram(pcg, bankB, indexB);

        var data = (byte[])pcg.Data.Clone();
        if (offsetA != offsetB && size == sizeB)
        {
            for (int i = 0; i < size; i++)
                (data[offsetA + i], data[offsetB + i]) = (data[offsetB + i], data[offsetA + i]);

            RetargetProgramReferences(pcg, data, bankA, indexA, bankB, indexB);
        }
        return Finalized(pcg, data);
    }

    /// <summary>Returns a copy with one program copied over another. The destination is overwritten.</summary>
    public static byte[] CopyProgram(PcgFile pcg, int srcBank, int srcIndex, int dstBank, int dstIndex)
    {
        ArgumentNullException.ThrowIfNull(pcg);
        RequireSameProgramBankType(pcg, srcBank, pcg, dstBank);
        var (src, size) = LocateProgram(pcg, srcBank, srcIndex);
        var (dst, dstSize) = LocateProgram(pcg, dstBank, dstIndex);

        var data = (byte[])pcg.Data.Clone();
        if (src != dst && size == dstSize)
            Array.Copy(data, src, data, dst, size);
        return Finalized(pcg, data);
    }

    /// <summary>
    /// Returns a copy of <paramref name="destination"/> with one program overwritten by a
    /// program from another file (whole record: name + parameters).
    /// </summary>
    public static byte[] CopyProgramAcross(PcgFile source, int srcBank, int srcIndex,
                                           PcgFile destination, int dstBank, int dstIndex)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        RequireSameProgramBankType(source, srcBank, destination, dstBank);
        var (srcOffset, srcSize) = LocateProgram(source, srcBank, srcIndex);
        var (dstOffset, dstSize) = LocateProgram(destination, dstBank, dstIndex);
        RequireSameRecordSize("Program", srcSize, dstSize);

        var data = (byte[])destination.Data.Clone();
        Array.Copy(source.Data, srcOffset, data, dstOffset, dstSize);
        return Finalized(destination, data);
    }

    /// <summary>
    /// Why <see cref="ChangeEmptyProgramBankType"/> can't run on a bank, or null when it can.
    /// The bank must exist, have a known engine type, and hold nothing but Init/empty
    /// placeholders; and an Init record of the other type must be on hand, either in the
    /// file itself or in <paramref name="donor"/> (any second file from the same model).
    /// </summary>
    public static string? WhyProgramBankTypeCannotChange(PcgFile pcg, int bank, PcgFile? donor = null)
    {
        ArgumentNullException.ThrowIfNull(pcg);
        if (PcgBankIdentity.ProgramBankType(pcg, bank) is not { } current)
            return "This bank's type can't be read from the file.";
        var (start, size, count) = LocateBank(pcg, "PRG1", bank);
        for (int i = 0; i < count; i++)
            if (!PcgOrganizer.IsProgramPlaceholder(PcgText.ReadFixedString(pcg.Data, start + (long)i * size, BankNameLength)))
                return "Only an empty bank can change type — this one still holds programs.";
        var target = Other(current);
        if (FindInitProgramRecord(pcg, target, size) is null &&
            (donor is null || FindInitProgramRecord(donor, target, size) is null))
            return $"No Init {PcgBankIdentity.TypeLabel(target)} program is on hand to fill the bank with. " +
                   $"Open a second file that has a free {PcgBankIdentity.TypeLabel(target)} slot (Copy tab) and try again.";
        return null;
    }

    /// <summary>
    /// Returns a copy with an <em>empty</em> program bank switched to the other engine type
    /// (HD-1 ↔ EXi): the bank's chunk id changes and every record becomes an Init program of
    /// the new type, taken verbatim from an Init record the instrument itself wrote — the
    /// commonest one in this file's banks of that type, else in <paramref name="donor"/>'s.
    /// Nothing else moves. This is what the instrument's own "set program bank type" does to
    /// an empty bank, done in the file.
    /// </summary>
    public static byte[] ChangeEmptyProgramBankType(PcgFile pcg, int bank, PcgFile? donor = null)
    {
        if (WhyProgramBankTypeCannotChange(pcg, bank, donor) is { } why)
            throw new InvalidOperationException(why);

        var target = Other(PcgBankIdentity.ProgramBankType(pcg, bank)!.Value);
        var (start, size, count) = LocateBank(pcg, "PRG1", bank);
        var init = FindInitProgramRecord(pcg, target, size) ?? FindInitProgramRecord(donor!, target, size)!;
        var chunk = PcgBankIdentity.CanonicalBanks(pcg, "PRG1")[bank]!;

        var data = (byte[])pcg.Data.Clone();
        System.Text.Encoding.ASCII.GetBytes(target == ProgramBankType.Exi ? "MBK1" : "PBK1")
            .CopyTo(data, (int)chunk.Offset);
        for (int i = 0; i < count; i++)
            init.CopyTo(data, start + (long)i * size);
        return Finalized(pcg, data);
    }

    private static ProgramBankType Other(ProgramBankType type) =>
        type == ProgramBankType.Hd1 ? ProgramBankType.Exi : ProgramBankType.Hd1;

    // The commonest placeholder-named record among a file's banks of one engine type (ties go
    // to the first seen), or null when it has none of that record size.
    private static byte[]? FindInitProgramRecord(PcgFile pcg, ProgramBankType type, int recordSize)
    {
        var banks = PcgBankIdentity.CanonicalBanks(pcg, "PRG1");
        var seen = new List<(byte[] Record, int Count)>();
        for (int bank = 0; bank < banks.Count; bank++)
        {
            if (banks[bank] is null || PcgBankIdentity.TypeFromChunkId(banks[bank]!.Id) != type)
                continue;
            var (start, size, count) = LocateBank(pcg, "PRG1", bank);
            if (size != recordSize)
                continue;
            for (int i = 0; i < count; i++)
            {
                long offset = start + (long)i * size;
                if (!PcgOrganizer.IsProgramPlaceholder(PcgText.ReadFixedString(pcg.Data, offset, BankNameLength)))
                    continue;
                var record = pcg.Data.AsSpan((int)offset, size);
                int at = -1;
                for (int s = 0; s < seen.Count && at < 0; s++)
                    if (record.SequenceEqual(seen[s].Record))
                        at = s;
                if (at < 0) seen.Add((record.ToArray(), 1));
                else seen[at] = (seen[at].Record, seen[at].Count + 1);
            }
        }
        return seen.Count == 0 ? null : seen.MaxBy(s => s.Count).Record;
    }

    // Cross-file copies land raw bytes at computed offsets, so mismatched record layouts
    // (different models, or different OS versions that resized records) must be refused.
    private static void RequireSameRecordSize(string what, int srcSize, int dstSize)
    {
        if (srcSize != dstSize)
            throw new InvalidOperationException(
                $"{what} records differ in size ({srcSize} vs {dstSize} bytes) — " +
                "the files don't appear to be from the same model.");
    }

    // Program records are engine-specific (HD-1 vs EXi, carried by the bank chunk id); the
    // hardware refuses a file whose records sit in a bank of the other type. Unknown types
    // (positional-fallback files) are not blocked — only a definite mismatch is.
    internal static void RequireSameProgramBankType(PcgFile source, int srcBank, PcgFile destination, int dstBank)
    {
        var srcType = PcgBankIdentity.ProgramBankType(source, srcBank);
        var dstType = PcgBankIdentity.ProgramBankType(destination, dstBank);
        if (srcType is null || dstType is null || srcType == dstType)
            return;
        throw new InvalidOperationException(
            $"{PcgBankLabels.Program(dstBank)} is {PcgBankIdentity.TypeLabelWithArticle(dstType.Value)} bank but the source " +
            $"program is {PcgBankIdentity.TypeLabel(srcType.Value)} — the instrument refuses mixed banks. " +
            $"Pick {PcgBankIdentity.TypeLabelWithArticle(srcType.Value)} destination bank.");
    }

    /// <summary>Returns a copy with a program's name field rewritten (24 chars, ASCII).</summary>
    public static byte[] RenameProgram(PcgFile pcg, int bank, int index, string name)
    {
        ArgumentNullException.ThrowIfNull(pcg);
        var (offset, _) = LocateProgram(pcg, bank, index);

        var data = (byte[])pcg.Data.Clone();
        PcgText.WriteFixedString(data, offset, BankNameLength, name);
        return Finalized(pcg, data);
    }

    /// <summary>
    /// Returns a copy with one program bank's records rearranged in a single pass: the record at
    /// position <c>i</c> afterwards is the one that was at <c>newOrder[i]</c> (<paramref name="newOrder"/>
    /// must be a permutation of 0..count-1). Every combi timbre and program-type Set List slot that
    /// references the bank is retargeted to follow its record, so the file keeps loading the same
    /// program everywhere.
    /// </summary>
    public static byte[] ReorderPrograms(PcgFile pcg, int bank, IReadOnlyList<int> newOrder)
    {
        ArgumentNullException.ThrowIfNull(pcg);
        var (recordsStart, recordSize, count) = LocateBank(pcg, "PRG1", bank);
        var newIndexOfOld = InverseOf(newOrder, count);

        var data = (byte[])pcg.Data.Clone();
        for (int i = 0; i < count; i++)
            if (newOrder[i] != i)
                Array.Copy(pcg.Data, recordsStart + (long)newOrder[i] * recordSize,
                           data, recordsStart + (long)i * recordSize, recordSize);

        RetargetProgramReferences(pcg, data, bank, newIndexOfOld);
        return Finalized(pcg, data);
    }

    /// <summary>
    /// A run of fixed-size records that each carry a 16-timbre set at
    /// <see cref="CombiReader.TimbresOffset"/>. Combi banks are the only source inside a
    /// .PCG, but the vendor SysEx dump documents a song as the same 7810-byte timbre set
    /// followed by its control block, so a companion .SNG's songs can be handed to the same
    /// retargeting walk over that file's own bytes.
    /// </summary>
    internal readonly record struct TimbreSetRegion(long RecordsStart, int RecordSize, int Count);

    /// <summary>Every combi bank in the file, as timbre-set regions.</summary>
    internal static IEnumerable<TimbreSetRegion> CombiTimbreRegions(PcgFile pcg, byte[] data)
    {
        var cmb = pcg.FindFirst("CMB1");
        if (cmb is null)
            yield break;

        foreach (var bankChunk in cmb.Children)
        {
            long baseOffset = bankChunk.DataOffset;
            if (baseOffset + BankSubHeaderSize > data.Length)
                continue;
            yield return new TimbreSetRegion(
                baseOffset + BankSubHeaderSize,
                (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan((int)baseOffset + 4, 4)),
                (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan((int)baseOffset, 4)));
        }
    }

    /// <summary>
    /// Visits the program reference of every timbre in the given regions. The callback gets
    /// the offset of the timbre's program-number byte; the bank PcgId is the byte after it.
    /// </summary>
    internal static void ForEachTimbreProgramRef(byte[] data, IEnumerable<TimbreSetRegion> regions,
                                                 Action<long> visit)
    {
        foreach (var region in regions)
        {
            for (int i = 0; i < region.Count; i++)
            {
                long record = region.RecordsStart + (long)i * region.RecordSize;
                if (record + region.RecordSize > data.Length)
                    break;
                for (int t = 0; t < CombiReader.TimbresPerCombi; t++)
                {
                    long tOff = record + CombiReader.TimbresOffset + (long)t * CombiReader.TimbreStride;
                    if (tOff + 1 >= data.Length)
                        break;
                    visit(tOff);
                }
            }
        }
    }

    // Retargets both program reference graphs after a whole-bank permutation. newIndexOfOld maps
    // each record's old index to its new one; references into other banks are untouched, and the
    // bank byte never changes because the permutation stays within one bank.
    private static void RetargetProgramReferences(PcgFile pcg, byte[] data, int bank, int[] newIndexOfOld)
    {
        // Combi timbres. Each timbre: number @ +0, bank PcgId @ +1.
        ForEachTimbreProgramRef(data, CombiTimbreRegions(pcg, data), tOff =>
        {
            if (PcgCatalog.ProgramBankIndexForPcgId(data[tOff + 1]) != bank)
                return;
            int number = data[tOff];
            if (number < newIndexOfOld.Length && newIndexOfOld[number] != number)
                data[tOff] = (byte)newIndexOfOld[number];
        });

        // Program-type Set List slots (SBK1): bank PcgId in low 5 bits of +25, number in low 7 of +26.
        if (pcg.FindFirst("SBK1") is not null)
        {
            var layout = GetLayout(pcg);
            for (int setList = 0; setList < layout.Count; setList++)
            {
                long record = layout.RecordsStart + (long)setList * layout.RecordSize;
                for (int slot = 0; slot < layout.SlotsPerList; slot++)
                {
                    long refOffset = record + SetListReader.RecordHeaderSize
                        + (long)slot * SetListReader.SlotSize + SetListReader.SlotRefOffset;
                    if (refOffset + 2 >= data.Length)
                        continue;
                    if ((data[refOffset] & 0x03) != 1) // program-type slots only (Program == 1)
                        continue;
                    if (PcgCatalog.ProgramBankIndexForPcgId(data[refOffset + 1] & 0x1F) != bank)
                        continue;

                    int number = data[refOffset + 2] & 0x7F;
                    if (number < newIndexOfOld.Length && newIndexOfOld[number] != number)
                        data[refOffset + 2] = (byte)((data[refOffset + 2] & 0x80) | (newIndexOfOld[number] & 0x7F));
                }
            }
        }
    }

    // Program name is at record offset 0; bank data is a 12-byte sub-header then fixed records.
    internal static (long Offset, int RecordSize) LocateProgram(PcgFile pcg, int bank, int index)
    {
        var (recordsStart, recordSize, count) = LocateBank(pcg, "PRG1", bank);
        if (index < 0 || index >= count)
            throw new ArgumentOutOfRangeException(nameof(index));
        return (recordsStart + (long)index * recordSize, recordSize);
    }

    // Retargets both reference graphs after the programs at (bankA,indexA)/(bankB,indexB) swap.
    // Banks here are list indices; references store a PcgId, so we map both ways.
    private static void RetargetProgramReferences(PcgFile pcg, byte[] data, int bankA, int indexA, int bankB, int indexB)
    {
        int pcgIdA = PcgCatalog.ProgramBankPcgIdForIndex(bankA);
        int pcgIdB = PcgCatalog.ProgramBankPcgIdForIndex(bankB);

        // Combi timbres. Each timbre: number @ +0, bank PcgId @ +1.
        ForEachTimbreProgramRef(data, CombiTimbreRegions(pcg, data), tOff =>
        {
            int mapped = PcgCatalog.ProgramBankIndexForPcgId(data[tOff + 1]);
            int number = data[tOff];
            if (mapped == bankA && number == indexA)
            {
                data[tOff] = (byte)indexB;
                data[tOff + 1] = (byte)pcgIdB;
            }
            else if (mapped == bankB && number == indexB)
            {
                data[tOff] = (byte)indexA;
                data[tOff + 1] = (byte)pcgIdA;
            }
        });

        // Program-type Set List slots (SBK1): bank PcgId in low 5 bits of +25, number in low 7 of +26.
        if (pcg.FindFirst("SBK1") is not null)
        {
            var layout = GetLayout(pcg);
            for (int setList = 0; setList < layout.Count; setList++)
            {
                long record = layout.RecordsStart + (long)setList * layout.RecordSize;
                for (int slot = 0; slot < layout.SlotsPerList; slot++)
                {
                    long refOffset = record + SetListReader.RecordHeaderSize
                        + (long)slot * SetListReader.SlotSize + SetListReader.SlotRefOffset;
                    if (refOffset + 2 >= data.Length)
                        continue;
                    if ((data[refOffset] & 0x03) != 1) // program-type slots only (Program == 1)
                        continue;

                    int mapped = PcgCatalog.ProgramBankIndexForPcgId(data[refOffset + 1] & 0x1F);
                    int number = data[refOffset + 2] & 0x7F;
                    if (mapped == bankA && number == indexA)
                        WriteSlotReference(data, refOffset, pcgIdB, indexB);
                    else if (mapped == bankB && number == indexB)
                        WriteSlotReference(data, refOffset, pcgIdA, indexA);
                }
            }
        }
    }

    // ----- Set List layout helpers -----

    internal readonly record struct SetListLayout(long RecordsStart, int RecordSize, int Count, int SlotsPerList);

    internal static SetListLayout GetLayout(PcgFile pcg)
    {
        ArgumentNullException.ThrowIfNull(pcg);
        var sbk = pcg.FindFirst("SBK1")
            ?? throw new InvalidOperationException("This file has no set lists.");

        long baseOffset = sbk.DataOffset;
        int count = (int)BinaryPrimitives.ReadUInt32BigEndian(pcg.Data.AsSpan((int)baseOffset, 4));
        int recordSize = (int)BinaryPrimitives.ReadUInt32BigEndian(pcg.Data.AsSpan((int)baseOffset + 4, 4));
        int slotsPerList = (recordSize - SetListReader.RecordHeaderSize) / SetListReader.SlotSize;
        return new SetListLayout(baseOffset + SetListReader.SubHeaderSize, recordSize, count, slotsPerList);
    }

    // Internal so PcgOrganizer can size slot permutations without re-parsing the layout
    // (mirrors LocateBank's internal precedent).
    internal static int SetListSlotsPerList(PcgFile pcg) => GetLayout(pcg).SlotsPerList;

    private static long RecordOffset(SetListLayout layout, int setListIndex) =>
        layout.RecordsStart + (long)setListIndex * layout.RecordSize;

    private static long SlotOffset(SetListLayout layout, int setListIndex, int slot) =>
        RecordOffset(layout, setListIndex) + SetListReader.RecordHeaderSize + (long)slot * SetListReader.SlotSize;

    private static void ValidateSetList(SetListLayout layout, int setListIndex)
    {
        if (setListIndex < 0 || setListIndex >= layout.Count)
            throw new ArgumentOutOfRangeException(nameof(setListIndex));
    }

    private static void ValidateSlot(SetListLayout layout, int setListIndex, int slot, string paramName)
    {
        ValidateSetList(layout, setListIndex);
        if (slot < 0 || slot >= layout.SlotsPerList)
            throw new ArgumentOutOfRangeException(paramName);
    }
}
