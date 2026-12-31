using System.Globalization;
using System.Text;
using System.Text.Json;
using CoTuner.Core;

namespace CoTuner.Preflight;

/// <summary>Was vor dem Stabilitätstest auf der CPU gelesen wurde. Taktgrenze und Curve Shaper können fehlen (nicht lesbar).</summary>
public sealed record ActiveValues(int[] Co, int? BoostLimitMHz, int[]? Shaper, string? PlatformNote);

/// <summary>
/// Reiner Stabilitätstest für Werte, die im UEFI eingetragen sind. Diese Klasse hat keinen Zugang zu einem Weg, der
/// Werte auf die CPU bringt: Sie erhält nur eine Funktion zum Lesen und den Lasttest. Sie liest die aktiven
/// Werte, vergleicht sie mit dem letzten vollständigen Suchergebnis und prüft dann in Zyklen aus Volllast,
/// Lastwechsel (schwere und leichte Last) und Leerlauf. Beginn und Ende jedes Teils stehen vor bzw. nach dem Teil auf
/// dem Datenträger, damit nach einem Einfrieren feststeht, in welchem Teil der Rechner stehen blieb.
/// </summary>
public sealed class StabilityTest(string directory, Func<ActiveValues> readActive, MonitoredLoad load, TextWriter output,
    int coreCount = 16, int coresPerCcd = 8, Func<DateTime>? utcNow = null, IRunView? view = null)
{
    public const int DefaultCycleSeconds = 1200;
    public const string JournalName = "stabilitaet-journal.txt";
    private readonly Func<DateTime> _now = utcNow ?? (() => DateTime.UtcNow);

    public string JournalPath => Path.Combine(directory, JournalName);

    /// <summary>Sekunden je Zyklus: Volllast, Lastwechsel, Leerlauf.</summary>
    public static (int Steady, int Change, int Idle) CycleParts(int cycleSeconds) =>
        (cycleSeconds * 3 / 10, cycleSeconds * 4 / 10, cycleSeconds - cycleSeconds * 3 / 10 - cycleSeconds * 4 / 10);

    public static string Plan(double minutes, int cycleSeconds = 1200, int coreCount = 16, int coresPerCcd = 8)
    {
        var (steady, change, idle) = CycleParts(cycleSeconds);
        var stair = LoadChangeProfile.StairText(coreCount, coresPerCcd);
        return string.Create(CultureInfo.InvariantCulture, $"""
              Reiner Stabilitätstest: liest die aktiven Werte und belastet den Rechner. Es wird NICHTS auf die CPU geschrieben,
              weder vor dem Test noch am Ende noch bei einem Abbruch.
              1. Lesen: CO je Kern, Taktgrenze, Curve Shaper. Vergleich mit dem letzten vollständigen Suchergebnis
                 (Satz A gemessen, Satz B Reserve); Abweichungen werden angezeigt. Ohne Suchergebnis wird trotzdem geprüft.
              2. Zyklen von {cycleSeconds / 60} min, bis {minutes:0.#} min erreicht sind. Je Zyklus:
                   {steady,4} s Volllast auf allen Kernen (schwere Last)
                   {change,4} s Lastwechsel: Kernpaare unter schwerer Last, Kernpaare unter leichter Last (hoher Takt),
                          Treppe {stair} Kerne und zurück, Sprünge zwischen Leerlauf, Teillast und Volllast
                   {idle,4} s Leerlauf mit kurzem Aufwecken eines Kerns alle 15 s
              3. Beim ersten Fehler endet der Test mit Zyklus, Testteil, Lastart, Fehlerart und, wenn zuordenbar, Kern.
              Temperaturgrenze und WHEA-Überwachung wie im Suchlauf. Ein Temperaturabbruch ist kein Stabilitätsfehler.
              Ein Einfrieren kann das Programm nicht selbst melden: Beim nächsten Start zeigt es an, in welchem Zyklus und
              Testteil der letzte Stabilitätstest ohne Abschluss endete.

            """);
    }

    /// <summary>Vergleich der aktiven Werte mit einem Suchergebnis; liefert die Zeilen für die Ausgabe.</summary>
    public static IReadOnlyList<string> Compare(ActiveValues active, TuneResult? result, string? resultSource)
    {
        var lines = new List<string>();
        if (result is null)
        {
            lines.Add("Vergleich: Es liegt kein vollständiges Suchergebnis vor (runs\\tune-*\\ergebnis.json). Geprüft wird, was aktiv ist.");
            return lines;
        }
        lines.Add($"Vergleich mit dem Suchergebnis aus {resultSource}:");
        string Diff(int[] expected) => string.Join(", ", Enumerable.Range(0, Math.Min(expected.Length, active.Co.Length))
            .Where(i => expected[i] != active.Co[i]).Select(i => $"Kern {i}: aktiv {active.Co[i]}, Blatt {expected[i]}"));
        var (a, b) = (Diff(result.Co), Diff(result.CoReserve));
        if (active.Co.Length != result.Co.Length) lines.Add("  CO: Kernzahl passt nicht zum Suchergebnis.");
        else if (a.Length == 0) lines.Add("  CO: entspricht Satz A (gemessen).");
        else if (b.Length == 0) lines.Add("  CO: entspricht Satz B (Reserve).");
        else
        {
            lines.Add("  CO: entspricht WEDER Satz A NOCH Satz B.");
            lines.Add("    Abweichung von Satz A: " + a);
            lines.Add("    Abweichung von Satz B: " + b);
        }
        if (result.Shaper is null || result.BoostLimitMHz is null) lines.Add("  Curve Shaper und Taktgrenze: im Suchlauf nicht verändert, kein Vergleichswert.");
        else if (active.Shaper is null || active.BoostLimitMHz is null) lines.Add("  Curve Shaper und Taktgrenze: nicht lesbar, kein Vergleich möglich (" + active.PlatformNote + ").");
        else
        {
            lines.Add(active.Shaper.SequenceEqual(result.Shaper) ? "  Curve Shaper: entspricht dem Blatt."
                : $"  Curve Shaper: WEICHT AB. Aktiv [{string.Join(" ", active.Shaper)}], Blatt [{string.Join(" ", result.Shaper)}].");
            lines.Add(active.BoostLimitMHz == result.BoostLimitMHz ? "  Taktgrenze: entspricht dem Blatt."
                : $"  Taktgrenze: WEICHT AB. Aktiv {active.BoostLimitMHz} MHz, Blatt {result.BoostLimitMHz} MHz.");
        }
        if (active.Co.All(v => v == 0) && result.Co.Any(v => v != 0))
            lines.Add("  Hinweis: Alle CO-Werte stehen auf 0. Die Werte des Blatts sind offenbar nicht im UEFI eingetragen oder nicht aktiv.");
        return lines;
    }

    /// <summary>Jüngstes vollständiges Suchergebnis unter runs.</summary>
    public static (TuneResult? Result, string? Source) LatestResult(string runsDirectory)
    {
        if (!Directory.Exists(runsDirectory)) return (null, null);
        foreach (var dir in Directory.GetDirectories(runsDirectory, "tune-*").OrderByDescending(d => d, StringComparer.Ordinal))
        {
            var file = Path.Combine(dir, SearchRun.ResultFileName);
            if (!File.Exists(file)) continue;
            try
            {
                if (JsonSerializer.Deserialize<TuneResult>(File.ReadAllText(file), Json.Options) is { } r) return (r, Path.GetFileName(dir));
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { /* unlesbares Ergebnis zählt nicht */ }
        }
        return (null, null);
    }

    /// <summary>Sucht den jüngsten Stabilitätstest, dessen Journal einen begonnenen Teil ohne Ende und ohne Abschluss zeigt.</summary>
    public static string? UnfinishedNote(string runsDirectory)
    {
        if (!Directory.Exists(runsDirectory)) return null;
        var last = Directory.GetDirectories(runsDirectory, "stability-test-*").OrderByDescending(d => d, StringComparer.Ordinal)
            .FirstOrDefault(d => File.Exists(Path.Combine(d, JournalName)));
        if (last is null) return null;
        string[] lines;
        try { lines = File.ReadAllLines(Path.Combine(last, JournalName)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        if (lines.Any(l => l.StartsWith("ABSCHLUSS", StringComparison.Ordinal))) return null;
        var open = lines.LastOrDefault(l => l.StartsWith("BEGINN", StringComparison.Ordinal));
        var lastLine = lines.LastOrDefault(l => l.Length > 0);
        if (open is null) return null;
        return $"Der letzte Stabilitätstest ({Path.GetFileName(last)}) endete OHNE Abschluss. " +
               (lastLine == open ? $"Zuletzt begonnen und nicht beendet: {open["BEGINN ".Length..]}. Das spricht für ein Einfrieren oder einen Neustart in diesem Testteil."
                   : $"Letzter Eintrag: {lastLine}. Der Rechner blieb zwischen zwei Testteilen stehen oder das Fenster wurde geschlossen.");
    }

    private void Journal(string line)
    {
        using var fs = new FileStream(JournalPath, FileMode.Append, FileAccess.Write, FileShare.Read);
        fs.Write(Encoding.UTF8.GetBytes(line + Environment.NewLine));
        fs.Flush(flushToDisk: true);
    }

    /// <returns>true, wenn alle Zyklen bestanden sind und die aktiven Werte am Ende dieselben sind wie am Anfang.</returns>
    public bool Execute(double minutes, TuneResult? result, string? resultSource, int cycleSeconds = 1200)
    {
        var inv = CultureInfo.InvariantCulture;
        Directory.CreateDirectory(directory);
        var before = readActive();
        output.WriteLine("Aktive Werte (nur gelesen):");
        output.WriteLine("  CO je Kern:   " + string.Join(",", before.Co));
        output.WriteLine(before.Shaper is null || before.BoostLimitMHz is null
            ? "  Taktgrenze und Curve Shaper: nicht lesbar (" + before.PlatformNote + ")"
            : $"  Taktgrenze:   {before.BoostLimitMHz} MHz; Curve Shaper je Taktbereich: {string.Join(",", before.Shaper)}");
        foreach (var l in Compare(before, result, resultSource)) output.WriteLine(l);
        Journal(string.Create(inv, $"START {_now():yyyy-MM-dd HH:mm:ss} UTC; CO {string.Join(",", before.Co)}; Taktgrenze {before.BoostLimitMHz?.ToString(inv) ?? "?"}; Curve Shaper {(before.Shaper is null ? "?" : string.Join(",", before.Shaper))}; geplant {minutes:0.#} min"));

        var (steady, change, idle) = CycleParts(cycleSeconds);
        var cycles = Math.Max(1, (int)Math.Ceiling(minutes * 60 / cycleSeconds));
        Observation? failure = null;
        string failedAt = "";
        var id = 0;
        for (var cycle = 1; cycle <= cycles && failure is null; cycle++)
        {
            (string Part, Func<int, Observation> Run)[] parts =
            [
                (HardwareStressPort.PartSteady, n => load.Run(n, null, steady).Observation),
                (HardwareStressPort.PartChange, n => load.RunStages(n, LoadChangeProfile.StagesForAllCores(change, coreCount, coresPerCcd, rotate: cycle - 1)).Observation),
                (HardwareStressPort.PartIdle, n => load.RunStages(n, LoadChangeProfile.IdleStages(idle, coreCount, firstCore: (cycle - 1) * 7 % coreCount), suffix: "-leerlauf").Observation),
            ];
            foreach (var (part, run) in parts)
            {
                id++;
                var name = $"Zyklus {cycle} von {cycles}, Testteil {part}";
                output.WriteLine();
                output.WriteLine($"{name} ...");
                Journal(string.Create(inv, $"BEGINN {name} ({_now():HH:mm:ss} UTC)"));
                var spec = new TrialSpec { Id = id, Vector = before.Co };
                var (partName, partSeconds, cycleNow) = (part, part == HardwareStressPort.PartSteady ? steady : part == HardwareStressPort.PartChange ? change : idle, cycle);
                view.Safe(v => { v.Stage($"Stabilitätstest, Zyklus {cycleNow} von {cycles}"); v.TestStarted(spec, "Testteil " + partName, partSeconds); v.Part(partName); });
                var o = run(id);
                view.Safe(v => v.TestFinished(spec, o));
                Journal(string.Create(inv, $"ENDE {name}: {(o.IsPass ? "bestanden" : o.Kind + (o.LoadKind is null ? "" : ", " + o.LoadKind) + (o.SuspectCores is { } s ? ", Kern " + string.Join(" ", s) : "") + ", " + o.Detail)}"));
                if (o.IsPass) continue;
                failure = o;
                failedAt = name;
                break;
            }
        }

        var after = readActive();
        var unchanged = after.Co.SequenceEqual(before.Co) && after.BoostLimitMHz == before.BoostLimitMHz
                        && (after.Shaper is null) == (before.Shaper is null) && (after.Shaper is null || after.Shaper.SequenceEqual(before.Shaper!));
        output.WriteLine();
        output.WriteLine("Aktive Werte nach dem Test (nur gelesen): CO " + string.Join(",", after.Co) + (unchanged ? "; unverändert." : "; VERÄNDERT gegenüber dem Beginn. Dieses Programm hat nichts geschrieben; ein anderes Programm war aktiv."));
        output.WriteLine();
        if (failure is null)
        {
            output.WriteLine(string.Create(inv, $"Ergebnis Stabilitätstest: BESTANDEN, {cycles} Zyklen, rund {cycles * cycleSeconds / 60} min."));
            output.WriteLine("Bestanden heißt: in diesem Test kein Fehler. Das ist kein Nachweis dauerhafter Stabilität.");
        }
        else if (failure.Kind == OutcomeKind.ThermalAbort)
        {
            output.WriteLine($"Ergebnis Stabilitätstest: ABGEBROCHEN in {failedAt} ({failure.Detail}). Kein Stabilitätsergebnis, kein Fehler der Werte.");
        }
        else if (failure.Kind == OutcomeKind.ToolError)
        {
            output.WriteLine($"Ergebnis Stabilitätstest: NICHT AUSWERTBAR in {failedAt} ({failure.Detail}). Fehler des Testwerkzeugs, kein Stabilitätsergebnis.");
        }
        else
        {
            output.WriteLine($"Ergebnis Stabilitätstest: NICHT BESTANDEN in {failedAt}.");
            output.WriteLine($"  Fehlerart:  {failure.Kind}{(failure.LoadKind is null ? "" : " unter " + failure.LoadKind)}");
            output.WriteLine("  Kern:       " + (failure.SuspectCores is { Length: > 0 } c ? $"Der fehlgeschlagene Lastprozess rechnete auf Kern {string.Join(", ", c)}." : "nicht zuordenbar."));
            output.WriteLine($"  Meldung:    {failure.Detail}");
            output.WriteLine("  Die Werte stehen im UEFI und bleiben nach dem Ausschalten erhalten. Abhilfe deshalb im UEFI:");
            output.WriteLine("  bei zuordenbarem Kern dessen CO um 1 bis 2 Punkte Richtung 0, sonst von Satz A auf Satz B wechseln; danach erneut prüfen.");
        }
        Journal(string.Create(inv, $"ABSCHLUSS {_now():yyyy-MM-dd HH:mm:ss} UTC: {(failure is null ? "bestanden" : "nicht bestanden oder abgebrochen in " + failedAt)}"));
        return failure is null && unchanged;
    }
}
