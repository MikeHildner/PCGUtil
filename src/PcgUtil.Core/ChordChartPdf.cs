namespace PcgUtil.Core;

/// <summary>
/// Draws the chord chart a measured song produces: one page, sections down the left, each
/// one's loop written out in chords big enough to read from a music stand.
///
/// Everything the analysis was unsure about stays visibly unsure. Chords it could not match
/// well are greyed and carry a question mark, keys it could not establish are left out of the
/// summary rather than asserted, and the footer says plainly that a player's ears outrank the
/// page. A chart that hides its own uncertainty is worse than no chart, because the one place
/// you find out is on stage.
/// </summary>
public static class ChordChartPdf
{
    private const double PageW = PdfWriter.LetterLandscapeWidth;    // 792
    private const double PageH = PdfWriter.LetterLandscapeHeight;   // 612
    private const double Margin = 28.8;
    private const double Right = PageW - Margin;
    private const double Floor = PageH - Margin - 26;   // keeps the footer's room

    private const string Ink = "111111", Muted = "666666", Faint = "999999";
    private const string Rule = "dddddd", RowRule = "eeeeee", HeadFill = "f3f3f3";
    private const string BoxFill = "f7f6f3";

    private const double LabelW = 118;      // section name and timecode
    private const double ChordSize = 19;    // the number that makes this readable at arm's length

    public static byte[] Render(SongProfile profile, string title, string? sourceFile = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var pdf = new PdfWriter();
        pdf.BeginPage(PageW, PageH);
        Draw(pdf, profile, title, sourceFile);
        return pdf.ToBytes();
    }

    /// <summary>PDF measures up from the bottom; the layout below thinks from the top.</summary>
    private static double Y(double fromTop) => PageH - fromTop;

    private static void Draw(PdfWriter pdf, SongProfile profile, string title, string? sourceFile)
    {
        double top = Margin;

        pdf.Text(PdfWriter.Truncate(title, PdfFont.HelveticaBold, 18, 460),
                 Margin, Y(top + 17), PdfFont.HelveticaBold, 18, Ink);

        var meta = new List<string> { $"{profile.Bpm:0.#} BPM" };
        if (profile.BarSeconds > 0) meta.Add($"{profile.BarSeconds:0.00} s per bar");
        if (Math.Abs(profile.TuningCents) >= 5) meta.Add($"tuned {profile.TuningCents:+0;-0} cents");
        if (profile.DurationSeconds > 0)
            meta.Add($"{(int)(profile.DurationSeconds / 60)}:{profile.DurationSeconds % 60:00}");
        pdf.TextRight(string.Join("  ·  ", meta), Right, Y(top + 15), PdfFont.Helvetica, 9, Muted);

        top += 24;
        // Separated by an en dash, not an arrow: the page is WinAnsi and an arrow is not in
        // it, so "→" would silently print as a question mark. The lead-in carries the order.
        var journey = profile.KeyJourney;
        string keyLine = journey.Count switch
        {
            0 => "No key the analysis is confident enough to name.",
            1 => $"In {journey[0]} throughout.",
            _ => $"Keys in order: {string.Join(" – ", journey)}.",
        };
        pdf.Text(keyLine, Margin, Y(top + 9), PdfFont.Helvetica, 9.5, Ink);

        if (profile.Warning is not null)
        {
            top += 14;
            pdf.Text(profile.Warning, Margin, Y(top + 9), PdfFont.HelveticaBold, 9, "8a3d1d");
        }

        top += 16;
        pdf.Line(Margin, Y(top), Right, Y(top), Rule);
        top += 12;

        if (profile.Sections.Count == 0)
        {
            pdf.Text("Nothing to chart — the recording was too short or too quiet to read.",
                     Margin, Y(top + 11), PdfFont.Helvetica, 11, Muted);
            Footer(pdf, sourceFile);
            return;
        }

        // Rows are sized to the widest loop on the page, so every section's bars line up
        // vertically and the eye can run straight down a column.
        int widest = Math.Max(1, profile.Sections.Max(s => Math.Max(1, s.Chords.Count)));
        double cellW = (Right - Margin - LabelW) / widest;
        double rowH = 34;

        foreach (var section in profile.Sections)
        {
            if (top + rowH > Floor)
            {
                pdf.Text("… more sections than fit on one page.",
                         Margin, Y(top + 10), PdfFont.Helvetica, 9, Faint);
                break;
            }

            pdf.FillRect(Margin, Y(top + rowH), LabelW, rowH, HeadFill);
            pdf.Text(PdfWriter.Truncate(section.Name, PdfFont.HelveticaBold, 10, LabelW - 10),
                     Margin + 5, Y(top + 13), PdfFont.HelveticaBold, 10, Ink);
            string span = $"{section.Timecode} · {section.Bars} bars";
            pdf.Text(span, Margin + 5, Y(top + 25), PdfFont.Helvetica, 8, Muted);
            if (!section.KeyIsWeak)
                pdf.Text(PdfWriter.Truncate(section.Key, PdfFont.Helvetica, 7.5, LabelW - 10),
                         Margin + 5, Y(top + 32), PdfFont.Helvetica, 7.5, Faint);

            for (int bar = 0; bar < section.Chords.Count && bar < widest; bar++)
            {
                var chord = section.Chords[bar];
                double x = Margin + LabelW + bar * cellW;
                pdf.StrokeRect(x, Y(top + rowH), cellW, rowH, RowRule, 0.5);
                pdf.TextCentre(chord.Display, x + cellW / 2, Y(top + 24),
                               PdfFont.HelveticaBold, ChordSize, chord.Weak ? Faint : Ink);
            }

            top += rowH;
            pdf.Line(Margin, Y(top), Right, Y(top), Rule);
        }

        top += 12;
        if (top + 46 < Floor) DelayGrid(pdf, profile, top);
        Footer(pdf, sourceFile);
    }

    /// <summary>
    /// Delay times that land on this song's grid. Not a claim that the record uses a delay —
    /// just the arithmetic, so a tempo-synced effect can be set without doing it by hand.
    /// </summary>
    private static void DelayGrid(PdfWriter pdf, SongProfile profile, double top)
    {
        var grid = profile.DelayGrid;
        double boxH = 34;
        pdf.Box(Margin, Y(top + boxH), Right - Margin, boxH, BoxFill, Rule, 0.5);
        pdf.Text("Delay times on this tempo", Margin + 8, Y(top + 13), PdfFont.HelveticaBold, 8.5, Ink);

        double x = Margin + 8;
        foreach (var (name, ms) in grid)
        {
            pdf.Text(name, x, Y(top + 27), PdfFont.HelveticaBold, 9, Ink);
            pdf.Text($"{ms:0} ms", x + 26, Y(top + 27), PdfFont.Helvetica, 9, Muted);
            x += 96;
        }
    }

    private static void Footer(PdfWriter pdf, string? sourceFile)
    {
        double baseline = Y(PageH - Margin + 4);
        pdf.Line(Margin, baseline + 12, Right, baseline + 12, Rule);
        pdf.Text("Heard from the recording, not transcribed by a musician — greyed chords "
               + "marked ? are the ones the analysis was least sure of. Your ears outrank this page.",
                 Margin, baseline, PdfFont.Helvetica, 8, Muted);
        if (!string.IsNullOrWhiteSpace(sourceFile))
            pdf.TextRight(sourceFile, Right, baseline, PdfFont.Helvetica, 8, Faint);
    }
}
