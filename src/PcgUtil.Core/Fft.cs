namespace PcgUtil.Core;

/// <summary>
/// A radix-2 Cooley-Tukey FFT, and the window that goes with it.
///
/// Small enough to own, and owning it is the point: this project takes no NuGet
/// dependencies, partly by taste and partly because the host's content scanner has rejected
/// unfamiliar assemblies outright. A hundred lines of butterflies also means the transform
/// is exactly testable — a pure tone must land in exactly one bin, and Parseval's theorem
/// must hold to the last decimal.
/// </summary>
public static class Fft
{
    /// <summary>
    /// Transforms <paramref name="real"/> and <paramref name="imag"/> in place. Both must be
    /// the same power-of-two length.
    /// </summary>
    public static void Forward(double[] real, double[] imag)
    {
        ArgumentNullException.ThrowIfNull(real);
        ArgumentNullException.ThrowIfNull(imag);
        int n = real.Length;
        if (imag.Length != n)
            throw new ArgumentException("Real and imaginary parts must be the same length.", nameof(imag));
        if (n < 2 || (n & (n - 1)) != 0)
            throw new ArgumentException($"Length must be a power of two, got {n}.", nameof(real));

        // Bit-reversal permutation.
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (real[i], real[j]) = (real[j], real[i]);
                (imag[i], imag[j]) = (imag[j], imag[i]);
            }
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            double angle = -2 * Math.PI / len;
            double wRealStep = Math.Cos(angle), wImagStep = Math.Sin(angle);
            for (int i = 0; i < n; i += len)
            {
                double wReal = 1, wImag = 0;
                for (int k = 0; k < len / 2; k++)
                {
                    int a = i + k, b = i + k + len / 2;
                    double tReal = real[b] * wReal - imag[b] * wImag;
                    double tImag = real[b] * wImag + imag[b] * wReal;
                    real[b] = real[a] - tReal;
                    imag[b] = imag[a] - tImag;
                    real[a] += tReal;
                    imag[a] += tImag;
                    double next = wReal * wRealStep - wImag * wImagStep;
                    wImag = wReal * wImagStep + wImag * wRealStep;
                    wReal = next;
                }
            }
        }
    }

    /// <summary>
    /// Magnitude spectrum of a real signal: windows <paramref name="samples"/> into a buffer
    /// of <paramref name="size"/>, transforms, and returns the first <c>size/2 + 1</c> bins.
    /// Shorter input is zero-padded; longer input is truncated.
    /// </summary>
    public static double[] Magnitudes(ReadOnlySpan<double> samples, int size)
    {
        var real = new double[size];
        var imag = new double[size];
        int take = Math.Min(samples.Length, size);
        for (int i = 0; i < take; i++) real[i] = samples[i] * HannAt(i, size);
        Forward(real, imag);

        var mag = new double[size / 2 + 1];
        for (int i = 0; i < mag.Length; i++)
            mag[i] = Math.Sqrt(real[i] * real[i] + imag[i] * imag[i]);
        return mag;
    }

    /// <summary>One Hann window coefficient — computed rather than tabled, because the
    /// window sizes here vary and the cosine is not the expensive part.</summary>
    public static double HannAt(int i, int size) =>
        0.5 * (1 - Math.Cos(2 * Math.PI * i / (size - 1)));

    /// <summary>The centre frequency of magnitude bin <paramref name="bin"/>.</summary>
    public static double BinFrequency(int bin, int size, int sampleRate) =>
        (double)bin * sampleRate / size;

    /// <summary>
    /// A peak's true frequency, refined by fitting a parabola through the bin and its
    /// neighbours. Without this, tuning measurement is quantized to the bin spacing and a
    /// track's pitch offset can't be resolved to the few cents that matter.
    /// </summary>
    public static double RefinePeak(double[] magnitudes, int bin, int size, int sampleRate)
    {
        ArgumentNullException.ThrowIfNull(magnitudes);
        if (bin <= 0 || bin >= magnitudes.Length - 1) return BinFrequency(bin, size, sampleRate);
        double a = magnitudes[bin - 1], b = magnitudes[bin], c = magnitudes[bin + 1];
        double denom = a - 2 * b + c;
        double shift = Math.Abs(denom) < 1e-15 ? 0 : 0.5 * (a - c) / denom;
        return BinFrequency(bin, size, sampleRate) + shift * sampleRate / size;
    }
}
