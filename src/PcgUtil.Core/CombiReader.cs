using System.Buffers.Binary;

namespace PcgUtil.Core;

/// <summary>
/// Decodes Combis and their timbres from the <c>CMB1</c> chunk.
///
/// Each combi bank is a 12-byte sub-header (count, record size) followed by fixed records.
/// Within a record (7810 bytes on this hardware): 24-byte name @ 0, tempo ×100 (LE16) @ 1304,
/// category/sub-category @ 4790 (bits 0–4 / 5–7), favorite @ 4791 bit 0, and the 16 timbres as
/// a 188-byte-strided array starting at 4802 (16 × 188 fills the record exactly).
/// Per timbre: program number @ +0, bank PcgId @ +1, MIDI channel / status @ +2 (bits 0–4 /
/// 5–7), volume @ +5, bend range @ +6 (signed semitones), transpose @ +7 (signed), detune
/// @ +8 (LE16, cents), portamento @ +36, mute @ +34 bit 7, key zone top/bottom @ +37/+38,
/// velocity zone top/bottom @ +40/+41.
/// Bend range and portamento each carry a "follow the program" sentinel one step outside
/// their range (bend −25, portamento 0xFF) — read off the value distribution over ~13k live
/// timbres: bend holds only musical semitone counts (0/2/4/6/12/24) beside a sentinel that
/// covers 84% of the sample and every timbre of a vendor pack; portamento likewise pairs
/// times 0–64 with a dominant 0xFF. Prior-art offsets plus those statistics — unlike the
/// zones (§15) these two have no hardware round-trip behind them, and nothing writes them.
/// The four KARMA modules' GE selects are LE16 at record offsets 1814/2558/3302/4046
/// (flat id: 0–2047 preset, 2048+ user — see <see cref="Combi.KarmaGeLabel"/>); verified by
/// matching a vendor pack's MIDI-converted GEs to the combis that play them. Each select
/// heads a 744-byte KARMA module block (the module number sits at block +3).
/// Effects: 12 insert-effect slots of 74 bytes starting at 88, then MFX1/MFX2/TFX1/TFX2 at
/// 976/1044/1116/1184. Within a slot, +0 is the effect type (0 = none, else 1–197 per the
/// Parameter Guide) and +1 bit 6 is the on/off switch. Located by byte statistics over the
/// factory banks (type histogram bounded by the published effect list, Init combis all-zero
/// at exactly these offsets, a master reverb on 96% of factory combis at MFX2).
/// Offsets re-derived from PCG Tools and verified against real files — program resolution at
/// ~99.7%, and key/velocity zones match a vendor pack's prose zone descriptions exactly
/// (e.g. "F#3 to B3 velocity has tight bell" decodes to keys 54–59, velocity 89–127).
/// </summary>
public static class CombiReader
{
    public const int TimbresOffset = 4802;
    public const int TimbreStride = 188;
    public const int TimbresPerCombi = 16;
    public const int NameLength = 24;
    private const int SubHeaderSize = 12;
    public const int TempoOffset = 1304;   // BPM ×100, LE16 — PcgEditor.SetCombiTempo writes here
    private const int CategoryOffset = 4790;
    public const int FavoriteOffset = 4791; // = CategoryOffset + 1 (hardware-verified 2026-07-18)
    public const int FavoriteBit = 0x01;

    // Per-timbre bend range and portamento, both of which can defer to the timbre's program
    // ("PRG" on the instrument) via a sentinel one step outside their value range.
    private const int BendRangeOffset = 6;
    private const int BendFollowsProgram = -25;      // -24..+24 are real semitone values
    private const int PortamentoOffset = 36;
    private const int PortamentoFollowsProgram = 0xFF; // 0 = off, 1-127 = time
    private static readonly int[] KarmaGeSelectOffsets = { 1814, 2558, 3302, 4046 };

    // The effect region is byte-identical between combi and program records (vendor dump,
    // confirmed by scanning ~24k program IFX slots with zero range violations), so these are
    // internal: ProgramReader shares the decode and ProgramFxCopy moves whole slots between
    // the two record kinds.
    internal const int IfxBase = 88;
    internal const int IfxStride = 74;
    internal const int IfxCount = 12;
    internal static readonly int[] MasterFxOffsets = { 976, 1044, 1116, 1184 }; // MFX1, MFX2, TFX1, TFX2
    internal const int FxOnBit = 0x40;    // in the flag byte at slot +1
    internal const int FxChainBit = 0x80; // slot +1 bit 7: chained into the next linked slot
    internal const int FxChainToOffset = 2; // slot +2 bits 0-3: the 1-based IFX this slot feeds

