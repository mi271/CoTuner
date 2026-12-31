using System.Globalization;
using System.Text;

namespace CoTuner.Core;

public static class Report
{
    public static string Text(TunerConfig cfg, TunerState s, string banner)
    {
        var sb = new StringBuilder();
        sb.AppendLine(banner);
        sb.AppendLine();
        sb.AppendLine($"Status:            {s.Phase}" + (s.Phase == Phase.Halted ? $" ({s.HaltReason})" : ""));
        if (s.HaltDetail is not null) sb.AppendLine($"Detail:            {s.HaltDetail}");
        if (s.PausedDetail is not null) sb.AppendLine($"Unterbrochen:      ohne Stabilitätsergebnis, fortsetzbar ({s.PausedDetail})");
        sb.AppendLine($"Startwert:         {cfg.DescribeStart()} (sicherer Rückfallwert {cfg.ReferenceOffset})");
        sb.AppendLine(cfg.Mode == SearchMode.Descent
            ? $"Verfahren:         gemeinsamer Abstieg in Schritten von {cfg.CoarseStep}, Untergrenze {cfg.FloorOffset}, {s.Round} Runden"
            : $"Feinsuche:         {cfg.FineStrategy}");
        if (s.RoundPerformance.Count > 0)
        {
            sb.AppendLine("Leistung je Runde: " + string.Join(" ", s.RoundPerformance.Select(v => v.ToString("F0", CultureInfo.InvariantCulture))) + " MHz (mittlerer effektiver Takt aller Kerne unter Volllast)");
        }
        if (s.StoppedForNoGain)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Abstieg beendet:   Kerne mit dem Vermerk \"kein Taktgewinn mehr\": Ihr Takt bei geringer Last lag in den letzten {cfg.GainWindow} Runden weniger als {cfg.MinGainMHz:0.#} MHz über dem besten Wert davor."));
        foreach (var c in s.Cores.Where(c => c.LightClock.Count > 0))
            sb.AppendLine($"Takt Kern {c.Core,2} bei geringer Last je Runde: " + string.Join(" ", c.LightClock.Select(v => v.ToString("F0", CultureInfo.InvariantCulture))) + " MHz");
        sb.AppendLine($"Tests:             {s.TrialsRun}");
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Testzeit:          {s.ElapsedMinutes / 60:F1} h"));
        sb.AppendLine($"Systemabstürze:    {s.SystemCrashes}");
        sb.AppendLine($"Budget erschöpft:  {(s.BudgetExhausted ? "ja" : "nein")}");
        if (s.EarlyFinishNote is not null) sb.AppendLine(s.EarlyFinishNote);
        sb.AppendLine();
        sb.AppendLine("Kern  Status        Suchergebnis  Endwert  Fehlgeschlagen");
        foreach (var c in s.Cores)
        {
            var final = s.FinalOffsets is null ? "-" : s.FinalOffsets[c.Core].ToString(CultureInfo.InvariantCulture);
            sb.AppendLine($"{c.Core,4}  {c.Status,-12}  {c.Current,12}  {final,7}  " +
                          (c.Failed.Count == 0 ? "-" : string.Join(" ", c.Failed)) +
                          (c.StatusReason is null ? "" : $"   [{c.StatusReason}]"));
        }
        sb.AppendLine();
        if (s.FinalOffsets is not null && cfg.Mode == SearchMode.Descent && cfg.SkipFinalValidation)
        {
            // Mit Endprüfung im folgenden Teil: Dieser Stand ist deren Ausgangspunkt, kein geprüftes Ergebnis.
            sb.AppendLine((s.TakeoverNote is null ? "Ergebnis der CO-Suche" : "Übernommener Stand") + ", Ausgangspunkt der Endprüfung, als Ganzes hier noch nicht lange geprüft, Kern 0 bis " + (cfg.CoreCount - 1) + ":");
            sb.AppendLine(string.Join(",", s.FinalOffsets));
            if (s.TakeoverNote is not null) sb.AppendLine(s.TakeoverNote);
            sb.AppendLine("Das Ergebnis des Laufs steht im Abschnitt zur Endprüfung und auf dem Übertragungsblatt.");
        }
        else if (s.FinalOffsets is not null && cfg.Mode == SearchMode.Descent)
        {
            sb.AppendLine("Tiefste Werte, die Abstieg und Endprüfung bestanden haben, Kern 0 bis " + (cfg.CoreCount - 1) + ":");
            sb.AppendLine(string.Join(",", s.FinalOffsets));
            sb.AppendLine($"Mit Reserve von {cfg.RecommendedMargin} Punkten Richtung 0 (rechnerisch, nicht eigens getestet):");
            sb.AppendLine(string.Join(",", s.FinalOffsets.Select(v => Math.Min(v + cfg.RecommendedMargin, cfg.ReferenceOffset))));
            if (s.Cores.Any(c => c.Status == CoreStatus.FloorReached))
                sb.AppendLine("Kerne mit Status FloorReached haben die Untergrenze ohne Fehler erreicht; ihre tatsächliche Grenze liegt tiefer oder ist unbekannt.");
            sb.AppendLine("Bestanden heisst: in diesem Lauf kein Fehler. Das ist kein Nachweis dauerhafter Stabilität, vor allem nicht im Leerlauf.");
        }
        else if (s.FinalOffsets is not null)
        {
            sb.AppendLine("Endvektor (inklusive Reserve), Kern 0 bis " + (cfg.CoreCount - 1) + ":");
            sb.AppendLine(string.Join(",", s.FinalOffsets));
            sb.AppendLine("Vorläufiges Screening-Ergebnis. Kein Stabilitätsnachweis.");
        }
        else sb.AppendLine("Kein Endvektor: Es wird keine Empfehlung ausgegeben.");
        return sb.ToString();
    }

    public static string Csv(TunerState s)
    {
        var sb = new StringBuilder("core,status,search_result,final,failures,failed_values,passed_values\n");
        foreach (var c in s.Cores)
            sb.Append(CultureInfo.InvariantCulture,
                $"{c.Core},{c.Status},{c.Current},{(s.FinalOffsets is null ? "" : s.FinalOffsets[c.Core])},{c.Failures},{string.Join(' ', c.Failed)},{string.Join(' ', c.Passed)}\n");
        return sb.ToString();
    }
}
