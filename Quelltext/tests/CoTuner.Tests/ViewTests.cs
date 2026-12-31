using System.Runtime.InteropServices;
using System.Text;
using CoTuner.Cli;
using CoTuner.Core;
using CoTuner.Preflight;
using Xunit;

namespace CoTuner.Tests;

/// <summary>Ansichten der Menüpunkte 5 bis 9, Speichern des Übertragungsblatts und Readme.txt. Alle Werte sind frei gewählt.</summary>
public class ViewTests
{
    private static readonly int[] SetA = [-24, -25, -22, -25, -25, -21, -24, -25, -24, -24, -24, -24, -20, -24, -24, -24];
    private static TuneResult Result => new(new DateTime(2000, 1, 12, 9, 30, 0, DateTimeKind.Utc), "9.9.9", SetA, [.. SetA.Select(v => v + 2)], [0, 0, 0, 0, 2], 5750);

    private static string Line(Span[] l) => string.Concat(l.Select(s => s.Text));
    private static string Text(IEnumerable<Span[]> lines) => string.Join("\n", lines.Select(Line));

    /// <summary>Titel (2), Einleitung und Leerzeile (3), Tastenzeile (2), Eingabe (1): Der Rest des Fensters gehört der Ansicht.</summary>
    private static List<Span[]> Fits(IEnumerable<Span[]> lines)
    {
        var all = lines.ToList();
        Assert.True(all.Count <= Ui.Rows - 8, $"{all.Count} Zeilen");
        Assert.All(all, l => Assert.True(Line(l).Length <= Ui.Width - 1, Line(l)));
        return all;
    }

    [Fact]
    public void Aktive_Werte_stehen_je_CCD_ueber_Satz_A_und_B_und_nur_Abweichungen_sind_gelb()
    {
        var same = Fits(Ui.ActiveLines(new ActiveValues(SetA, 5750, [0, 0, 0, 0, 2], null), Result, "tune-x", 8));
        Assert.Contains(same, l => Line(l).Contains("entsprechen Satz A (getestet)") && l.Any(s => s.Tone == Tone.Good));
        // Gelb erscheint dann nur in der Legende.
        Assert.Single(same, l => l.Any(s => s.Tone == Tone.Warn));

        int[] off = [.. SetA];
        off[4] = -20; off[12] = 0;
        var differs = Fits(Ui.ActiveLines(new ActiveValues(off, 5775, [0, 0, 0, 0, 0], null), Result, "tune-x", 8));
        Assert.Contains("gegenüber Satz A bei 2 Kernen", Text(differs));
        Assert.Equal(new[] { "-20", "0" }, differs.Where(l => Line(l).TrimStart().StartsWith("aktiv", StringComparison.Ordinal)).Take(2)
            .SelectMany(l => l.Where(s => s.Tone == Tone.Warn)).Select(s => s.Text.Trim()));

        var reserve = Fits(Ui.ActiveLines(new ActiveValues([.. Result.CoReserve], 5750, [0, 0, 0, 0, 2], null), Result, "tune-x", 8));
        Assert.Contains("Satz B (Reserve, nicht getestet)", Text(reserve));
        var zero = Fits(Ui.ActiveLines(new ActiveValues(new int[16], 5750, new int[5], null), Result, "tune-x", 8));
        Assert.Contains("Alle CO-Werte stehen auf 0.", Text(zero));
        // Ohne Ergebnis und ohne lesbaren Curve Shaper bleibt die Ansicht vollständig.
        Assert.Contains("kein Zugriff", Text(Fits(Ui.ActiveLines(new ActiveValues(SetA, null, null, "kein Zugriff"), null, null, 8))));
    }

