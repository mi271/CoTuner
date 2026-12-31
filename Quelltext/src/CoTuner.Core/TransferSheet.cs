using System.Globalization;
using System.Text;

namespace CoTuner.Core;

/// <summary>Übersicht aller nicht bestandenen Tests eines Laufs über alle Phasen.</summary>
public static class FailureOverview
{
    public static IReadOnlyList<FailureRecord> Collect(TunerState co, PlatformState? platform)
    {
        // Gespeichert steht der Abschnitt unter seinem früheren Namen; angezeigt wird der heutige.
        var list = co.Failures.Select(f => f.Phase == "Phase 1 (CO)" ? f with { Phase = "CO-Suche" } : f).ToList();
        if (platform is null) return list;
        foreach (var h in platform.History.Where(h => h.Outcome != OutcomeKind.Pass))
        {
            var (phase, test) = h.Kind switch
            {
                PlatformTrialKind.Baseline => ("Phase 2 (Curve Shaper)", "Eingangstest"),
                PlatformTrialKind.Shaper => ("Phase 2 (Curve Shaper)", $"Taktbereich {(h.Region is { } r && r < ZenReadout.Tiers.Length ? ZenReadout.Tiers[r] : h.Region?.ToString(CultureInfo.InvariantCulture))}"),
                PlatformTrialKind.Boost => (platform.Procedure == 2 ? "Folgeschritt Taktgrenze" : "Phase 3 (Taktgrenze)", $"Taktgrenze {h.BoostLimitMHz} MHz"),
                PlatformTrialKind.Lift => ("Phase 2 (Curve Shaper)", "Anhebung für gebremste Kerne"),
                PlatformTrialKind.Stabilize => ("Endprüfung", "Endprüfung, bei Bedarf Stabilisieren"),
                PlatformTrialKind.Trim => ("Endprüfung", "Maximum 1 Punkt tiefer"),
                PlatformTrialKind.Deepen => ("Folgeschritt CO tiefer", "Endprüfung mit tieferem CO"),
                _ when platform.Procedure == 2 => ("Folgeschritt Taktgrenze", "Endprüfung"),
                _ => ("Schlussprüfung", "Schlussprüfung"),
            };
            list.Add(new FailureRecord(phase, h.Trial, test, h.Outcome, h.Co, h.Shaper, h.BoostLimitMHz, h.SuspectCores, h.Detail, h.Decision));
        }
        return list;
    }

    public static string Render(TunerState co, PlatformState? platform)
    {
        var all = Collect(co, platform);
        var sb = new StringBuilder();
        sb.AppendLine("Fehlerübersicht (jeder Test, der nicht bestanden wurde)");
        if (all.Count == 0)
        {
            sb.AppendLine("  Kein Test ist fehlgeschlagen.");
            return sb.ToString();
        }
        foreach (var f in all)
        {
            sb.AppendLine($"  Test {f.Trial}, {f.Phase}, {f.Test}: {Describe(f.Outcome)}");
            sb.AppendLine($"    CO je Kern:   {string.Join(",", f.Co)}");
            if (f.Shaper is not null) sb.AppendLine($"    Curve Shaper: {string.Join(",", f.Shaper)}   Taktgrenze: {f.BoostLimitMHz} MHz");
            sb.AppendLine("    Kern:         " + (f.SuspectCores is { Length: > 0 } c
                ? $"Der fehlgeschlagene Lastprozess rechnete auf Kern {string.Join(", ", c)}."
                : "nicht zuordenbar (Fehler unter Volllast, Einfrieren, Hänger oder Absturz nennen keinen Kern)."));
            if (!string.IsNullOrWhiteSpace(f.Detail)) sb.AppendLine($"    Meldung:      {f.Detail}");
            sb.AppendLine($"    Folge:        {f.Consequence}");
        }
        return sb.ToString();
    }

    private static string Describe(OutcomeKind kind) => kind switch
    {
        OutcomeKind.ComputeError => "Rechenfehler im Lasttest",
        OutcomeKind.WheaError => "WHEA-Hardwarefehler",
        OutcomeKind.ProcessCrash => "Lasttest abgestürzt",
        OutcomeKind.Hang => "Lasttest reagierte nicht mehr",
        OutcomeKind.SystemCrash => "Einfrieren oder Neustart des Rechners (beim Fortsetzen festgestellt)",
        OutcomeKind.ThermalAbort => "Abbruch (Temperaturgrenze oder Benutzer), kein Stabilitätsergebnis",
        _ => "Fehler des Testwerkzeugs, kein Stabilitätsergebnis",
    };
}

