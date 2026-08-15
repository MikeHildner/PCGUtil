namespace PcgUtil.Core;

/// <summary>
/// Measures a track: tempo, tuning, sections, the key each section sits in, the chord loop
/// each one repeats, and what the bands of the mix are doing. Everything a combi design
/// needs, and nothing it doesn't.
///
/// Three lessons from doing this by hand first are baked in here, because each one was the
/// difference between a useful answer and a worthless one:
///
/// <list type="number">
/// <item><b>Sections keep their own keys.</b> A single key for a whole song averages away
/// modulations; on the track this was built against, the global answer was wrong for
/// two-thirds of it.</item>
/// <item><b>Chords are folded across each section's repeats</b> before matching. Matching bar
/// by bar produced 97 chord changes in 119 bars — noise. A loop that really repeats averages
/// toward its true harmony while the noise cancels.</item>
/// <item><b>Bar phase is searched, not assumed.</b> Windows that straddle downbeats smear two
/// chords together; the offset that maximises template fit is the one that lines up.</item>
/// </list>
///
/// Memory discipline: nothing here holds a spectrogram. Spectral flux needs only the
/// previous frame, chroma accumulates per bar, band energies accumulate per block — the app
/// runs 32-bit and a full spectrogram of a long track would not fit the budget.
/// </summary>
public static class SongAnalysis
{
    private static readonly string[] NoteNames =
        { "C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B" };

    // Krumhansl-Schmuckler key profiles: how much each scale degree is used, on average, in
    // real music. Correlating a section's pitch histogram against all 24 rotations names it.
    private static readonly double[] MajorProfile =
        { 6.35, 2.23, 3.48, 2.33, 4.38, 4.09, 2.52, 5.19, 2.39, 3.66, 2.29, 2.88 };
    private static readonly double[] MinorProfile =
        { 6.33, 2.68, 3.52, 5.38, 2.60, 3.53, 2.54, 4.75, 3.98, 2.69, 3.34, 3.17 };

    private const double ChromaLowHz = 55, ChromaHighHz = 1760;
    private const int ChromaFftSize = 16384;   // 1.3 Hz at 22 kHz — resolves a semitone at A1
    private const int WindowsPerBar = 4;       // enough to cover a bar; see AverageSpectrum
    private const double LabelFloor = 0.60;    // below this a bar gets no chord name at all

    /// <summary>
    /// Analyses decoded audio. <paramref name="left"/> and <paramref name="right"/> are
    /// 16-bit samples at <paramref name="sampleRate"/>; pass the same array twice for mono.
    /// <paramref name="progress"/> reports 0..1 so a caller can keep a UI alive.
    /// </summary>
    public static SongProfile Analyse(short[] left, short[] right, int sampleRate,
                                      Action<double>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        int n = Math.Min(left.Length, right.Length);
        if (n < sampleRate * 5)
            return Empty(n / (double)sampleRate, "Too short to analyse — needs at least five seconds.");

        var mid = new double[n];
        for (int i = 0; i < n; i++) mid[i] = (left[i] + right[i]) / 65536.0;
        double duration = n / (double)sampleRate;
        progress?.Invoke(0.05);

        var (bpm, bpmConfidence) = DetectTempo(mid, sampleRate);
        progress?.Invoke(0.25);

        double tuning = DetectTuning(mid, sampleRate);
        double referenceHz = 440.0 * Math.Pow(2, tuning / 1200);
        progress?.Invoke(0.35);

        string? warning = bpmConfidence < 0.15
            ? "No convincing pulse — tempo, bars and chords are guesses on this track."
            : null;
        if (bpm <= 0) bpm = 120;
        double barSeconds = 60.0 / bpm * 4;

        double phase = FindBarPhase(mid, sampleRate, barSeconds, referenceHz);
        progress?.Invoke(0.45);

        // One chroma vector and one energy reading per bar — the two series everything below
        // is derived from. Both come out of a single averaged spectrum per bar.
        int barSamples = (int)(barSeconds * sampleRate);
        var barChroma = new List<double[]>();
        var barEnergy = new List<double>();
        for (long start = (long)(phase * sampleRate); start + barSamples <= n; start += barSamples)
        {
            var spectrum = AverageSpectrum(mid, start, barSamples, WindowsPerBar);
            barChroma.Add(ChromaOf(spectrum, sampleRate, referenceHz));
            barEnergy.Add(Rms(mid.AsSpan((int)start, barSamples)));
        }
        progress?.Invoke(0.75);

        var sections = Sectionise(barChroma, barEnergy, phase, barSeconds);
        progress?.Invoke(0.9);

        var (layers, lowCorrelation, width, hasHook) =
            Bands(left, right, mid, sampleRate, barSamples, barEnergy);
        progress?.Invoke(1.0);

        return new SongProfile(Math.Round(bpm, 1), Math.Round(bpmConfidence, 3),
            Math.Round(phase, 3), Math.Round(tuning), Math.Round(duration, 1),
            sections, layers, Math.Round(lowCorrelation, 3), Math.Round(width, 1),
            hasHook, warning);
    }

