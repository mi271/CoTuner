using System.Globalization;
using System.Text;

namespace CoTuner.Core;

/// <summary>Übersicht aller nicht bestandenen Tests eines Laufs über alle Phasen.</summary>
public static class FailureOverview
{
    public static IReadOnlyList<FailureRecord> Collect(TunerState co, PlatformState? platform)
    {
        var list = new List<FailureRecord>(co.Failures);
        if (platform is null) return list;
        foreach (var h in platform.History.Where(h => h.Outcome != OutcomeKind.Pass))
        {
            var (phase, test) = h.Kind switch
            {
                PlatformTrialKind.Baseline => ("Phase 2 (Curve Shaper)", "Eingangstest"),
                PlatformTrialKind.Shaper => ("Phase 2 (Curve Shaper)", $"Taktbereich {(h.Region is { } r && r < ZenReadout.Tiers.Length ? ZenReadout.Tiers[r] : h.Region?.ToString(CultureInfo.InvariantCulture))}"),
                PlatformTrialKind.Boost => ("Phase 3 (Taktgrenze)", $"Taktgrenze {h.BoostLimitMHz} MHz"),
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
        var line = new string('=', 78);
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
            sb.AppendLine("Fortsetzen: tune --resume letzter --start ja");
            return sb.ToString();
        }

        sb.AppendLine("Status:   Endprüfung bestanden. Alle Werte unten wurden GEMEINSAM getestet und gehören zusammen.");
        sb.AppendLine();
        sb.AppendLine("A. GEMESSEN: dieser Wertesatz hat die Endprüfung bestanden");
        sb.AppendLine(new string('-', 78));
        sb.AppendLine();
        sb.AppendLine("1. Curve Optimizer je Kern (negativ = weniger Spannung)");
        AppendCores(sb, cfg, values!);
        sb.AppendLine();
        if (platform is not null)
        {
            sb.AppendLine("2. Curve Shaper (je Taktbereich und Temperaturstufe)");
            sb.AppendLine("     Taktbereich   niedrige Temp.  mittlere Temp.  hohe Temp.");
            for (var r = 0; r < platform.Shaper.Length; r++)
            {
                var v = Signed(platform.Shaper[r]);
                sb.AppendLine($"     {(r < ZenReadout.Tiers.Length ? ZenReadout.Tiers[r] : r.ToString(inv)),-12} {v,15} {v,15} {v,11}");
            }
            sb.AppendLine("   Der Lauf setzt je Taktbereich denselben Wert für alle drei Temperaturstufen.");
            sb.AppendLine();
            var raise = platform.BoostLimitMHz - platform.BoostStartMHz;
            sb.AppendLine("3. Taktgrenze (Boost Override)");
            sb.AppendLine($"     Anhebung gegenüber dem Startwert: {Signed(raise)} MHz   (Startwert {platform.BoostStartMHz} MHz, Ergebnis {platform.BoostLimitMHz} MHz)");
            sb.AppendLine();
        }
        else
        {
            sb.AppendLine("2. Curve Shaper und 3. Taktgrenze: in diesem Lauf nicht verändert, im UEFI so lassen, wie sie beim Lauf standen.");
            sb.AppendLine("   Ein Lauf nur mit der CO-Suche enthält keine Leerlaufphase; der Leerlauf ist mit diesen Werten nicht geprüft.");
            sb.AppendLine();
        }

        sb.AppendLine($"B. RESERVE: rechnerischer Vorschlag, als Ganzes NICHT getestet");
        sb.AppendLine(new string('-', 78));
        sb.AppendLine($"Wie A, aber jeder CO-Wert um {cfg.RecommendedMargin} Punkte Richtung 0. Curve Shaper und Taktgrenze wie in A.");
        sb.AppendLine("Mehr Spannung als im getesteten Satz; ein eigener Test dieses Satzes hat nicht stattgefunden.");
        sb.AppendLine();
        AppendCores(sb, cfg, values!.Select(v => Math.Min(v + cfg.RecommendedMargin, cfg.ReferenceOffset)).ToArray());
        sb.AppendLine();
        sb.AppendLine("C. HINWEISE");
        sb.AppendLine(new string('-', 78));
        sb.AppendLine("- Entweder Satz A oder Satz B übertragen, nicht mischen. Curve Shaper und Taktgrenze nur zusammen mit den CO-Werten.");
        sb.AppendLine("- Bezeichnungen im UEFI: Bei AMD heissen die Einstellungen üblicherweise \"Curve Optimizer\" (je Kern, Vorzeichen");
        sb.AppendLine("  und Betrag getrennt), \"Curve Shaper\" und \"Max CPU Boost Clock Override\". Auf diesem Mainboard und dieser");
        sb.AppendLine("  UEFI-Version sind Namen und Menüpfade NICHT geprüft.");
        sb.AppendLine("- Nicht belegt: dass die im UEFI gesetzten Werte genau so wirken wie die im laufenden Windows gesetzten,");
        sb.AppendLine("  und welche Temperaturstufe im UEFI welchem Feld entspricht (hier ohne Belang, da alle drei gleich sind).");
        sb.AppendLine("- Kernzählung: Kern 0 bis 7 = CCD0, Kern 8 bis 15 = CCD1, wie in Windows und in der Kernzuordnungsprüfung des Laufs.");
        sb.AppendLine("- Bestanden heisst: in diesem Lauf kein Fehler. Das ist kein Nachweis dauerhafter Stabilität. Nach dem Übertragen");
        sb.AppendLine("  das System im Alltag beobachten; bei Einfrieren im Leerlauf zuerst auf Satz B gehen.");
        sb.AppendLine("- Positive Werte im Curve Shaper geben einem Taktbereich Spannung zurück: Minimum und Niedrig nach einem Einfrieren");
        sb.AppendLine("  im Leerlauf, Maximum nach einem Absturz unter wechselnder Last. Im UEFI mit Vorzeichen \"+\" (Positive) eintragen.");
        sb.AppendLine("  Ob Bereich 0 bis 4 des Programms den UEFI-Feldern Min bis Max entspricht, ist nur aus einer Quelle belegt.");
        sb.AppendLine("- Nach dem Übertragen: den reinen Stabilitätstest starten (Menüpunkt Stabilitätstest oder \"stability-test\").");
        sb.AppendLine("  Er vergleicht die aktiven Werte mit diesem Blatt und ändert nichts.");
        sb.AppendLine("- Die Werte gelten für dieses System in diesem Zustand (Kühlung, UEFI-Version, Leistungsgrenzen).");
        return sb.ToString();
    }

    private static void AppendCores(StringBuilder sb, TunerConfig cfg, int[] values)
    {
        for (var ccd = 0; ccd * cfg.CoresPerCcd < values.Length; ccd++)
        {
            var cores = Enumerable.Range(ccd * cfg.CoresPerCcd, Math.Min(cfg.CoresPerCcd, values.Length - ccd * cfg.CoresPerCcd)).ToArray();
            sb.AppendLine($"     CCD{ccd}   " + string.Join(" ", cores.Select(c => $"Kern {c,2}".PadLeft(8))));
            sb.AppendLine("            " + string.Join(" ", cores.Select(c => Signed(values[c]).PadLeft(8))));
        }
    }

    private static string Signed(int v) => v.ToString("+0;-0;0", CultureInfo.InvariantCulture);
}
