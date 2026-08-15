namespace PcgUtil.Core;

/// <summary>One program the file could fill a role with, and the case for it.</summary>
public sealed record SongKitCandidate(int Bank, int Index, string Name, string Why, int Score)
{
    public string Label => $"{PcgBankLabels.Program(Bank)} #{Index:D3} {Name}";
}

/// <summary>
/// One line of the arrangement: what it does, whether the recording argues for it, where it
/// sits on the keyboard, and which of this file's programs could play it.
///
/// <paramref name="Measured"/> is the field that keeps this honest. A layer the analysis
/// found evidence for and a layer added because songs usually have one are not the same
/// claim, and a design that presents them identically invites the question "why is this
/// here?" — which is exactly the question that got asked the first time this was done by
/// hand, about a piano nothing had measured.
/// </summary>
public sealed record SongKitLayer(string Role, string Why, bool Measured, bool On,
                                  int BottomKey, int TopKey, int BottomVelocity, int TopVelocity,
                                  int Volume, IReadOnlyList<SongKitCandidate> Candidates)
{
    public string ZoneLabel => BottomKey == 0 && TopKey == 127
        ? "full keyboard"
        : $"{PcgNotes.Name(BottomKey)}–{PcgNotes.Name(TopKey)}";

    public string VelocityLabel => BottomVelocity <= 1 && TopVelocity >= 127
        ? "any velocity"
        : $"velocity {BottomVelocity}–{TopVelocity}";

    public SongKitCandidate? Best => Candidates.Count > 0 ? Candidates[0] : null;
}

/// <summary>What to build, before anyone has picked anything.</summary>
public sealed record SongKitPlan(decimal Tempo, IReadOnlyList<SongKitLayer> Layers, string? Note);

/// <summary>
/// Turns a measured song into a proposed combi: which layers the recording argues for, and
/// which of the player's own programs could cover each one.
///
/// It proposes; it never decides. Every layer can be switched off, every candidate list is a
/// ranking rather than a choice, and each one carries the reason it scored where it did, so
/// a player can disagree with the reasoning rather than just the result.
/// </summary>
public static class SongKit
{
    // Program categories, by the id stored in each record.
    private const int Keyboard = 0, Organ = 1, Strings = 3, VocalAiry = 4, Brass = 5,
                      BassSynthBass = 8, SlowSynth = 9, FastSynth = 10, MotionSynth = 12, Sfx = 13;

    /// <summary>
    /// The velocity a stab layer starts speaking at. Learned at the instrument: a gate of 108
    /// was set from the design and the brass simply never sounded under a real player's hands.
    /// </summary>
    public const int StabVelocityGate = 96;

    /// <summary>Where a left-hand bass part gives way to the right-hand comp.</summary>
    public const int SplitKey = 48;   // C3; the bass takes everything below

    private sealed record RoleSpec(string Role, int[] Categories, string[] Prefer, string[] Avoid,
                                   int BottomKey, int TopKey, int BottomVelocity, int Volume);

