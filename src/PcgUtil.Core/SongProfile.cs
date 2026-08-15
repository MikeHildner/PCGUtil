namespace PcgUtil.Core;

/// <summary>One chord the analysis believes it heard, and how much it believes it.</summary>
public sealed record SongChord(string Name, double Match)
{
    /// <summary>Below this the third is not reliably visible in a mixed track, so the page
    /// marks the chord as "root probably right, colour by ear".</summary>
    public const double WeakBelow = 0.70;

    public bool Weak => Match < WeakBelow;

    public string Display => Weak ? Name + "?" : Name;
}

/// <summary>
/// A stretch of the song that behaves like one thing — a verse, a chorus — with the key it
/// sits in and the chord loop it repeats.
/// </summary>
public sealed record SongSection(string Name, double StartSeconds, int Bars, string Key,
                                 double KeyMatch, int LoopBars, IReadOnlyList<SongChord> Chords,
                                 double Energy)
{
    /// <summary>Below this the key is a guess. Naming a key from eight bars of a dense mix
    /// often lands on the dominant or the relative minor instead of the tonic, and a guess
    /// printed plainly reads as a fact.</summary>
    public const double KeyWeakBelow = 0.70;

    public bool KeyIsWeak => KeyMatch < KeyWeakBelow;

    public string KeyDisplay => KeyIsWeak ? Key + "?" : Key;

    public double Confidence => Chords.Count == 0 ? 0 : Chords.Average(c => c.Match);

    public string Timecode => $"{(int)(StartSeconds / 60)}:{StartSeconds % 60:00}";
}

/// <summary>
/// What one band of the mix is doing — the evidence behind a layer suggestion.
///
/// <paramref name="LevelDb"/> is how loud the band is against the whole mix, which is the
/// only comparison that survives mastering: an absolute level measures how hot the master
/// is, not what was played. <paramref name="SecondHarmonic"/> and <paramref name="Growl"/>
/// describe bass character — the octave-up and midrange content sitting over the bass
/// fundamental, which is what separates a round synth bass from a picked one — and are left
/// at zero for the bands where they mean nothing.
/// </summary>
public sealed record SongLayerEvidence(string Band, double LevelDb, double SecondHarmonic,
                                       double Growl, bool Present, string Note);

/// <summary>
/// Everything measured from a track. Deliberately a bag of evidence rather than a verdict:
/// the suggestions built on top cite these numbers, and the UI shows them, because a
/// measurement a player can see is one they can overrule.
/// </summary>
public sealed record SongProfile(double Bpm, double BpmConfidence, double BarPhaseSeconds,
                                 double TuningCents, double DurationSeconds,
                                 IReadOnlyList<SongSection> Sections,
                                 IReadOnlyList<SongLayerEvidence> Layers,
                                 double LowEndCorrelation, double Width,
                                 bool HasLowHook, string? Warning)
{
    public double BarSeconds => Bpm > 0 ? 60.0 / Bpm * 4 : 0;

    /// <summary>
    /// The keys the song actually visits, in order, without repeats — a song that modulates
    /// is described by its journey, not by an average that fits none of it.
    ///
    /// Sections whose key is only a guess are passed over rather than listed. They are still
    /// in <see cref="Sections"/> with their scores, but a key the analysis is unsure of does
    /// not belong in a line that reads as the song's harmonic plan.
    /// </summary>
    public IReadOnlyList<string> KeyJourney
    {
        get
        {
            var journey = new List<string>();
            foreach (var s in Sections)
                if (!s.KeyIsWeak && (journey.Count == 0 || journey[^1] != s.Key))
                    journey.Add(s.Key);
            return journey;
        }
    }

    /// <summary>Delay times that land on this song's grid, for setting up tempo-synced FX.</summary>
    public IReadOnlyDictionary<string, double> DelayGrid
    {
        get
        {
            double beat = Bpm > 0 ? 60_000 / Bpm : 0;
            return new Dictionary<string, double>
            {
                ["1/4"] = Math.Round(beat, 0),
                ["1/8d"] = Math.Round(beat * 0.75, 0),
                ["1/8"] = Math.Round(beat * 0.5, 0),
                ["1/8T"] = Math.Round(beat / 3, 0),
                ["1/16"] = Math.Round(beat * 0.25, 0),
            };
        }
    }
}