    [Fact]
    public void Blatt_zeigt_getesteten_Satz_gruen_und_Reserve_gelb()
    {
        var lines = Fits(Ui.SheetLines(Result, 5750, "tune-x", 8));
        var a = lines.Where(l => Line(l).TrimStart().StartsWith("Satz A  ", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, a.Count);
        Assert.All(a, l => Assert.Equal(8, l.Count(s => s.Tone == Tone.Good)));
        var b = lines.Where(l => Line(l).TrimStart().StartsWith("Satz B  ", StringComparison.Ordinal)).ToList();
        Assert.All(b, l => Assert.Equal(8, l.Count(s => s.Tone == Tone.Warn)));
        Assert.Contains("nicht mischen", Text(lines));
        // Nur CO gesucht: kein erfundener Wert für Curve Shaper und Taktgrenze.
        var co = Text(Fits(Ui.SheetLines(Result with { Shaper = null, BoostLimitMHz = null }, null, "tune-x", 8)));
        Assert.DoesNotContain("Startwert", co);
    }

    [Fact]
    public void Probelauf_Stabilitaetstest_und_Programme_passen_ins_Fenster_und_faerben_Fehler_rot()
    {
        Fits(Ui.StabilityPlanLines(120, StabilityTest.DefaultCycleSeconds, 95, "Zyklus 2, Lastwechsel"));
        Fits(Ui.BurstPlanLines(LoadChangeProfile.StagesForAllCores(240), LoadChangeProfile.StagesForCore(0, 120), 0, 95));
        double?[] clocks = [.. Enumerable.Range(0, 16).Select(c => c == 3 ? (double?)null : 5000 + c)];
        var good = new BurstResult(true, [("Eins", true), ("Zwei", true), ("Drei", true)], clocks, clocks, 80, 95, true, "runs/x");
        Assert.DoesNotContain(Fits(Ui.BurstResultLines(good, 8, "x.txt")), l => l.Any(s => s.Tone == Tone.Bad));
        var bad = good with { Ok = false, Steps = [("Eins", true), ("Zwei", false), ("Drei", null)], CoUnchanged = false };
        Assert.Contains(Fits(Ui.BurstResultLines(bad, 8, "x.txt")), l => l.Any(s => s.Tone == Tone.Bad));

        var tool = new ToolEntry { Name = "y-cruncher", Folder = "y-cruncher", Version = "1", Source = "https://example.org" };
        var ok = new ToolCheck("y-cruncher", 3, [], [], [], []);
        Assert.DoesNotContain(Fits(Ui.ToolLines([(tool, ok)])), l => l.Any(s => s.Tone == Tone.Bad));
        var broken = ok with { Missing = ["a.exe"], Changed = [new string('b', 150)] };
        var lines = Fits(Ui.ToolLines([(tool, broken)]));
        Assert.Contains(lines, l => Line(l).Contains("a.exe") && l.Any(s => s.Tone == Tone.Bad));
    }

    [Fact]
    public void Speicherdialog_legt_eine_Kopie_ab_und_beruehrt_bei_Abbruch_und_Fehler_das_Blatt_im_Laufordner_nicht()
    {
        var dir = Directory.CreateTempSubdirectory("cotuner-blatt-").FullName;
        try
        {
            var own = Path.Combine(dir, "uebertragung-uefi.txt");
            File.WriteAllText(own, "Original");
            var sheet = (Result, dir, (int?)5750);
            var target = Path.Combine(dir, "Kopie mit Umlaut ä.txt");
            string? suggested = null;
            Program.SaveSheetAs(sheet, (_, name) => { suggested = name; return new SaveChoice(target, null); });
            Assert.Equal("CoTuner-Uebertragungsblatt-2000-01-12.txt", suggested);
            Assert.Equal(TransferSheet.Render(Result, 5750, 8), File.ReadAllText(target));
            Assert.Equal(Encoding.UTF8.GetPreamble(), File.ReadAllBytes(target).Take(3));

            var before = Directory.GetFiles(dir).Length;
            Program.SaveSheetAs(sheet, (_, _) => new SaveChoice(null, null));
            Program.SaveSheetAs(sheet, (_, _) => new SaveChoice(null, "Fehler"));
            Program.SaveSheetAs(sheet, (_, _) => new SaveChoice(Path.Combine(dir, "gibt", "es", "nicht.txt"), null)); // wirft nicht
            Assert.Equal(before, Directory.GetFiles(dir).Length);
            Assert.Equal("Original", File.ReadAllText(own));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Datenblock_des_Speicherdialogs_hat_die_von_Windows_erwartete_Groesse()
    {
        Assert.Equal(8, IntPtr.Size);
        Assert.Equal(152, Marshal.SizeOf<SaveDialog.OpenFileName>()); // OPENFILENAMEW auf x64
        if (!OperatingSystem.IsWindows()) Assert.NotNull(SaveDialog.Ask("x", "y").Problem);
    }

    [Fact]
    public void Readme_enthaelt_alle_Seiten_der_Erklaerung_und_die_Version_stimmt_mit_dem_Projekt_ueberein()
    {
        var text = Program.ReadmeText();
        Assert.DoesNotContain("\n", text.Replace("\r\n", ""));
        foreach (var page in Program.ExplanationPages)
        {
            Assert.Contains(Ui.ExplanationTitle(page), text);
            foreach (var l in page.TrimEnd().Split('\n').Skip(1)) Assert.Contains(l.TrimEnd(), text);
        }
        foreach (var expected in new[] { "VOLLLAST", "TEILLAST", "WECHSELNDE LAST", "LEERLAUF", "SVT", "N63", "VT3", "BKT" }) Assert.Contains(expected, text);

        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "CoTuner.slnx"))) root = root.Parent;
        Assert.Contains($"<Version>{Program.Version}</Version>", File.ReadAllText(Path.Combine(root!.FullName, "Directory.Build.props")));
        // Im Paket liegt die Datei neben dem Quelltextordner; dort muss sie genau diesem Stand entsprechen.
        var shipped = Path.Combine(root.FullName, "..", "Readme.txt");
        if (File.Exists(shipped)) Assert.Equal(text, File.ReadAllText(shipped));
    }

    [Fact]
    public void Ueberschriften_benutzen_das_festgelegte_Blau()
    {
        Assert.Equal("\u001b[38;2;58;150;221m", ColorConsole.AccentOn); // #3A96DD
        Assert.Equal(ConsoleColor.DarkCyan, ColorConsole.ColorOf(Tone.Heading));
        Assert.DoesNotContain(Enum.GetValues<Tone>(), t => ColorConsole.ColorOf(t) == ConsoleColor.Cyan);
    }
}