/// <summary>
/// Blatt zum Übertragen ins UEFI: genau ein Wertesatz. Als Ergebnis erscheint es nur, wenn die letzte Prüfung des
/// Laufs bestanden ist; sonst ist es deutlich als unvollständig gekennzeichnet.
/// </summary>
/// <summary>Ergebnis eines vollständig bestandenen Suchlaufs; Vergleichsgrundlage für den reinen Stabilitätstest.</summary>
public sealed record TuneResult(DateTime FinishedUtc, string Version, int[] Co, int[] CoReserve, int[]? Shaper, int? BoostLimitMHz);

public static class TransferSheet
{
    /// <summary>Der Wertesatz des Blatts als Daten; null, solange die letzte Prüfung des Laufs nicht bestanden ist.</summary>
    public static TuneResult? Result(TunerConfig cfg, TunerState co, PlatformState? platform, bool platformPlanned, string version, DateTime nowUtc)
    {
        var complete = platformPlanned ? platform?.Phase == PlatformPhase.Done : co.Phase == Phase.Done && co.FinalOffsets is not null;
        var values = platform?.Phase == PlatformPhase.Done ? platform.Co : co.FinalOffsets;
        if (!complete || values is null) return null;
        return new TuneResult(nowUtc, version, values, values.Select(v => Math.Min(v + cfg.RecommendedMargin, cfg.ReferenceOffset)).ToArray(),
            platform?.Phase == PlatformPhase.Done ? platform.Shaper : null, platform?.Phase == PlatformPhase.Done ? platform.BoostLimitMHz : null);
    }

    /// <param name="platform">null, wenn der Lauf nur die CO-Suche umfasst.</param>
    public static string Render(TunerConfig cfg, TunerState co, PlatformState? platform, bool platformPlanned, string version, DateTime nowLocal)
    {
        var inv = CultureInfo.InvariantCulture;
        var complete = platformPlanned ? platform?.Phase == PlatformPhase.Done : co.Phase == Phase.Done && co.FinalOffsets is not null;
        var values = platform?.Phase == PlatformPhase.Done ? platform.Co : co.FinalOffsets;
        var sb = new StringBuilder();
        var line = new string('=', SheetWidth);
        sb.AppendLine(line);
        sb.AppendLine(complete ? "CoTuner: Werte zum Übertragen ins UEFI" : "CoTuner: UNVOLLSTÄNDIG - NICHT INS UEFI ÜBERTRAGEN");
        sb.AppendLine(line);
        sb.AppendLine($"Erstellt: {nowLocal.ToString("dd.MM.yyyy HH:mm", inv)}, CoTuner {version}");
        if (!complete)
        {
            sb.AppendLine();
            sb.AppendLine("Der Lauf ist nicht mit bestandener Endprüfung beendet. Es gibt deshalb keinen Wertesatz zum Übertragen.");
            if ((co.PausedDetail ?? platform?.PausedDetail) is { } paused)
                sb.AppendLine("Der Lauf wurde ohne Stabilitätsergebnis unterbrochen und kann fortgesetzt werden: " + paused);
            sb.AppendLine("Stand: " + (co.Phase != Phase.Done ? $"CO-Suche {co.Phase}{(co.HaltDetail is null ? "" : ": " + co.HaltDetail)}"
                : platform is null ? "CO-Suche abgeschlossen, Endprüfung nicht begonnen"
                : $"Endprüfung und Stabilisieren {platform.Phase}{(platform.HaltDetail is null ? "" : ": " + platform.HaltDetail)}"));
            if (co.FinalOffsets is not null && platformPlanned)
            {
                sb.AppendLine();
                sb.AppendLine("Zwischenstand, nur zur Information: Ergebnis der CO-Suche, als Ganzes noch NICHT 60 Minuten geprüft:");
                sb.AppendLine("  " + string.Join(",", co.FinalOffsets.Select(Signed)));
            }
            sb.AppendLine();
            sb.AppendLine("Fortsetzen: Menüpunkt 3 (oder der Befehl: tune --resume letzter --start ja)");
            return sb.ToString();
        }

        var margin = values!.Select(v => Math.Min(v + cfg.RecommendedMargin, cfg.ReferenceOffset)).ToArray();
        AppendValues(sb, new TuneResult(nowLocal, version, values!, margin, platform?.Shaper, platform?.BoostLimitMHz), platform?.BoostStartMHz, cfg.CoresPerCcd);
        return sb.ToString();
    }