    public static IReadOnlyList<Combi> Read(PcgFile pcg)
    {
        ArgumentNullException.ThrowIfNull(pcg);
        var banks = PcgBankIdentity.CanonicalBanks(pcg, "CMB1");

        var data = pcg.Data;
        var combis = new List<Combi>();
        for (int bank = 0; bank < banks.Count; bank++)
        {
            if (banks[bank] is not { } chunk)
                continue; // bank not carried by this file
            long baseOffset = chunk.DataOffset;
            if (baseOffset + SubHeaderSize > data.Length)
                continue;

            int count = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan((int)baseOffset, 4));
            int recordSize = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan((int)baseOffset + 4, 4));
            if (count <= 0 || recordSize <= 0)
                continue;
            long recordsStart = baseOffset + SubHeaderSize;

            for (int i = 0; i < count; i++)
            {
                long record = recordsStart + (long)i * recordSize;
                if (record + recordSize > data.Length)
                    break;

                combis.Add(new Combi
                {
                    Bank = bank,
                    Index = i,
                    Name = PcgText.ReadFixedString(data, record, NameLength),
                    Category = recordSize > CategoryOffset ? data[record + CategoryOffset] & 0x1F : 0,
                    SubCategory = recordSize > CategoryOffset ? (data[record + CategoryOffset] >> 5) & 0x07 : 0,
                    Favorite = recordSize > FavoriteOffset && (data[record + FavoriteOffset] & FavoriteBit) != 0,
                    Tempo = recordSize >= TempoOffset + 2
                        ? BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan((int)record + TempoOffset, 2)) / 100m
                        : 0m,
                    KarmaGeIds = KarmaGeSelectOffsets
                        .Where(o => recordSize >= o + 2)
                        .Select(o => (int)BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan((int)record + o, 2)))
                        .ToList(),
                    Effects = ReadEffects(data, record, recordSize),
                    Timbres = ReadTimbres(data, record, recordSize),
                });
            }
        }
        return combis;
    }

    /// <summary>
    /// Decodes the sixteen effect slots of a record. Internal because programs carry the
    /// identical region at the identical offsets, so <see cref="ProgramReader"/> shares this
    /// rather than repeating it.
    /// </summary>
    internal static IReadOnlyList<CombiEffect> ReadEffects(byte[] data, long record, int recordSize)
    {
        var effects = new List<CombiEffect>(IfxCount + MasterFxOffsets.Length);
        for (int slot = 0; slot < IfxCount + MasterFxOffsets.Length; slot++)
        {
            int offset = slot < IfxCount ? IfxBase + slot * IfxStride : MasterFxOffsets[slot - IfxCount];
            if (offset + 3 > recordSize || record + offset + 3 > data.Length)
                break;
            byte flag = data[record + offset + 1];
            effects.Add(new CombiEffect(
                (EffectSlot)slot,
                data[record + offset],
                (flag & FxOnBit) != 0,
                ChainOn: slot < IfxCount && (flag & FxChainBit) != 0,
                ChainTo: slot < IfxCount ? data[record + offset + FxChainToOffset] & 0x0F : 0));
        }
        return effects;
    }

    /// <summary>
    /// Decodes the sixteen timbres of a record that carries a timbre set at
    /// <see cref="TimbresOffset"/>. Internal because a song stores its track timbres in the
    /// identical layout, so <see cref="SongReader"/> shares this decoder rather than
    /// repeating the offsets.
    /// </summary>
    internal static IReadOnlyList<CombiTimbre> ReadTimbres(byte[] data, long record, int recordSize)
    {
        var timbres = new List<CombiTimbre>(TimbresPerCombi);
        for (int t = 0; t < TimbresPerCombi; t++)
        {
            long tOff = record + TimbresOffset + (long)t * TimbreStride;
            if (TimbresOffset + (t + 1) * TimbreStride > recordSize || tOff + TimbreStride > data.Length)
                break;

            int statusBits = (data[tOff + 2] >> 5) & 0x07; // bits 5–7
            timbres.Add(new CombiTimbre
            {
                Index = t,
                ProgramNumber = data[tOff],
                ProgramBankPcgId = data[tOff + 1],
                Status = statusBits <= (int)TimbreStatus.Ex2 ? (TimbreStatus)statusBits : TimbreStatus.Off,
                MidiChannel = data[tOff + 2] & 0x1F,
                Volume = data[tOff + 5],
                Transpose = (sbyte)data[tOff + 7],
                Detune = BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan((int)tOff + 8, 2)),
                Mute = (data[tOff + 34] & 0x80) != 0,
                TopKey = data[tOff + 37],
                BottomKey = data[tOff + 38],
                TopVelocity = data[tOff + 40],
                BottomVelocity = data[tOff + 41],
                BendRange = (sbyte)data[tOff + BendRangeOffset] is var bend && bend == BendFollowsProgram
                    ? null : bend,
                Portamento = data[tOff + PortamentoOffset] is var porta && porta == PortamentoFollowsProgram
                    ? null : porta,
            });
        }
        return timbres;
    }
}
