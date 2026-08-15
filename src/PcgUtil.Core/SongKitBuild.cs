namespace PcgUtil.Core;

/// <summary>One layer as the player finally wants it, after any swapping and switching off.</summary>
public sealed record SongKitSelection(string Role, int ProgramBank, int ProgramIndex,
                                      int BottomKey, int TopKey, int BottomVelocity, int TopVelocity,
                                      int Volume, bool CopyEffects);

/// <summary>What happened to one layer, in words a player can act on.</summary>
public sealed record SongKitBuildStep(int Timbre, string Role, string Program, string Outcome,
                                      bool EffectsCopied);

/// <summary>The edited image, and an account of what was done to produce it.</summary>
public sealed record SongKitBuildResult(byte[] Data, IReadOnlyList<SongKitBuildStep> Steps,
                                        string Summary);

/// <summary>
/// Writes a combi from a set of chosen layers — the sequence the first one was built by hand
/// with, made repeatable.
///
/// Two rules govern it. It only ever writes into a slot that is empty or still an init combi,
/// because the whole point of the feature is to add something to a file rather than to
/// quietly replace a patch someone made. And a layer's effects are copied only when all of
/// them fit: a brass patch needing five insert slots with three free would otherwise arrive
/// half-effected, sounding wrong in a way that is very hard to diagnose on stage.
/// </summary>
public static class SongKitBuild
{
    /// <summary>Layers follow the instrument's global channel, so the combi plays from the
    /// keyboard on whatever channel the instrument it is loaded into happens to use.</summary>
    public const int GlobalChannel = 16;

    /// <summary>
    /// Builds the combi at <paramref name="bank"/>/<paramref name="index"/> from
    /// <paramref name="layers"/>, in order: layer one becomes timbre one. Unused timbres are
    /// switched off so nothing left in the slot can sound.
    /// </summary>
    public static SongKitBuildResult Apply(PcgFile pcg, int bank, int index, string name,
                                           decimal tempo, IReadOnlyList<SongKitSelection> layers)
    {
        ArgumentNullException.ThrowIfNull(pcg);
        ArgumentNullException.ThrowIfNull(layers);
        if (layers.Count == 0)
            throw new ArgumentException("A combi needs at least one layer.", nameof(layers));
        if (layers.Count > CombiReader.TimbresPerCombi)
            throw new ArgumentException(
                $"A combi holds {CombiReader.TimbresPerCombi} timbres; {layers.Count} were given.",
                nameof(layers));

        var target = CombiReader.Read(pcg).SingleOrDefault(c => c.Bank == bank && c.Index == index)
            ?? throw new ArgumentOutOfRangeException(nameof(index),
                $"{PcgBankLabels.Combi(bank)} has no combi {index}.");
        if (!target.IsEmptyOrInit)
            throw new InvalidOperationException(
                $"{PcgBankLabels.Combi(bank)} #{index:D3} holds \"{target.Name}\". Song Kit only "
                + "writes into an empty or init slot — pick another, or clear that one first.");

        var catalog = PcgCatalog.Build(pcg);
        var steps = new List<SongKitBuildStep>();
        var data = PcgEditor.RenameCombi(pcg, bank, index, name);

        for (int timbre = 0; timbre < layers.Count; timbre++)
        {
            var layer = layers[timbre];
            var current = PcgReader.Parse(data);
            string program = catalog.ResolveProgram(
                PcgCatalog.ProgramBankPcgIdForIndex(layer.ProgramBank), layer.ProgramIndex) ?? "";
            string label = $"{PcgBankLabels.Program(layer.ProgramBank)} #{layer.ProgramIndex:D3} {program}".Trim();

            // Effects first: the copy points the timbre at its program as part of the same
            // write, so doing it after would be undone by it.
            bool copied = false;
            string outcome;
            if (layer.CopyEffects)
            {
                var plan = ProgramFxCopy.Plan(current, layer.ProgramBank, layer.ProgramIndex, bank, index);
                if (plan.NeededIfx == 0)
                {
                    outcome = "No insert effects to bring across.";
                }
                else if (plan.Fits)
                {
                    data = ProgramFxCopy.Apply(current, layer.ProgramBank, layer.ProgramIndex,
                                               bank, index, timbre);
                    current = PcgReader.Parse(data);
                    copied = true;
                    outcome = $"{plan.NeededIfx} insert effect{(plan.NeededIfx == 1 ? "" : "s")} copied.";
                }
                else
                {
                    outcome = $"Effects left behind — this program needs {plan.NeededIfx} insert "
                            + $"slots and {plan.FreeIfx.Count} are free. The layer plays dry.";
                }
            }
            else
            {
                outcome = "Effects not requested.";
            }

            data = PcgEditor.SetTimbre(current, bank, index, timbre, new TimbreSpec(
                TimbreStatus.Int, GlobalChannel,
                layer.BottomKey, layer.TopKey, layer.BottomVelocity, layer.TopVelocity,
                layer.Volume,
                // The effects copy has already pointed the timbre; pointing it again would be
                // the same write twice, but leaving it null when nothing pointed it would
                // leave the layer playing whatever the init slot referenced.
                copied ? null : layer.ProgramBank, layer.ProgramIndex));

            steps.Add(new SongKitBuildStep(timbre, layer.Role, label, outcome, copied));
        }

        // Anything the init slot had beyond our layers must not sound.
        for (int timbre = layers.Count; timbre < CombiReader.TimbresPerCombi; timbre++)
        {
            var current = PcgReader.Parse(data);
            if (current is null) break;
            var existing = CombiReader.Read(current).Single(c => c.Bank == bank && c.Index == index);
            if (existing.Timbres[timbre].Status == TimbreStatus.Off) continue;
            data = PcgEditor.SetTimbreStatus(current, bank, index, timbre, TimbreStatus.Off);
        }

        data = PcgEditor.SetCombiTempo(PcgReader.Parse(data), bank, index, tempo);

        int withEffects = steps.Count(s => s.EffectsCopied);
        var summary = $"{name} built in {PcgBankLabels.Combi(bank)} #{index:D3}: "
            + $"{layers.Count} layer{(layers.Count == 1 ? "" : "s")} at {tempo:0.##} BPM"
            + (withEffects > 0 ? $", {withEffects} carrying their own effects." : ".");
        return new SongKitBuildResult(data, steps, summary);
    }
}