    private static SongProfile Empty(double duration, string warning) =>
        new(0, 0, 0, 0, Math.Round(duration, 1), Array.Empty<SongSection>(),
            Array.Empty<SongLayerEvidence>(), 0, 0, false, warning);

    // ----- tempo -------------------------------------------------------------------------

    private const int FluxFftSize = 1024, FluxHop = 256;
    private const double SlowestBpm = 70, FastestBpm = 190;

    /// <summary>
    /// Spectral flux — how much the spectrum brightens frame to frame — autocorrelated
    /// against every plausible beat period. Percussive attacks dominate the flux, so its
    /// period is the beat.
    ///
    /// Three details earn their keep. The search steps in <i>lag</i>, not in BPM: at these
    /// tempos a dozen BPM values round to the same frame lag, and stepping in BPM reports
    /// whichever of them happened to be scanned first — a systematic undershoot. The winning
    /// lag is then refined against its neighbours, because one frame of lag is worth about
    /// 4 BPM up here. And a mild preference for tempos near 120 breaks the ties an even click
    /// track creates, where every multiple of the click period correlates equally well.
    /// </summary>
    private static (double Bpm, double Confidence) DetectTempo(double[] mid, int sampleRate)
    {
        var (flux, depth) = OnsetEnvelope(mid, sampleRate);
        if (flux.Length < 200) return (0, 0);

        double hopSeconds = (double)FluxHop / sampleRate;
        int shortestLag = Math.Max(2, (int)Math.Floor(60 / FastestBpm / hopSeconds));
        int longestLag = Math.Min(flux.Length / 2, (int)Math.Ceiling(60 / SlowestBpm / hopSeconds));
        if (longestLag <= shortestLag + 1) return (0, 0);

        var score = new double[longestLag + 2];
        int bestLag = shortestLag; double bestWeighted = double.NegativeInfinity;
        for (int lag = shortestLag; lag <= longestLag; lag++)
        {
            score[lag] = Correlation(flux.AsSpan(0, flux.Length - lag), flux.AsSpan(lag));
            // Log-normal prior around a comfortable 120 — the standard preferred-tempo
            // assumption, and the only thing that can separate a beat from its own triplet.
            double octaves = Math.Log2(60 / (lag * hopSeconds) / 120);
            double weighted = score[lag] * Math.Exp(-0.5 * Math.Pow(octaves / 0.8, 2));
            if (weighted > bestWeighted) { bestWeighted = weighted; bestLag = lag; }
        }

        double refined = bestLag;
        if (bestLag > shortestLag && bestLag < longestLag)
        {
            double a = score[bestLag - 1], b = score[bestLag], c = score[bestLag + 1];
            double denom = a - 2 * b + c;
            if (Math.Abs(denom) > 1e-15)
                refined += Math.Clamp(0.5 * (a - c) / denom, -0.5, 0.5);
        }

        return (60 / (refined * hopSeconds),
                Math.Max(0, score[bestLag]) * Math.Clamp((depth - QuietFlux) / FluxRange, 0, 1));
    }