    public static SongKitPlan Suggest(SongProfile profile, PcgFile pcg, PcgCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(pcg);
        ArgumentNullException.ThrowIfNull(catalog);

        var programs = ProgramReader.Read(pcg).Where(p => !p.IsEmpty).ToList();
        var low = profile.Layers.FirstOrDefault();
        var middle = profile.Layers.Skip(1).FirstOrDefault();
        var top = profile.Layers.Skip(2).FirstOrDefault();

        // The bass reading tells us which kind of bass, not just whether there is one.
        bool roundBass = low is not null && low.Growl < -3;
        var layers = new List<SongKitLayer>
        {
            Build(programs, catalog,
                new RoleSpec("Bass", new[] { BassSynthBass },
                    roundBass ? new[] { "analog", "old style", "round", "sub", "syn" }
                              : new[] { "pick", "finger", "electric", "slap", "acoustic" },
                    roundBass ? new[] { "pick", "slap", "acoustic" } : new[] { "syn" },
                    0, SplitKey - 1, 1, 127),
                profile.HasLowHook,
                measured: true,
                why: profile.HasLowHook
                    ? (low?.Note ?? "There is a bass part to double.")
                      + " Under the left hand, below the split."
                    : "No bass part in the recording worth doubling — off unless you want one."),

            Build(programs, catalog,
                new RoleSpec("Strings", new[] { Strings },
                    new[] { "analog", "vintage", "ensemble", "solina", "stereo" },
                    new[] { "pizz", "staccato", "solo" },
                    SplitKey, 127, 1, 90),
                on: true,
                measured: middle?.Present ?? false,
                why: "A sustained line over the top — the layer that carries a synth-pop "
                   + "arrangement between the bass and the stabs."),

            Build(programs, catalog,
                new RoleSpec("Pad", new[] { Organ, SlowSynth, VocalAiry },
                    new[] { "vox", "organ", "pad", "warm", "air" },
                    new[] { "lead", "solo" },
                    SplitKey, 127, 1, 60),
                on: middle?.Present ?? false,
                measured: middle?.Present ?? false,
                why: "Fills the middle underneath everything else. Kept quiet — it is the "
                   + "layer you should feel rather than hear."),

            Build(programs, catalog,
                new RoleSpec("Stabs", new[] { Brass, FastSynth },
                    new[] { "section", "stab", "hit", "sfz", "ensemble" },
                    new[] { "solo", "mute", "flugel" },
                    60, 127, StabVelocityGate, 110),
                on: top?.Present ?? false,
                measured: top?.Present ?? false,
                why: $"Only speaks above velocity {StabVelocityGate}, so it stays out of the way "
                   + "until you dig in."),

            Build(programs, catalog,
                new RoleSpec("Comp", new[] { Keyboard },
                    new[] { "grand", "piano", "ep", "rhodes", "wurli", "tine" },
                    new[] { "clav", "harpsi" },
                    SplitKey, 127, 1, 100),
                on: false,
                measured: false,
                why: "Nothing in the recording argues for this one — a mix cannot tell a piano "
                   + "comp from the rest of the midrange. Here because arrangements usually "
                   + "want one, and off until you say otherwise."),

            Build(programs, catalog,
                new RoleSpec("Sweep", new[] { Sfx, MotionSynth },
                    new[] { "sweep", "riser", "noise", "reverse", "whoosh", "rise" },
                    Array.Empty<string>(),
                    60, 127, 1, 80),
                on: false,
                measured: false,
                why: "For an intro rise or a transition. Off by default: a sweep is a moment in "
                   + "the arrangement, not a layer you hold down."),
        };

        string? note = profile.Warning is not null
            ? "The tempo could not be measured confidently, so the combi tempo below is a guess."
            : null;

        decimal tempo = Math.Clamp((decimal)Math.Round(profile.Bpm, 2), 40m, 300m);
        return new SongKitPlan(tempo, layers, note);
    }

    private static SongKitLayer Build(List<ProgramInfo> programs, PcgCatalog catalog, RoleSpec spec,
                                      bool on, bool measured, string why)
    {
        var candidates = programs
            .Select(p => Score(p, catalog, spec))
            .Where(c => c is not null)
            .Select(c => c!)
            .OrderByDescending(c => c.Score)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Take(12)
            .ToList();

        return new SongKitLayer(spec.Role, why, measured, on && candidates.Count > 0,
            spec.BottomKey, spec.TopKey, spec.BottomVelocity, 127, spec.Volume, candidates);
    }

    /// <summary>
    /// Scores one program for one role. The category the player filed it under counts for
    /// most — it is the only judgement in the file made by someone who heard the sound — with
    /// the name breaking ties, since a patch called "Vintage Analog Strings" is telling you
    /// something a category id cannot.
    /// </summary>
    private static SongKitCandidate? Score(ProgramInfo program, PcgCatalog catalog, RoleSpec spec)
    {
        bool rightCategory = spec.Categories.Contains(program.Category);
        string name = program.Name;
        var matched = spec.Prefer.Where(k => name.Contains(k, StringComparison.OrdinalIgnoreCase)).ToList();
        bool avoided = spec.Avoid.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase));

        // A name alone is not enough: "Bass Drum" is not a bass, and every role would
        // otherwise pull in half the drum bank.
        if (!rightCategory) return null;

        int score = 100 + matched.Count * 25 - (avoided ? 60 : 0) + (program.Favorite ? 10 : 0);

        var why = new List<string> { catalog.ProgramCategoryName(program.Category) };
        if (matched.Count > 0) why.Add($"name says {string.Join(", ", matched)}");
        if (avoided) why.Add("name suggests a different use");
        if (program.Favorite) why.Add("one of your favourites");
        if (program.ExiEngine is int engine) why.Add(ExiEngines.Name(engine));

        return new SongKitCandidate(program.Bank, program.Index, name,
            string.Join(" · ", why), score);
    }
}
