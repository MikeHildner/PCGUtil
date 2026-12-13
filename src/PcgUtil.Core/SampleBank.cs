using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace PcgUtil.Core;

/// <summary>Decoded audio ready to become a sample: 16-bit, mono (<see cref="Right"/> null) or stereo.</summary>
public sealed record SampleAudio(int SampleRate, short[] Left, short[]? Right)
{
    public bool Stereo => Right is not null;
    public int Frames => Left.Length;
    public double Seconds => SampleRate > 0 ? (double)Frames / SampleRate : 0;
}

/// <summary>One multisample a user sample bank lists, by its number and 24-character name.</summary>
public sealed record SampleBankMultisample(int Number, string Name);

/// <summary>What a user sample bank's two index files say it holds.</summary>
public sealed record SampleBankIndex(
    string Name, string Uuid, IReadOnlyList<SampleBankMultisample> Multisamples, int SampleCount);

/// <summary>A file to write, by its path relative to the folder that holds the bank's index files.</summary>
public sealed record SampleBankFile(string Path, byte[] Data);

/// <summary>
/// The outcome of adding one sound: the two rewritten index files plus the new multisample
/// and sample files. Nothing the bank already held is rewritten, so these files are
/// copied over the bank on disk and every existing sample stays as it was.
/// </summary>
public sealed record SampleBankAddition(
    byte[] SamplingIndex, byte[] UserBankIndex, IReadOnlyList<SampleBankFile> NewFiles,
    int FirstMultisample, bool Stereo, string MultisampleName);

/// <summary>
/// Adds a sound to a user sample bank on disk — the folder of multisample (.KMP) and sample
/// (.KSF) files and the two index files (<c>Name.KSC</c>, <c>Name_UserBank.KSC</c>) that
/// sit beside it.
///
/// A new sound always lands at the end, as the next multisample number(s), and the bank's
/// ID is never changed: programs find a sample by "bank ID + multisample number", so
/// appending keeps every existing link.
///
/// The byte layout was checked against a bank the instrument wrote itself: given the same
/// WAV and name, <see cref="Add"/> reproduces the instrument's files exactly (see the
/// tests). Samples are 16-bit mono big-endian; a stereo sound is two multisamples, -L and -R.
/// </summary>
public static class SampleBank
{
    /// <summary>Longest multisample name: 24 characters mono, 22 stereo (2 are the -L/-R tag).</summary>
    public const int MaxNameLength = 24;
    public const int MaxStereoNameLength = 22;

    /// <summary>C2 — the key the instrument assigns a freshly loaded sample.</summary>
    public const int DefaultOriginalKey = 36;

    private static readonly Encoding Latin1 = Encoding.Latin1;