    /// <summary>
    /// Rising spectral energy, frame by frame, with its slow swell removed — and alongside
    /// it the <i>depth</i> of that flux: how much of the spectrum actually changes each
    /// frame, as a fraction of how much spectrum there is.
    ///
    /// Depth is what stops a drone claiming a tempo. A steady tone's magnitudes ripple
    /// gently as its phase drifts against the analysis window, and that ripple is perfectly
    /// periodic, so it autocorrelates beautifully at lags with no musical meaning. The
    /// ripple is tiny in absolute terms; correlation is scale-free and cannot see that, but
    /// depth can. Notes starting and stopping move a large share of the spectrum; an
    /// artifact of the window moves almost none.
    /// </summary>
    private static (double[] Flux, double Depth) OnsetEnvelope(double[] mid, int sampleRate)
    {
        int frames = (mid.Length - FluxFftSize) / FluxHop;
        if (frames < 2) return (Array.Empty<double>(), 0);

        var flux = new double[frames];
        double rise = 0, present = 0;
        double[]? previous = null;
        for (int f = 0; f < frames; f++)
        {
            var mag = Fft.Magnitudes(mid.AsSpan(f * FluxHop, FluxFftSize), FluxFftSize);
            if (previous is not null)
            {
                double sum = 0;
                for (int i = 0; i < mag.Length; i++)
                {
                    double d = mag[i] - previous[i];
                    if (d > 0) sum += d;
                    present += mag[i];
                }
                flux[f] = sum;
                rise += sum;
            }
            previous = mag;
        }
        double depth = present > 0 ? rise / present : 0;
        Detrend(flux, 51);
        return (flux, depth);
    }

    // Measured on synthesized signals: a steady tone's window ripple moves 0.01% of its
    // spectrum per frame and one with vibrato 0.1%, against 4% for a swelling pad, 10% for a
    // click track and 23% for white noise. The floor sits an order of magnitude above
    // anything stationary and well below anything that moves, so this only ever vetoes a
    // drone — telling a beat from an aperiodic mess is the correlation's job, not this one's.
    private const double QuietFlux = 0.01, FluxRange = 0.04;

    /// <summary>Subtracts a running median, leaving only the peaks that rise above their own
    /// neighbourhood.</summary>
    private static void Detrend(double[] values, int window)
    {
        var original = (double[])values.Clone();
        var buffer = new double[window];
        int half = window / 2;
        for (int i = 0; i < values.Length; i++)
        {
            int lo = Math.Max(0, i - half), hi = Math.Min(values.Length - 1, i + half);
            int count = hi - lo + 1;
            Array.Copy(original, lo, buffer, 0, count);
            Array.Sort(buffer, 0, count);
            values[i] = Math.Max(0, original[i] - buffer[count / 2]);
        }
    }

    // ----- tuning ------------------------------------------------------------------------

    /// <summary>
    /// How far the track sits from A440, in cents. Strong spectral peaks are refined to
    /// sub-bin precision and their distance from the nearest equal-tempered pitch is
    /// averaged circularly — a record cut a quarter-tone sharp would otherwise scramble every
    /// chroma measurement downstream.
    /// </summary>
    private static double DetectTuning(double[] mid, int sampleRate)
    {
        const int size = 32768;
        if (mid.Length < size * 2) return 0;
        double sumSin = 0, sumCos = 0;
        for (long start = 0; start + size < mid.Length; start += size * 2)
        {
            var mag = Fft.Magnitudes(mid.AsSpan((int)start, size), size);
            int loBin = (int)(80.0 * size / sampleRate), hiBin = (int)(2000.0 * size / sampleRate);
            hiBin = Math.Min(hiBin, mag.Length - 2);
            for (int i = Math.Max(loBin, 1); i < hiBin; i++)
            {
                if (mag[i] <= mag[i - 1] || mag[i] <= mag[i + 1]) continue;   // peaks only
                double freq = Fft.RefinePeak(mag, i, size, sampleRate);
                if (freq <= 0) continue;
                double cents = 1200 * Math.Log2(freq / 440.0);
                double offset = cents - 100 * Math.Round(cents / 100);        // -50..+50
                double angle = offset / 100 * 2 * Math.PI;
                sumSin += mag[i] * Math.Sin(angle);
                sumCos += mag[i] * Math.Cos(angle);
            }
        }
        if (sumSin == 0 && sumCos == 0) return 0;
        return Math.Atan2(sumSin, sumCos) / (2 * Math.PI) * 100;
    }