    private const int SheetWidth = 78;

    /// <summary>
    /// Das Blatt eines abgeschlossenen Laufs allein aus seinem Ergebnis (ergebnis.json), für das Speichern an einem gewählten
    /// Ort. So trägt auch ein Lauf einer früheren Version das jetzige Layout, und ein später begonnener, noch offener
    /// Folgeschritt macht das bestandene Ergebnis nicht unsichtbar.
    /// </summary>
    public static string Render(TuneResult result, int? boostStartMHz, int coresPerCcd)
    {
        var sb = new StringBuilder();
        var line = new string('=', SheetWidth);
        sb.AppendLine(line);
        sb.AppendLine("CoTuner: Werte zum Übertragen ins UEFI");
        sb.AppendLine(line);
        sb.AppendLine($"Erstellt: {result.FinishedUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture)}, CoTuner {result.Version}");
        AppendValues(sb, result, boostStartMHz, coresPerCcd);
        return sb.ToString();
    }

    private static void Heading(StringBuilder sb, string text)
    {
        sb.AppendLine();
        sb.AppendLine(new string('-', SheetWidth));
        sb.AppendLine(" " + text);
        sb.AppendLine(new string('-', SheetWidth));
        sb.AppendLine();
    }

    /// <summary>Werte und Hinweise. Je Kern eine Zeile mit Kästchen zum Abhaken, weil im UEFI jeder Kern einzeln eingetragen wird.</summary>
    private static void AppendValues(StringBuilder sb, TuneResult r, int? boostStartMHz, int coresPerCcd)
    {
        var inv = CultureInfo.InvariantCulture;
        sb.AppendLine("Status:   Endprüfung bestanden.");
        sb.AppendLine();
        sb.AppendLine("  Satz A = getestet. Alle Werte von Satz A liefen gemeinsam und gehören zusammen.");
        sb.AppendLine("  Satz B = Reserve, rechnerisch, als Ganzes NICHT getestet. Nur die CO-Werte");
        sb.AppendLine("           unterscheiden sich; Curve Shaper und Taktgrenze sind wie bei Satz A.");
        sb.AppendLine("  Entweder Satz A oder Satz B eintragen, nicht mischen.");

        Heading(sb, "1. CURVE OPTIMIZER   (je Kern; negativ = weniger Spannung)");
        var ccds = (r.Co.Length + coresPerCcd - 1) / coresPerCcd;
        for (var left = 0; left < ccds; left += 2)
        {
            var pair = Enumerable.Range(left, Math.Min(2, ccds - left)).ToArray();
            if (left > 0) sb.AppendLine();
            sb.AppendLine(string.Join("     ", pair.Select(c => $"  CCD{c}".PadRight(12) + "Satz A   Satz B      ")).TrimEnd());
            for (var i = 0; i < coresPerCcd; i++)
                sb.AppendLine(string.Join("     ", pair.Select(c => c * coresPerCcd + i).Where(k => k < r.Co.Length)
                    .Select(k => $"  Kern {k,2}".PadRight(12) + $"{Signed(r.Co[k]),6}   {Signed(r.CoReserve[k]),6}   [ ]")));
        }

        if (r.Shaper is { } shaper && r.BoostLimitMHz is { } boost)
        {
            Heading(sb, "2. CURVE SHAPER   (je Taktbereich und Temperaturstufe)");
            sb.AppendLine("  Taktbereich   niedrige Temp.   mittlere Temp.   hohe Temp.");
            for (var i = 0; i < shaper.Length; i++)
            {
                var v = Signed(shaper[i]);
                sb.AppendLine($"  {(i < ZenReadout.Tiers.Length ? ZenReadout.Tiers[i] : i.ToString(inv)),-12}{v,12}{v,17}{v,15}        [ ]");
            }
            sb.AppendLine();
            sb.AppendLine("  Je Taktbereich gilt derselbe Wert für alle drei Temperaturstufen.");
            Heading(sb, "3. TAKTGRENZE   (Boost Override)");
            if (boostStartMHz is { } start)
            {
                sb.AppendLine($"  Anhebung gegenüber dem Startwert: {Signed(boost - start)} MHz        [ ]");
                sb.AppendLine($"  (Startwert {start} MHz, Ergebnis {boost} MHz)");
            }
            else sb.AppendLine($"  Ergebnis: {boost} MHz        [ ]");
        }
        else
        {
            Heading(sb, "2. CURVE SHAPER   3. TAKTGRENZE");
            sb.AppendLine("  In diesem Lauf nicht verändert: im UEFI so lassen, wie sie beim Lauf standen.");
            sb.AppendLine("  Ein Lauf nur mit der CO-Suche enthält keine Leerlaufphase; der Leerlauf ist mit");
            sb.AppendLine("  diesen Werten nicht geprüft.");
        }

        Heading(sb, "HINWEISE");
        foreach (var note in Notes.Select(n => n.Replace(CcdNote, CcdText(r.Co.Length, coresPerCcd))))
        {
            var first = true;
            foreach (var part in Wrap(note, SheetWidth - 4)) { sb.AppendLine((first ? "  - " : "    ") + part); first = false; }
        }
    }