    private static readonly Regex UuidLine = new(@"^#uuid:([0-9a-fA-F-]{36})\s*$", RegexOptions.Compiled);
    private static readonly Regex KmpLine = new(@"^[^#].*\.KMP\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex UserKmpLine = new(@"^#>User\.\d+\.\d+\..*\.KMP\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex EntryLine = new(@"^#>>uuid:([0-9a-fA-F-]{36})\.(MS|DS)(\d+)\.\d+\.\d+\.(.*)$", RegexOptions.Compiled);
    private static readonly Regex CountLine = new(@"^#>uuid:([0-9a-fA-F-]{36})\.(\d+)\.(\d+)\.(.*)$", RegexOptions.Compiled);

    /// <summary>
    /// Reads what a bank holds from its two index files. Throws <see cref="InvalidDataException"/>
    /// with a plain-words reason when they aren't a matching pair.
    /// </summary>
    public static SampleBankIndex ReadIndex(string bankName, byte[] samplingIndex, byte[] userBankIndex)
    {
        ArgumentNullException.ThrowIfNull(samplingIndex);
        ArgumentNullException.ThrowIfNull(userBankIndex);
        var plain = Lines(samplingIndex);
        var user = Lines(userBankIndex);

        string? uuid = plain.Lines.Select(l => UuidLine.Match(l)).FirstOrDefault(m => m.Success)?.Groups[1].Value;
        if (uuid is null)
            throw new InvalidDataException($"{bankName}.KSC has no sample bank ID line — is it the bank's own .KSC?");

        var entries = user.Lines.Select(l => EntryLine.Match(l))
            .Where(m => m.Success && SameId(m.Groups[1].Value, uuid)).ToList();
        var counts = user.Lines.Select(l => CountLine.Match(l))
            .FirstOrDefault(m => m.Success && SameId(m.Groups[1].Value, uuid));
        if (counts is null)
            throw new InvalidDataException(
                $"{bankName}_UserBank.KSC doesn't describe the same sample bank as {bankName}.KSC (the bank IDs differ).");

        var multisamples = entries.Where(m => m.Groups[2].Value == "MS")
            .Select(m => new SampleBankMultisample(int.Parse(m.Groups[3].Value), m.Groups[4].Value))
            .OrderBy(m => m.Number).ToList();
        int samples = entries.Count(m => m.Groups[2].Value == "DS");

        if (int.Parse(counts.Groups[2].Value) != multisamples.Count
            || multisamples.Where((m, i) => m.Number != i).Any())
            throw new InvalidDataException(
                $"{bankName}_UserBank.KSC lists its multisamples inconsistently, so it isn't safe to add to.");
        if (plain.Lines.Count(l => KmpLine.IsMatch(l)) != multisamples.Count)
            throw new InvalidDataException(
                $"{bankName}.KSC and {bankName}_UserBank.KSC list a different number of multisamples — they aren't from the same save.");

        return new SampleBankIndex(bankName, uuid.ToLowerInvariant(), multisamples, samples);
    }

    /// <summary>
    /// Adds one sound at the end of the bank. <paramref name="multisampleName"/> is what the
    /// instrument shows when picking the multisample; <paramref name="sampleName"/> names the
    /// underlying sample (normally the source file's name).
    /// </summary>
    public static SampleBankAddition Add(string bankName, byte[] samplingIndex, byte[] userBankIndex,
        string multisampleName, string sampleName, SampleAudio audio,
        int originalKey = DefaultOriginalKey, bool constantPitch = true)
    {
        ArgumentNullException.ThrowIfNull(audio);
        var index = ReadIndex(bankName, samplingIndex, userBankIndex);
        if (audio.Frames == 0) throw new ArgumentException("The sound is empty.", nameof(audio));
        if (audio.Right is { } r && r.Length != audio.Left.Length)
            throw new ArgumentException("The two channels are different lengths.", nameof(audio));
        if (originalKey is < 0 or > 127) throw new ArgumentOutOfRangeException(nameof(originalKey));

        int nameRoom = audio.Stereo ? MaxStereoNameLength : MaxNameLength;
        multisampleName = Clean(multisampleName);
        sampleName = Clean(sampleName);
        if (multisampleName.Length == 0) throw new ArgumentException("Give the sound a name.", nameof(multisampleName));
        if (multisampleName.Length > nameRoom)
            throw new ArgumentException(
                $"The name can be at most {nameRoom} characters{(audio.Stereo ? " for a stereo sound" : "")}.",
                nameof(multisampleName));
        if (sampleName.Length == 0) sampleName = multisampleName;

        int firstMs = index.Multisamples.Count;
        int firstDs = index.SampleCount;
        var sides = audio.Stereo
            ? new[] { ("-L", audio.Left), ("-R", audio.Right!) }
            : new[] { ("", audio.Left) };

        var files = new List<SampleBankFile>();
        var kmpNames = new List<string>();
        var msLines = new List<string>();
        var dsLines = new List<string>();
        for (int i = 0; i < sides.Length; i++)
        {
            var (tag, pcm) = sides[i];
            int ms = firstMs + i, ds = firstDs + i;
            string stem = FileStem(multisampleName) + ms.ToString("000");
            string ksf = $"MS{ms:000}000.KSF";
            kmpNames.Add(stem + ".KMP");
            files.Add(new SampleBankFile($"{bankName}/{stem}.KMP",
                Multisample(multisampleName, tag, ms, originalKey, constantPitch, ksf)));
            files.Add(new SampleBankFile($"{bankName}/{stem}/{ksf}",
                Sample(sampleName, tag, ds, audio.SampleRate, pcm)));
            msLines.Add($"#>>uuid:{index.Uuid}.MS{ms}.1.0.{Name24(multisampleName, tag)}");
            dsLines.Add($"#>>uuid:{index.Uuid}.DS{ds}.1.0.{Name24(sampleName, tag)}");
        }

        var plain = Lines(samplingIndex);
        InsertAfterLast(plain.Lines, l => KmpLine.IsMatch(l), l => UuidLine.IsMatch(l), kmpNames);
        InsertAfterLast(plain.Lines, l => UserKmpLine.IsMatch(l), l => KmpLine.IsMatch(l),
            kmpNames.Select(k => "#>User.0.2." + k).ToList());

        var user = Lines(userBankIndex);
        bool Mine(string l, string kind) =>
            EntryLine.Match(l) is { Success: true } m && SameId(m.Groups[1].Value, index.Uuid) && m.Groups[2].Value == kind;
        bool Counts(string l) => CountLine.Match(l) is { Success: true } m && SameId(m.Groups[1].Value, index.Uuid);
        InsertAfterLast(user.Lines, l => Mine(l, "MS"), l => l.StartsWith("#v", StringComparison.Ordinal), msLines);
        InsertAfterLast(user.Lines, l => Mine(l, "DS"), l => Mine(l, "MS"), dsLines);
        int at = user.Lines.FindIndex(Counts);
        var c = CountLine.Match(user.Lines[at]);
        user.Lines[at] = $"#>uuid:{c.Groups[1].Value}.{firstMs + sides.Length}.{firstDs + sides.Length}.{c.Groups[4].Value}";

        return new SampleBankAddition(Join(plain), Join(user), files, firstMs, audio.Stereo, multisampleName);
    }

    /// <summary>
    /// A zip of the two index files plus the new files, laid out so that extracting it into
    /// the folder that holds the bank's index files updates the bank in place.
    /// </summary>
    public static byte[] ToZip(string bankName, byte[] samplingIndex, byte[] userBankIndex,
        IEnumerable<SampleBankFile> newFiles)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Put(string path, byte[] data)
            {
                // Samples are already-dense PCM; storing them keeps the download instant.
                var entry = zip.CreateEntry(path, CompressionLevel.NoCompression);
                using var s = entry.Open();
                s.Write(data);
            }
            Put($"{bankName}.KSC", samplingIndex);
            Put($"{bankName}_UserBank.KSC", userBankIndex);
            foreach (var f in newFiles) Put(f.Path, f.Data);
        }
        return buffer.ToArray();
    }

    // ----- file bodies -----

    private static byte[] Multisample(string name, string tag, int number, int originalKey,
        bool constantPitch, string sampleFile)
    {
        var region = new byte[18];
        region[0] = (byte)((constantPitch ? 0x80 : 0) | originalKey);
        region[1] = 127;    // top key: one zone across the whole keyboard
        region[4] = 0x40;   // pan: centre
        Latin1.GetBytes(sampleFile.PadRight(12)[..12]).CopyTo(region, 6);

        using var s = new MemoryStream();
        Chunk(s, "MSP1", Concat(Name16(name, tag), new byte[] { 1, 0 }));
        Chunk(s, "MNO1", BigEndian(number));
        Chunk(s, "NAME", Latin1.GetBytes(Name24(name, tag)));
        Chunk(s, "RLP1", region);
        Chunk(s, "RLP3", new byte[6]);
        Chunk(s, "RLP2", new byte[4]);
        return s.ToArray();
    }

    private static byte[] Sample(string name, string tag, int number, int sampleRate, short[] pcm)
    {
        var header = new byte[32];
        Name16(name, tag).CopyTo(header, 0);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(28), (uint)(pcm.Length - 1)); // loop end = last sample

        var data = new byte[12 + pcm.Length * 2];
        BinaryPrimitives.WriteUInt32BigEndian(data, (uint)sampleRate);
        data[4] = 0x81;     // attributes, as the instrument writes for a one-shot
        data[6] = 1;        // channels
        data[7] = 16;       // bits
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8), (uint)pcm.Length);
        for (int i = 0; i < pcm.Length; i++)
            BinaryPrimitives.WriteInt16BigEndian(data.AsSpan(12 + i * 2), pcm[i]);

        using var s = new MemoryStream(data.Length + 96);
        Chunk(s, "SMP1", header);
        Chunk(s, "SNO1", BigEndian(number));
        Chunk(s, "NAME", Latin1.GetBytes(Name24(name, tag)));
        Chunk(s, "SMD1", data);
        return s.ToArray();
    }

    private static void Chunk(Stream s, string id, byte[] body)
    {
        s.Write(Encoding.ASCII.GetBytes(id));
        s.Write(BigEndian(body.Length));
        s.Write(body);
    }

    private static byte[] BigEndian(int value)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(b, value);
        return b;
    }

    private static byte[] Concat(byte[] a, byte[] b)
    {
        var r = new byte[a.Length + b.Length];
        a.CopyTo(r, 0);
        b.CopyTo(r, a.Length);
        return r;
    }

    // ----- names -----

    /// <summary>The 24-character name: the text padded out, with the -L/-R tag in the last two places.</summary>
    internal static string Name24(string name, string tag) =>
        tag.Length == 0 ? name.PadRight(24)[..24] : name.PadRight(22)[..22] + tag;

    /// <summary>The 16-byte short name: as much of the text as fits, the stereo tag straight after it.</summary>
    private static byte[] Name16(string name, string tag)
    {
        string text = tag.Length == 0 ? name : name[..Math.Min(name.Length, 14)] + tag;
        var b = new byte[16];
        Latin1.GetBytes(text[..Math.Min(text.Length, 16)]).CopyTo(b, 0);
        return b;
    }

    /// <summary>First five characters, upper-cased, made safe for a file name.</summary>
    private static string FileStem(string name)
    {
        var sb = new StringBuilder(5);
        foreach (char ch in name.PadRight(5)[..5].ToUpperInvariant())
            sb.Append(ch is >= 'A' and <= 'Z' or >= '0' and <= '9' ? ch : '_');
        return sb.ToString();
    }

    /// <summary>Printable ASCII only, trimmed — what the instrument's name fields can show.</summary>
    public static string Clean(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var sb = new StringBuilder(name.Length);
        foreach (char ch in name) sb.Append(ch is >= ' ' and <= '~' ? ch : '_');
        return sb.ToString().Trim();
    }

    private static bool SameId(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // ----- index text, keeping the file's own line endings -----

    private sealed record IndexText(List<string> Lines, string NewLine, bool TrailingNewLine);

    private static IndexText Lines(byte[] file)
    {
        string text = Latin1.GetString(file);
        string newLine = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        bool trailing = text.EndsWith('\n');
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        if (trailing) lines.RemoveAt(lines.Count - 1);
        return new IndexText(lines, newLine, trailing);
    }

    private static byte[] Join(IndexText t) =>
        Latin1.GetBytes(string.Join(t.NewLine, t.Lines) + (t.TrailingNewLine ? t.NewLine : ""));

    /// <summary>Inserts after the last line of a kind; when the bank has none yet, after the last "anchor" line.</summary>
    private static void InsertAfterLast(List<string> lines, Predicate<string> kind, Predicate<string> anchor,
        IReadOnlyList<string> added)
    {
        int at = lines.FindLastIndex(kind);
        if (at < 0) at = lines.FindLastIndex(anchor);
        if (at < 0) throw new InvalidDataException("The index file isn't laid out the way a sample bank's is.");
        lines.InsertRange(at + 1, added);
    }
}