    // ----- spectra, chroma, phase, chords ------------------------------------------------

    /// <summary>
    /// Mean magnitude spectrum across a span, taken as several overlapping windows rather
    /// than one. A bar at any sane tempo is longer than the transform, so a single window
    /// would describe the first three quarters of a second and call it the bar.
    /// </summary>
    private static double[] AverageSpectrum(double[] samples, long start, int length, int windows)
    {
        long available = Math.Min(length, samples.LongLength - start);
        if (start < 0 || available <= 0) return new double[ChromaFftSize / 2 + 1];
        int count = available <= ChromaFftSize ? 1 : Math.Max(1, windows);
        long step = count == 1 ? 0 : (available - ChromaFftSize) / (count - 1);

        double[]? sum = null;
        for (int w = 0; w < count; w++)
        {
            long at = start + w * step;
            int take = (int)Math.Min(ChromaFftSize, samples.LongLength - at);
            if (take <= 0) break;
            var mag = Fft.Magnitudes(samples.AsSpan((int)at, take), ChromaFftSize);
            if (sum is null) sum = mag;
            else for (int i = 0; i < sum.Length; i++) sum[i] += mag[i];
        }
        if (sum is null) return new double[ChromaFftSize / 2 + 1];
        for (int i = 0; i < sum.Length; i++) sum[i] /= count;
        return sum;
    }

    /// <summary>Energy per pitch class over the harmony range, ignoring the kick below and
    /// the cymbals above.</summary>
    private static double[] ChromaOf(double[] spectrum, int sampleRate, double referenceHz)
    {
        var chroma = new double[12];
        int lo = Math.Max(1, (int)(ChromaLowHz * ChromaFftSize / sampleRate));
        int hi = Math.Min(spectrum.Length - 1, (int)(ChromaHighHz * ChromaFftSize / sampleRate));
        for (int i = lo; i <= hi; i++)
        {
            double freq = Fft.BinFrequency(i, ChromaFftSize, sampleRate);
            int pitchClass = (int)Math.Round(12 * Math.Log2(freq / referenceHz) + 69) % 12;
            if (pitchClass < 0) pitchClass += 12;
            chroma[pitchClass] += spectrum[i] * spectrum[i];
        }
        return chroma;
    }

    private static double BandOf(double[] spectrum, int sampleRate, double lo, double hi)
    {
        int a = Math.Max(1, (int)(lo * ChromaFftSize / sampleRate));
        int b = Math.Min(spectrum.Length - 1, (int)(hi * ChromaFftSize / sampleRate));
        double sum = 0;
        for (int i = a; i <= b; i++) sum += spectrum[i] * spectrum[i];
        return sum / Math.Max(1, b - a + 1);
    }

    /// <summary>
    /// Where the bar line falls. Eight candidate offsets across one bar; the winner is the
    /// one whose windows match chord templates best, because a window that straddles a
    /// downbeat contains two chords and matches nothing well.
    ///
    /// A later offset has to win by a clear margin, not a hair. Offsets an eighth of a bar
    /// apart score within a rounding error of each other, but the late ones push the whole
    /// grid on by a bar and rotate the chord loop — a chart starting on the wrong chord.
    /// Choosing a late offset amounts to claiming most of the first bar is a pickup, and that
    /// deserves real evidence rather than a difference in the fourth decimal place.
    /// </summary>
    private static double FindBarPhase(double[] mid, int sampleRate, double barSeconds, double referenceHz)
    {
        const double MustBeatBy = 0.01;
        int barSamples = (int)(barSeconds * sampleRate);
        double bestPhase = 0, bestMean = -1;
        for (int step = 0; step < 8; step++)
        {
            double phase = step * barSeconds / 8;
            double total = 0;
            int count = 0;
            for (long at = (long)(phase * sampleRate);
                 at + barSamples <= mid.LongLength && count < 16;
                 at += barSamples)
            {
                var spectrum = AverageSpectrum(mid, at, barSamples, WindowsPerBar);
                total += MatchTriad(ChromaOf(spectrum, sampleRate, referenceHz)).Match;
                count++;
            }
            if (count == 0) continue;
            double mean = total / count;
            if (mean > bestMean + MustBeatBy) { bestMean = mean; bestPhase = phase; }
        }
        return bestPhase;
    }