    private static readonly string[] Notes =
    [
        "Im UEFI sind Vorzeichen und Betrag meist getrennt: -24 bedeutet Vorzeichen \"Negative\" und Betrag 24, +2 bedeutet \"Positive\" und Betrag 2.",
        "Übliche Bezeichnungen bei AMD: \"Curve Optimizer\" (je Kern), \"Curve Shaper\" und \"Max CPU Boost Clock Override\". Namen und Menüpfade deines Mainboards kennt das Programm nicht.",
        CcdNote + " Nicht geprüft ist, ob das UEFI die Kerne ebenso zählt.",
        "Curve Shaper und Taktgrenze nur zusammen mit den CO-Werten eintragen.",
        "Positive Werte im Curve Shaper geben einem Taktbereich Spannung zurück: Minimum und Niedrig nach einem Einfrieren im Leerlauf, Maximum nach einem Absturz unter wechselnder Last. Dass die fünf Taktbereiche den UEFI-Feldern Min, Low, Med, High und Max entsprechen, ist nur aus einer Quelle belegt.",
        "Nicht belegt ist, dass im UEFI eingetragene Werte genau so wirken wie die im laufenden Windows gesetzten. Deshalb nach dem Eintragen den Stabilitätstest starten (Menüpunkt 5). Menüpunkt 6 vergleicht die aktiven Werte mit diesem Blatt.",
        "Bestanden heißt: in diesem Lauf kein Fehler. Das beweist keine dauerhafte Stabilität. Treten später Fehler auf oder friert der Rechner ein, auf Satz B wechseln.",
        "Die Werte gelten für dieses System in diesem Zustand (Kühlung, UEFI-Version, Leistungsgrenzen, RAM).",
    ];

    private const string CcdNote = "{CCD}";

    /// <summary>"Kern 0 bis 7 = CCD0, Kern 8 bis 15 = CCD1, gezählt wie in Windows." Bei einem CCD nur der Bereich der Kerne.</summary>
    internal static string CcdText(int coreCount, int coresPerCcd)
    {
        if (coresPerCcd < 1 || coreCount <= coresPerCcd) return $"Kern 0 bis {Math.Max(0, coreCount - 1)} liegen in einem CCD, gezählt wie in Windows.";
        return string.Join(", ", Enumerable.Range(0, (coreCount + coresPerCcd - 1) / coresPerCcd).Select(ccd => $"Kern {ccd * coresPerCcd} bis {Math.Min(coreCount, (ccd + 1) * coresPerCcd) - 1} = CCD{ccd}")) + ", gezählt wie in Windows.";
    }

    private static IEnumerable<string> Wrap(string text, int width)
    {
        var line = new StringBuilder();
        foreach (var word in text.Split(' '))
        {
            if (line.Length > 0 && line.Length + 1 + word.Length > width) { yield return line.ToString(); line.Clear(); }
            if (line.Length > 0) line.Append(' ');
            line.Append(word);
        }
        yield return line.ToString();
    }

    private static string Signed(int v) => v.ToString("+0;-0;0", CultureInfo.InvariantCulture);
}