/// <summary>
/// Reads a .WAV file into 16-bit samples: PCM at 8, 16, 24 or 32 bits and 32-bit float, mono
/// or stereo (extra channels are ignored). 16-bit audio passes through untouched; other
/// depths are converted, never resampled — the instrument plays any rate.
/// </summary>
public static class WavReader
{
    public static bool LooksLikeWav(ReadOnlySpan<byte> data) =>
        data.Length >= 12 && data[..4].SequenceEqual("RIFF"u8) && data.Slice(8, 4).SequenceEqual("WAVE"u8);

    public static SampleAudio Read(byte[] wav)
    {
        ArgumentNullException.ThrowIfNull(wav);
        if (!LooksLikeWav(wav)) throw new InvalidDataException("That isn't a WAV file.");

        int format = 0, channels = 0, rate = 0, bits = 0, blockAlign = 0;
        int dataAt = -1, dataLength = 0;
        for (int o = 12; o + 8 <= wav.Length;)
        {
            string id = Encoding.ASCII.GetString(wav, o, 4);
            long size = BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(o + 4));
            int body = o + 8;
            if (id == "fmt " && size >= 16 && body + 16 <= wav.Length)
            {
                format = BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(body));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(body + 2));
                rate = BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(body + 4));
                blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(body + 12));
                bits = BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(body + 14));
                // WAVE_FORMAT_EXTENSIBLE keeps the real format in the first two bytes of its GUID.
                if (format == 0xFFFE && size >= 26 && body + 26 <= wav.Length)
                    format = BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(body + 24));
            }
            else if (id == "data")
            {
                dataAt = body;
                dataLength = (int)Math.Min(size, wav.Length - body); // tolerate a wrong/streamed length
                break;
            }
            o = (int)Math.Min(int.MaxValue, body + size + (size & 1));
        }

        if (dataAt < 0 || channels < 1 || rate <= 0)
            throw new InvalidDataException("That WAV file has no audio in it.");
        bool pcm = format == 1 && bits is 8 or 16 or 24 or 32;
        bool flt = format == 3 && bits == 32;
        if (!pcm && !flt)
            throw new InvalidDataException("That WAV file uses a compressed format.");
        int bytesPer = bits / 8;
        if (blockAlign < channels * bytesPer) blockAlign = channels * bytesPer;

        int frames = dataLength / blockAlign;
        var left = new short[frames];
        var right = channels >= 2 ? new short[frames] : null;
        for (int f = 0; f < frames; f++)
        {
            int at = dataAt + f * blockAlign;
            left[f] = One(wav.AsSpan(at, bytesPer), bits, flt);
            if (right is not null) right[f] = One(wav.AsSpan(at + bytesPer, bytesPer), bits, flt);
        }
        return new SampleAudio(rate, left, right);
    }

    private static short One(ReadOnlySpan<byte> s, int bits, bool isFloat)
    {
        if (isFloat)
            return (short)Math.Clamp(Math.Round(BinaryPrimitives.ReadSingleLittleEndian(s) * 32767.0), -32768, 32767);
        return bits switch
        {
            8 => (short)((s[0] - 128) << 8),
            16 => BinaryPrimitives.ReadInt16LittleEndian(s),
            24 => (short)((s[1] | (sbyte)s[2] << 8)),
            _ => (short)(BinaryPrimitives.ReadInt32LittleEndian(s) >> 16),
        };
    }
}