    /// <summary>The major or minor triad whose shape best fits a chroma vector.</summary>
    private static (string Name, double Match) MatchTriad(double[] chroma)
    {
        double norm = Math.Sqrt(chroma.Sum(v => v * v));
        if (norm <= 0) return ("", 0);
        string best = ""; double bestScore = -1;
        for (int root = 0; root < 12; root++)
            foreach (bool minor in new[] { false, true })
            {
                // Root, third and fifth, weighted by how much each defines the chord.
                double dot = chroma[root] * 1.0
                    + chroma[(root + (minor ? 3 : 4)) % 12] * 0.9
                    + chroma[(root + 7) % 12] * 0.8;
                double templateNorm = Math.Sqrt(1.0 + 0.81 + 0.64);
                double score = dot / (norm * templateNorm);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = NoteNames[root] + (minor ? "m" : "");
                }
            }
        return (best, bestScore);
    }

    private static (string Key, double Match) MatchKey(double[] chroma)
    {
        string best = ""; double bestScore = -1;
        for (int root = 0; root < 12; root++)
            foreach (var (profile, minor) in new[] { (MajorProfile, false), (MinorProfile, true) })
            {
                var rotated = new double[12];
                for (int i = 0; i < 12; i++) rotated[i] = profile[(i - root + 12) % 12];
                double score = Correlation(chroma, rotated);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = NoteNames[root] + (minor ? " minor" : " major");
                }
            }
        return (best, bestScore);
    }

    // ----- sections ----------------------------------------------------------------------

    /// <summary>
    /// Splits the bar series where the music changes — a jump in level or a turn in harmony —
    /// then names each stretch, keys it, and folds it for its chord loop.
    /// </summary>
    private static IReadOnlyList<SongSection> Sectionise(List<double[]> barChroma, List<double> barEnergy,
                                                         double phase, double barSeconds)
    {
        int bars = barChroma.Count;
        if (bars < 8) return Array.Empty<SongSection>();

        // Boundaries land on 4-bar lines: pop sections do, and it keeps loops intact.
        var boundaries = new List<int> { 0 };
        for (int b = 4; b < bars - 3; b += 4)
        {
            double before = barEnergy.Skip(Math.Max(0, b - 4)).Take(4).Average();
            double after = barEnergy.Skip(b).Take(4).Average();
            double levelJump = Math.Abs(20 * Math.Log10((after + 1e-9) / (before + 1e-9)));
            double harmonyTurn = 1 - Correlation(Average(barChroma, Math.Max(0, b - 4), 4),
                                                 Average(barChroma, b, 4));
            if (levelJump > 3.0 || harmonyTurn > 0.35) boundaries.Add(b);
        }
        boundaries.Add(bars);

        // Merge anything too short to be a section of its own. Eight bars, not four: dropping
        // to four was tried against a real track and split its pre-chorus in half without
        // rescuing the short intro it was meant to rescue. A four-bar intro landing at the
        // head of the first verse is the price, and the labels are editable.
        for (int i = boundaries.Count - 2; i > 0; i--)
            if (boundaries[i + 1] - boundaries[i] < 8) boundaries.RemoveAt(i);

        var sections = new List<SongSection>();
        double loudest = barEnergy.Max();
        for (int i = 0; i + 1 < boundaries.Count; i++)
        {
            int from = boundaries[i], to = boundaries[i + 1];
            int length = to - from;
            var chroma = Average(barChroma, from, length);
            var (key, keyMatch) = MatchKey(chroma);
            var (loop, chords) = FoldForLoop(barChroma, from, length);
            double energy = 20 * Math.Log10((barEnergy.Skip(from).Take(length).Average() + 1e-9)
                / (loudest + 1e-9));
            sections.Add(new SongSection($"Section {i + 1}", Math.Round(phase + from * barSeconds, 1),
                length, key, Math.Round(keyMatch, 2), loop, chords, Math.Round(energy, 1)));
        }
        return sections;
    }

    /// <summary>
    /// The chord loop of one section. Tries 2, 4 and 8-bar loops, folding the section onto
    /// each length so repeats reinforce and everything else cancels, and keeps whichever
    /// length the chords then match best. That fold is what turns a noisy bar-by-bar reading
    /// into a chart a player can use.
    ///
    /// Shorter loops win near-ties, because an eight-bar reading of a two-bar turnaround is
    /// the same chart written four times, and the short one is what belongs on the stand.
    /// </summary>
    private static (int LoopBars, IReadOnlyList<SongChord> Chords) FoldForLoop(
        List<double[]> barChroma, int from, int length)
    {
        int bestLoop = 0; double bestMean = -1;
        IReadOnlyList<SongChord> bestChords = Array.Empty<SongChord>();
        foreach (int loop in new[] { 2, 4, 8 })
        {
            if (length < loop * 2) continue;
            var folded = new double[loop][];
            for (int position = 0; position < loop; position++)
            {
                var sum = new double[12];
                int count = 0;
                for (int bar = from + position; bar < from + length; bar += loop)
                {
                    for (int p = 0; p < 12; p++) sum[p] += barChroma[bar][p];
                    count++;
                }
                for (int p = 0; p < 12; p++) sum[p] /= Math.Max(1, count);
                folded[position] = sum;
            }
            var chords = folded.Select(MatchTriad)
                .Select(m => new SongChord(m.Match >= LabelFloor ? m.Name : "?", Math.Round(m.Match, 2)))
                .ToList();
            double mean = chords.Average(c => c.Match);
            if (mean > bestMean + 0.01) { bestMean = mean; bestLoop = loop; bestChords = chords; }
        }

        // A loop that repeats inside itself is really the shorter loop. A section sitting on
        // one chord should say so once; "Bm Bm" is not a two-bar turnaround.
        for (int period = 1; period < bestChords.Count; period++)
        {
            if (bestChords.Count % period != 0) continue;
            bool repeats = true;
            for (int i = period; i < bestChords.Count && repeats; i++)
                repeats = bestChords[i].Name == bestChords[i - period].Name;
            if (repeats) { bestChords = bestChords.Take(period).ToList(); bestLoop = period; break; }
        }
        return (bestLoop, bestChords);
    }

    // ----- bands -------------------------------------------------------------------------

    /// <summary>
    /// What each part of the mix is made of. Readings are taken at the loudest bar, where the
    /// arrangement is complete — a layer's character is clearest when everything is playing.
    /// </summary>
    private static (IReadOnlyList<SongLayerEvidence>, double LowCorrelation, double Width, bool HasHook)
        Bands(short[] left, short[] right, double[] mid, int sampleRate, int barSamples,
              List<double> barEnergy)
    {
        var evidence = new List<SongLayerEvidence>();
        int loudestBar = barEnergy.Count > 0 ? barEnergy.IndexOf(barEnergy.Max()) : 0;
        long at = Math.Max(0, Math.Min(mid.LongLength - barSamples, (long)loudestBar * barSamples));
        var spectrum = AverageSpectrum(mid, at, barSamples, WindowsPerBar);

        double Band(double lo, double hi) => 10 * Math.Log10(BandOf(spectrum, sampleRate, lo, hi) + 1e-12);
        double whole = Band(30, 10000);
        double Level(double lo, double hi) => Band(lo, hi) - whole;

        double fundamental = Band(55, 120);
        double second = Band(120, 250) - fundamental;
        double growl = Band(250, 700) - fundamental;

        // Is there a bass part worth doubling? Judged against the body of the mix, not
        // against an absolute level, which would only measure how loud the master is.
        bool lowHook = Band(40, 160) - Band(160, 2000) > LowHookFloorDb;

        double low = Level(40, 160);
        evidence.Add(new SongLayerEvidence("Low end 55–250 Hz", Math.Round(low, 1),
            Math.Round(second, 1), Math.Round(growl, 1), low > BandFloorDb,
            growl < -3 ? "Round and sub-forward — a synth bass, not a plucked string."
                       : "Growly and harmonic-rich — a picked or driven bass character."));

        double middle = Level(700, 2000);
        evidence.Add(new SongLayerEvidence("Middle 0.7–2 kHz", Math.Round(middle, 1), 0, 0,
            middle > BandFloorDb, "Where a comp instrument and a sustained pad live."));

        double top = Level(2000, 8000);
        evidence.Add(new SongLayerEvidence("Top 2–8 kHz", Math.Round(top, 1), 0, 0,
            top > BandFloorDb, "Stabs, bells and air."));

        // Stereo: is the low end centred, and how wide is the whole picture?
        double lowCorrelation = ChannelCorrelation(left, right, sampleRate, 0, 120);
        double highCorrelation = ChannelCorrelation(left, right, sampleRate, 800, 8000);
        double width = Math.Round((1 - highCorrelation) * 100, 1);
        return (evidence, lowCorrelation - highCorrelation, width, lowHook);
    }

    // Both floors sit in a gap wide enough that no reasonable master lands in it. Measured
    // on a full pop mix against a synthesized one whose lowest note is A3: the bass octave
    // runs 9.6 dB above the body of the real mix and 41 dB below it without a bass part, and
    // bands carrying real content read within 7 dB of the whole mix while empty ones read
    // 30 dB down.
    private const double LowHookFloorDb = -10, BandFloorDb = -20;

    /// <summary>Correlation of the two channels within a band — near 1 means centred.</summary>
    private static double ChannelCorrelation(short[] left, short[] right, int sampleRate, double lo, double hi)
    {
        int n = Math.Min(Math.Min(left.Length, right.Length), sampleRate * 60);
        if (n < ChromaFftSize * 2) return 1;
        double sum = 0; int windows = 0;
        var l = new double[ChromaFftSize];
        var r = new double[ChromaFftSize];
        for (int start = 0; start + ChromaFftSize <= n; start += ChromaFftSize * 4)
        {
            for (int i = 0; i < ChromaFftSize; i++)
            {
                l[i] = left[start + i] / 32768.0;
                r[i] = right[start + i] / 32768.0;
            }
            var lm = Fft.Magnitudes(l, ChromaFftSize);
            var rm = Fft.Magnitudes(r, ChromaFftSize);
            int a = Math.Max(1, (int)(lo * ChromaFftSize / sampleRate));
            int b = Math.Min(lm.Length - 1, (int)(hi * ChromaFftSize / sampleRate));
            if (b <= a) continue;
            sum += Correlation(lm.AsSpan(a, b - a), rm.AsSpan(a, b - a));
            windows++;
        }
        return windows == 0 ? 1 : sum / windows;
    }

    // ----- small maths -------------------------------------------------------------------

    private static double[] Average(List<double[]> vectors, int from, int count)
    {
        var sum = new double[12];
        int taken = 0;
        for (int i = from; i < from + count && i < vectors.Count; i++, taken++)
            for (int p = 0; p < 12; p++) sum[p] += vectors[i][p];
        if (taken > 0) for (int p = 0; p < 12; p++) sum[p] /= taken;
        return sum;
    }

    private static double Rms(ReadOnlySpan<double> samples)
    {
        double sum = 0;
        foreach (double s in samples) sum += s * s;
        return Math.Sqrt(sum / Math.Max(1, samples.Length));
    }

    private static double Correlation(ReadOnlySpan<double> a, ReadOnlySpan<double> b)
    {
        int n = Math.Min(a.Length, b.Length);
        if (n < 2) return 0;
        double meanA = 0, meanB = 0;
        for (int i = 0; i < n; i++) { meanA += a[i]; meanB += b[i]; }
        meanA /= n; meanB /= n;
        double num = 0, da = 0, db = 0;
        for (int i = 0; i < n; i++)
        {
            double x = a[i] - meanA, y = b[i] - meanB;
            num += x * y; da += x * x; db += y * y;
        }
        double denom = Math.Sqrt(da * db);
        return denom < 1e-15 ? 0 : num / denom;
    }

    private static double Correlation(double[] a, double[] b) =>
        Correlation(a.AsSpan(), b.AsSpan());
}
