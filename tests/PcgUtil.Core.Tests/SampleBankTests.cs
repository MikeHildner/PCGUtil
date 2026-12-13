using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace PcgUtil.Core.Tests;

public class SampleBankTests
{
    private const string Id = "a7742178-d7f4-4b73-8d06-0b013c317b38";

    // A bank holding one mono-as-stereo sound, laid out the way the instrument saves it.
    private static readonly string Sampling = string.Join("\r\n",
        "#Script Version 1.0", "#v2", $"#uuid:{Id}",
        "CAMER000.KMP", "CAMER001.KMP",
        "#>User.0.2.CAMER000.KMP", "#>User.0.2.CAMER001.KMP", "");

    private static readonly string UserBank = string.Join("\r\n",
        "#Script Version 1.0", "#v2",
        $"#>>uuid:{Id}.MS0.1.0.CameraShutter         -L",
        $"#>>uuid:{Id}.MS1.1.0.CameraShutter         -R",
        $"#>>uuid:{Id}.DS0.1.0.cameraappCapture1       ",
        $"#>uuid:{Id}.2.1.Bank", "");

    private static byte[] B(string s) => Encoding.Latin1.GetBytes(s);
    private static string S(byte[] b) => Encoding.Latin1.GetString(b);

    private static string FilesDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "files"))) dir = dir.Parent;
        return Path.Combine(dir!.FullName, "files");
    }

    private static byte[] Wav(int rate, int channels, int bits, int format, params double[] frames)
    {
        int bytesPer = bits / 8, count = frames.Length / channels;
        var w = new byte[44 + frames.Length * bytesPer];
        "RIFF"u8.CopyTo(w); "WAVE"u8.CopyTo(w.AsSpan(8)); "fmt "u8.CopyTo(w.AsSpan(12)); "data"u8.CopyTo(w.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(w.AsSpan(4), w.Length - 8);
        BinaryPrimitives.WriteInt32LittleEndian(w.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(w.AsSpan(20), (short)format);
        BinaryPrimitives.WriteInt16LittleEndian(w.AsSpan(22), (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(w.AsSpan(24), rate);
        BinaryPrimitives.WriteInt32LittleEndian(w.AsSpan(28), rate * channels * bytesPer);
        BinaryPrimitives.WriteInt16LittleEndian(w.AsSpan(32), (short)(channels * bytesPer));
        BinaryPrimitives.WriteInt16LittleEndian(w.AsSpan(34), (short)bits);
        BinaryPrimitives.WriteInt32LittleEndian(w.AsSpan(40), count * channels * bytesPer);
        for (int i = 0; i < frames.Length; i++)
        {
            var at = w.AsSpan(44 + i * bytesPer);
            if (format == 3) BinaryPrimitives.WriteSingleLittleEndian(at, (float)frames[i]);
            else if (bits == 8) at[0] = (byte)(frames[i] + 128);
            else if (bits == 16) BinaryPrimitives.WriteInt16LittleEndian(at, (short)frames[i]);
            else if (bits == 24) { int v = (int)frames[i]; at[0] = (byte)v; at[1] = (byte)(v >> 8); at[2] = (byte)(v >> 16); }
            else BinaryPrimitives.WriteInt32LittleEndian(at, (int)frames[i]);
        }
        return w;
    }

    /// <summary>
    /// The proof the writer is right: start from the bank as it was before the instrument
    /// added a stereo sound, add the same WAV under the same name, and every file — both
    /// index files, both multisamples, both samples — must equal what the instrument wrote.
    /// </summary>
    [Fact]
    public void Adding_the_same_wav_reproduces_the_files_the_instrument_wrote()
    {
        string root = Path.Combine(FilesDir(), "K3-FatsSamples01-20261212");
        string wavPath = Path.Combine(root, "ThisIsHowWeDoItIntroSample.wav");
        if (!File.Exists(wavPath)) return;

        byte[] samplingAfter = File.ReadAllBytes(Path.Combine(root, "FatsSamples01.KSC"));
        byte[] userAfter = File.ReadAllBytes(Path.Combine(root, "FatsSamples01_UserBank.KSC"));
        // The earlier state: the same files without the lines the new sound added.
        static byte[] Without(byte[] file, Func<string, bool> drop) =>
            B(string.Join("\r\n", S(file).Split("\r\n").Where(l => !drop(l))));
        byte[] samplingBefore = Without(samplingAfter, l => l.Contains("THISI", StringComparison.Ordinal));
        byte[] userBefore = B(S(Without(userAfter, l => l.Contains("THISISHOW", StringComparison.Ordinal)
                                                     || l.Contains("ThisIsHow", StringComparison.Ordinal)))
            .Replace(".4.3.FatsSamples01", ".2.1.FatsSamples01"));
        Assert.Equal(2, SampleBank.ReadIndex("FatsSamples01", samplingBefore, userBefore).Multisamples.Count);

        var audio = WavReader.Read(File.ReadAllBytes(wavPath));
        var added = SampleBank.Add("FatsSamples01", samplingBefore, userBefore,
            "THISISHOWWEDOITSPOKEN", "ThisIsHowWeDoItIntroSample"[..22], audio);

        Assert.Equal(samplingAfter, added.SamplingIndex);
        Assert.Equal(userAfter, added.UserBankIndex);
        Assert.Equal(2, added.FirstMultisample);
        Assert.Equal(4, added.NewFiles.Count);
        foreach (var f in added.NewFiles)
        {
            string onDisk = Path.Combine(root, f.Path.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(onDisk), f.Path);
            Assert.True(File.ReadAllBytes(onDisk).AsSpan().SequenceEqual(f.Data), f.Path);
        }
    }

    [Fact]
    public void A_stereo_sound_becomes_two_multisamples_at_the_end_and_keeps_the_bank_id()
    {
        var audio = new SampleAudio(48000, new short[] { 1, -2, 3 }, new short[] { 4, 5, -6 });
        var added = SampleBank.Add("Bank", B(Sampling), B(UserBank), "Hey Now", "hey now take 3", audio);

        var after = SampleBank.ReadIndex("Bank", added.SamplingIndex, added.UserBankIndex);
        Assert.Equal(Id, after.Uuid);
        Assert.Equal(new[] { 0, 1, 2, 3 }, after.Multisamples.Select(m => m.Number));
        Assert.Equal("Hey Now               -L", after.Multisamples[2].Name);
        Assert.Equal("Hey Now               -R", after.Multisamples[3].Name);
        Assert.Equal(3, after.SampleCount);
        Assert.EndsWith($"#>uuid:{Id}.4.3.Bank\r\n", S(added.UserBankIndex));
        Assert.Contains("CAMER001.KMP\r\nHEY_N002.KMP\r\nHEY_N003.KMP\r\n#>User.0.2.CAMER000.KMP", S(added.SamplingIndex));
        Assert.EndsWith("#>User.0.2.HEY_N002.KMP\r\n#>User.0.2.HEY_N003.KMP\r\n", S(added.SamplingIndex));

        Assert.Equal(new[] { "Bank/HEY_N002.KMP", "Bank/HEY_N002/MS002000.KSF", "Bank/HEY_N003.KMP", "Bank/HEY_N003/MS003000.KSF" },
            added.NewFiles.Select(f => f.Path));
        // The right channel's audio, big-endian, after the 12-byte data header.
        var ksf = added.NewFiles[3].Data;
        Assert.Equal(new byte[] { 0, 4, 0, 5, 0xFF, 0xFA }, ksf[^6..]);
        Assert.Equal(48000u, BinaryPrimitives.ReadUInt32BigEndian(ksf.AsSpan(ksf.Length - 6 - 12)));
        // One zone over the whole keyboard, original key C2, constant pitch.
        var kmp = added.NewFiles[0].Data;
        int rlp = kmp.AsSpan().IndexOf("RLP1"u8) + 8;
        Assert.Equal(new byte[] { 0x80 | 36, 127 }, kmp[rlp..(rlp + 2)]);
    }

    [Fact]
    public void A_mono_sound_becomes_one_multisample_and_a_second_add_follows_it()
    {
        var first = SampleBank.Add("Bank", B(Sampling), B(UserBank), "Clap", "clap", new SampleAudio(44100, new short[] { 7, 8 }, null));
        Assert.False(first.Stereo);
        Assert.Equal(new[] { "Bank/CLAP_002.KMP", "Bank/CLAP_002/MS002000.KSF" }, first.NewFiles.Select(f => f.Path));
        Assert.Contains($"#>>uuid:{Id}.MS2.1.0.Clap                    \r\n", S(first.UserBankIndex));

        var second = SampleBank.Add("Bank", first.SamplingIndex, first.UserBankIndex, "Snap", "snap", new SampleAudio(44100, new short[] { 9 }, null));
        Assert.Equal(3, second.FirstMultisample);
        Assert.EndsWith($"#>uuid:{Id}.4.3.Bank\r\n", S(second.UserBankIndex));
    }

    [Fact]
    public void Bad_input_is_refused_in_plain_words()
    {
        var audio = new SampleAudio(44100, new short[] { 1 }, new short[] { 1 });
        Assert.Throws<ArgumentException>(() => SampleBank.Add("Bank", B(Sampling), B(UserBank), "", "x", audio));
        Assert.Throws<ArgumentException>(() => SampleBank.Add("Bank", B(Sampling), B(UserBank), new string('A', 23), "x", audio));
        Assert.Throws<ArgumentException>(() => SampleBank.Add("Bank", B(Sampling), B(UserBank), "Ok", "x", new SampleAudio(44100, Array.Empty<short>(), null)));
        // Index files from two different banks.
        var other = UserBank.Replace(Id, "11111111-2222-3333-4444-555555555555");
        Assert.Throws<InvalidDataException>(() => SampleBank.ReadIndex("Bank", B(Sampling), B(other)));
        Assert.Throws<InvalidDataException>(() => SampleBank.ReadIndex("Bank", B("not a bank"), B(UserBank)));
    }

    [Fact]
    public void The_zip_holds_the_index_files_and_only_the_new_files()
    {
        var added = SampleBank.Add("Bank", B(Sampling), B(UserBank), "Clap", "clap", new SampleAudio(44100, new short[] { 7, 8 }, null));
        var zip = SampleBank.ToZip("Bank", added.SamplingIndex, added.UserBankIndex, added.NewFiles);
        using var archive = new ZipArchive(new MemoryStream(zip));
        Assert.Equal(new[] { "Bank.KSC", "Bank_UserBank.KSC", "Bank/CLAP_002.KMP", "Bank/CLAP_002/MS002000.KSF" },
            archive.Entries.Select(e => e.FullName));
    }

    [Theory]
    [InlineData(16, 1, new double[] { 100, -200 }, new short[] { 100, -200 })]
    [InlineData(8, 1, new double[] { 127, -128 }, new short[] { 32512, -32768 })]
    [InlineData(24, 1, new double[] { 0x123456, -256 }, new short[] { 0x1234, -1 })]
    [InlineData(32, 1, new double[] { 0x12345678, -65536 }, new short[] { 0x1234, -1 })]
    [InlineData(32, 3, new double[] { 0.5, -1.0 }, new short[] { 16384, -32767 })]
    public void Wav_files_of_each_depth_read_as_16_bit(int bits, int format, double[] source, short[] expected)
    {
        var audio = WavReader.Read(Wav(22050, 1, bits, format, source));
        Assert.Equal(22050, audio.SampleRate);
        Assert.False(audio.Stereo);
        Assert.Equal(expected, audio.Left);
    }

    [Fact]
    public void A_stereo_wav_splits_into_left_and_right_and_junk_is_refused()
    {
        var audio = WavReader.Read(Wav(44100, 2, 16, 1, 1, 2, 3, 4));
        Assert.Equal(new short[] { 1, 3 }, audio.Left);
        Assert.Equal(new short[] { 2, 4 }, audio.Right);
        Assert.Throws<InvalidDataException>(() => WavReader.Read(new byte[64]));
        Assert.Throws<InvalidDataException>(() => WavReader.Read(Wav(44100, 1, 16, 2, 1, 2))); // ADPCM
    }
}
