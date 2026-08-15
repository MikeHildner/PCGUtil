using PcgUtil.Core;
using Xunit;
using Xunit.Abstractions;

namespace PcgUtil.Core.Tests;

/// <summary>
/// The transform everything else stands on, pinned against signals whose answers are known
/// exactly. If these drift, every tempo, key and chord above them drifts too — and silently,
/// because a wrong spectrum still looks like a spectrum.
/// </summary>
public class FftTests
{
    private readonly ITestOutputHelper _output;
    public FftTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void A_pure_tone_lands_in_one_bin()
    {
        const int size = 1024, rate = 22050, bin = 64;
        double frequency = Fft.BinFrequency(bin, size, rate);   // exactly on a bin centre
        var samples = new double[size];
        for (int i = 0; i < size; i++) samples[i] = Math.Sin(2 * Math.PI * frequency * i / rate);

        var magnitudes = Fft.Magnitudes(samples, size);
        int peak = Array.IndexOf(magnitudes, magnitudes.Max());
        _output.WriteLine($"{frequency:0.0} Hz peaked at bin {peak}, expected {bin}");

        Assert.Equal(bin, peak);
        // A Hann window spreads a tone over its immediate neighbours and nothing further.
        for (int i = 0; i < magnitudes.Length; i++)
            if (Math.Abs(i - bin) > 2)
                Assert.True(magnitudes[i] < magnitudes[bin] * 0.01,
                    $"bin {i} held {magnitudes[i]:0.000} against the peak's {magnitudes[bin]:0.000}");
    }

    [Fact]
    public void Parsevals_theorem_holds()
    {
        // Energy in the time domain equals energy in the frequency domain. Any error in the
        // butterflies or the bit-reversal breaks this, whatever the spectrum looks like.
        const int size = 512;
        var real = new double[size];
        var imag = new double[size];
        var rng = new Random(1234);
        for (int i = 0; i < size; i++) real[i] = rng.NextDouble() * 2 - 1;

        double before = real.Sum(v => v * v);
        Fft.Forward(real, imag);
        double after = 0;
        for (int i = 0; i < size; i++) after += real[i] * real[i] + imag[i] * imag[i];

        _output.WriteLine($"time {before:0.000000}, frequency {after / size:0.000000}");
        Assert.Equal(before, after / size, 9);
    }

    [Fact]
    public void A_constant_signal_is_all_dc()
    {
        const int size = 256;
        var real = new double[size];
        var imag = new double[size];
        Array.Fill(real, 1.0);
        Fft.Forward(real, imag);

        Assert.Equal(size, real[0], 9);
        for (int i = 1; i < size; i++)
            Assert.True(Math.Abs(real[i]) < 1e-9 && Math.Abs(imag[i]) < 1e-9,
                $"bin {i} should be empty, held {real[i]:0.000000}+{imag[i]:0.000000}i");
    }

    [Fact]
    public void An_off_centre_tone_is_recovered_to_within_a_cent()
    {
        // The reason RefinePeak exists: tuning is measured in cents, and a bin is worth far
        // more than that. A tone deliberately placed between two bins must still be read back
        // accurately enough to tell A440 from A441.
        const int size = 16384, rate = 22050;
        foreach (double frequency in new[] { 440.0, 441.5, 329.63, 880.7 })
        {
            var samples = new double[size];
            for (int i = 0; i < size; i++) samples[i] = Math.Sin(2 * Math.PI * frequency * i / rate);
            var magnitudes = Fft.Magnitudes(samples, size);
            int peak = Array.IndexOf(magnitudes, magnitudes.Max());
            double refined = Fft.RefinePeak(magnitudes, peak, size, rate);

            double centsOff = 1200 * Math.Log2(refined / frequency);
            double rawCentsOff = 1200 * Math.Log2(Fft.BinFrequency(peak, size, rate) / frequency);
            _output.WriteLine($"{frequency} Hz -> raw {rawCentsOff:+0.00;-0.00} cents, "
                            + $"refined {centsOff:+0.00;-0.00} cents");
            Assert.True(Math.Abs(centsOff) < 1.0, $"{frequency} Hz came back {centsOff:0.00} cents out");
        }
    }

    [Fact]
    public void The_window_is_a_proper_hann()
    {
        const int size = 64;
        Assert.Equal(0, Fft.HannAt(0, size), 12);
        Assert.Equal(0, Fft.HannAt(size - 1, size), 12);
        Assert.Equal(1, Fft.HannAt((size - 1) / 2, size), 2);
        // Symmetric about the centre.
        for (int i = 0; i < size; i++)
            Assert.Equal(Fft.HannAt(i, size), Fft.HannAt(size - 1 - i, size), 12);
    }

    [Fact]
    public void Sizes_that_are_not_powers_of_two_are_refused()
    {
        Assert.Throws<ArgumentException>(() => Fft.Forward(new double[100], new double[100]));
        Assert.Throws<ArgumentException>(() => Fft.Forward(new double[64], new double[32]));
        Assert.Throws<ArgumentException>(() => Fft.Forward(new double[1], new double[1]));
    }

    [Fact]
    public void Two_tones_are_both_found()
    {
        const int size = 4096, rate = 22050;
        double lower = Fft.BinFrequency(100, size, rate), upper = Fft.BinFrequency(400, size, rate);
        var samples = new double[size];
        for (int i = 0; i < size; i++)
            samples[i] = Math.Sin(2 * Math.PI * lower * i / rate)
                       + 0.5 * Math.Sin(2 * Math.PI * upper * i / rate);

        var magnitudes = Fft.Magnitudes(samples, size);
        Assert.Equal(100, Array.IndexOf(magnitudes, magnitudes.Max()));
        // The quieter tone sits at half the amplitude, and the transform is linear.
        Assert.Equal(0.5, magnitudes[400] / magnitudes[100], 2);
    }
}
