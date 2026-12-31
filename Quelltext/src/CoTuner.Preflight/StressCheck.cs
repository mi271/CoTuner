using System.Globalization;
using System.Text;
using CoTuner.Core;

namespace CoTuner.Preflight;

public sealed record StressCheckStep(string Label, StressRequest Request);

public sealed record StressCheckOptions
{
    public int CoreCount { get; init; } = 16;
    public int ThreadsPerCore { get; init; } = 2;
    public int SecondsAllCore { get; init; } = 60;
    public int SecondsPerCore { get; init; } = 60;
    /// <summary>Physische Kerne für die Einzeltests; leer = kein Einzeltest.</summary>
    public IReadOnlyList<int> Cores { get; init; } = [0, 8];
    public int MemoryMiBPerThread { get; init; } = 512;
    public IReadOnlyList<string> Tests { get; init; } = ["SVT", "N63", "VT3"];
}

/// <summary>
/// Probelauf des y-cruncher-Adapters OHNE Änderung an der CPU: erst Volllast auf allen logischen
/// Prozessoren, dann einzelne Kerne. Die CO-Werte werden vorher und nachher nur gelesen, um zu belegen,
/// unter welchen Werten getestet wurde und dass sie sich nicht geändert haben.
/// </summary>
public sealed class StressCheck(YCruncherStressAdapter adapter, ICommandRunner smu, string smuCliExe, int coreCount = 16,
    WheaMonitor? whea = null, Func<DateTime>? utcNow = null, ISensorSource? sensors = null, double temperatureLimitC = 95,
    TimeSpan? sensorInterval = null, string? sensorDirectory = null, int coresPerCcd = 8, int liveEverySamples = 5)
{
    public static IReadOnlyList<StressCheckStep> Plan(StressCheckOptions o)
    {
        long perThread = (long)o.MemoryMiBPerThread * 1024 * 1024;
        var steps = new List<StressCheckStep>();
        var seconds = o.SecondsAllCore;
        if (seconds > 0)
        {
            var cpus = YCruncherStressConfig.AllLogicalCpus(o.CoreCount, o.ThreadsPerCore);
            steps.Add(new StressCheckStep("Volllast, alle logischen Prozessoren", Request(cpus, seconds)));
        }
        seconds = o.SecondsPerCore;
        foreach (var core in o.Cores)
        {
            var cpus = YCruncherStressConfig.LogicalCpusOfCore(core, o.CoreCount, o.ThreadsPerCore);
            steps.Add(new StressCheckStep($"Kern {core} ({(cpus.Length == 1 ? "logischer Prozessor" : "logische Prozessoren")} {string.Join(" und ", cpus)})", Request(cpus, seconds)));
        }
        foreach (var s in steps)
        {
            var errors = YCruncherStressConfig.Validate(s.Request);
            if (errors.Count > 0) throw new ArgumentException($"{s.Label}: " + string.Join(" ", errors));
        }
        return steps;

        StressRequest Request(int[] cpus, int secs) => new()
        {
            LogicalCpus = cpus,
            Tests = o.Tests,
            // Jeder gewählte Test soll mindestens einmal laufen.
            SecondsPerTest = Math.Max(1, secs / o.Tests.Count),
            SecondsTotal = secs,
            TotalMemoryBytes = perThread * cpus.Length,
        };
    }

    public static string Describe(IReadOnlyList<StressCheckStep> steps)
    {
        var sb = new StringBuilder();
        var i = 1;
        foreach (var s in steps)
        {
            var r = s.Request;
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"  {i++}. {s.Label}: {r.SecondsTotal} s gesamt, {r.SecondsPerTest} s je Test, Tests {string.Join(" ", r.Tests)}, {r.TotalMemoryBytes / (1024 * 1024)} MiB Speicher"));
        }
        return sb.ToString();
    }

    /// <returns>true, wenn alle Schritte bestanden wurden und die CO-Werte unverändert lesbar waren.</returns>
    public bool Run(IReadOnlyList<StressCheckStep> steps, TextWriter output)
    {
        var before = ReadOffsets();
        output.WriteLine("CO-Werte vor dem Test (nur gelesen):  " + Show(before));
        if (before is null)
        {
            output.WriteLine("Abbruch vor dem Start: Ohne lesbare CO-Werte wird kein Lasttest gestartet (Administrator-Sitzung?).");
            return false;
        }
        var now = utcNow ?? (() => DateTime.UtcNow);
        if (whea is not null)
        {
            // Funktionsprobe: Ohne lesbares Ereignisprotokoll wäre "kein WHEA-Ereignis" keine Aussage.
            var probe = whea.AnySince(now().AddDays(-30));
            if (!probe.Readable || probe.Events!.Count == 0)
            {
                output.WriteLine("Abbruch vor dem Start: Windows-Ereignisprotokoll nicht lesbar (" + (probe.Error ?? "keine Ereignisse der letzten 30 Tage gefunden") + ").");
                return false;
            }
            output.WriteLine("WHEA-Überwachung: Ereignisprotokoll lesbar.");
        }
        // Reihenfolge: Die SMU-CLI ist an dieser Stelle fertig. Ab hier bis zum Ende des letzten Schritts
        // liest nur die Sensorquelle; die CLI wird erst wieder aufgerufen, wenn kein Recorder mehr läuft.
        var interval = sensorInterval ?? TimeSpan.FromSeconds(2);
        if (sensors is not null)
        {
            SensorSample probe;
            try
            {
                sensors.Read(); // erster Aufruf liefert bei Leistung und Takt noch keine Differenzwerte
                probe = SensorMapping.Map(now(), sensors.Read());
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                output.WriteLine("Abbruch vor dem Start: Sensoren nicht lesbar (" + ex.GetType().Name + ": " + ex.Message + ").");
                return false;
            }
            if (probe.MaxTemperatureC is not { } idle)
            {
                output.WriteLine("Abbruch vor dem Start: Die Sensorquelle liefert keine plausible CPU-Temperatur.");
                return false;
            }
            if (idle >= temperatureLimitC)
            {
                output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Abbruch vor dem Start: CPU-Temperatur {idle:F1} °C liegt schon vor dem Test am Grenzwert {temperatureLimitC:F0} °C."));
                return false;
            }
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"Sensoren:     {sensors.Description}; vor dem Test {idle:F1} °C; Abbruch, wenn {temperatureLimitC:F0} °C über zwei Messabstände durchgehend erreicht sind."));
        }
        var allPassed = true;
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            output.WriteLine();
            output.WriteLine($"Schritt {i + 1} von {steps.Count}: {step.Label} ...");
            var started = now().AddSeconds(-2);
            SensorRecorder? recorder = null;
            if (sensors is not null)
            {
                if (sensorDirectory is not null)
                {
                    try { Directory.CreateDirectory(sensorDirectory); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* der Recorder meldet die fehlende Datei */ }
                }
                var csv = sensorDirectory is null ? null : Path.Combine(sensorDirectory, string.Create(CultureInfo.InvariantCulture, $"sensoren_schritt-{i + 1:D2}.csv"));
                var stepStart = now();
                recorder = new SensorRecorder(sensors, temperatureLimitC, interval, csv, now, (n, sample) =>
                {
                    // Zwischenstand während der Last. Während des Schritts schreibt nur dieser Thread.
                    if (liveEverySamples > 0 && n % liveEverySamples == 0)
                        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"    {(sample.TimeUtc - stepStart).TotalSeconds,4:F0} s  {SensorView.Line(sample)}"));
                });
                recorder.Start();
            }
            StressRunResult r;
            SensorSummary? summary;
            try
            {
                r = adapter.Run(i + 1, 1, step.Request, recorder is null ? null : () => recorder.AbortReason);
            }
            finally
            {
                summary = recorder?.Stop(); // danach läuft kein Sensorzugriff mehr
            }
            var o = r.Observation;
            // "Bestanden" gibt es nur mit verwertbarer Temperaturüberwachung und lesbarer WHEA-Auskunft.
            o = StressVerdict.WithSensors(o, summary, StressVerdict.ExpectedSamples(step.Request.SecondsTotal, interval));
            string? wheaLine = null;
            if (whea is not null) (o, wheaLine) = StressVerdict.WithWhea(o, whea.WheaSince(started));
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  Ergebnis:     {Verdict(o.Kind)}{(string.IsNullOrEmpty(o.Detail) ? "" : " (" + o.Detail + ")")}"));
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  Laufzeit:     {r.ElapsedSeconds:F1} s, Exit-Code {r.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "keiner"}"));
            output.WriteLine($"  Protokoll:    {(r.Log is null ? "nicht gelesen" : r.Log.Status + " nach " + r.Log.Attempts + " Leseversuch(en)")}, {r.PassedTests} Testdurchgänge als bestanden gemeldet");
            output.WriteLine($"  Gerechnet auf: {(r.AllocatedCpus.Count == 0 ? "unbekannt" : "[" + string.Join(" ", r.AllocatedCpus) + "]")}");
            if (wheaLine is not null) output.WriteLine($"  WHEA:         {wheaLine}");
            if (summary is not null)
            {
                output.WriteLine($"  Sensoren:     {summary.Describe()}");
                foreach (var line in SensorView.Table(summary, coresPerCcd)) output.WriteLine("    " + line);
                // Unabhängige Gegenprobe zur Kernbindung bei Einzelkernschritten.
                var cpus = step.Request.LogicalCpus;
                if (cpus.Count == 2 && cpus[0] % 2 == 0 && cpus[1] == cpus[0] + 1 && summary.BusiestCore is { } busiest)
                    output.WriteLine(busiest == cpus[0] / 2
                        ? $"    Kernbindung laut Sensoren: Kern {busiest} hat am meisten gearbeitet, wie angefordert."
                        : $"    ACHTUNG: Laut Sensoren hat Kern {busiest} am meisten gearbeitet, angefordert war Kern {cpus[0] / 2}. Entweder stimmt die Kernbindung nicht oder die Kernzählung der Sensorquelle.");
            }
            output.WriteLine($"  Dateien:      {r.LogPath}");
            if (o.Kind != OutcomeKind.Pass)
            {
                allPassed = false;
                output.WriteLine("  Abbruch: Die weiteren Schritte werden nicht ausgeführt.");
                break;
            }
        }
        var after = ReadOffsets();
        output.WriteLine();
        output.WriteLine("CO-Werte nach dem Test (nur gelesen): " + Show(after));
        var unchanged = after is not null && before.SequenceEqual(after);
        output.WriteLine(unchanged
            ? "CO-Werte vor und nach dem Test identisch."
            : "ACHTUNG: CO-Werte waren nicht lesbar oder unterscheiden sich. Ergebnis nicht verwenden.");
        return allPassed && unchanged;
    }

    private static string Verdict(OutcomeKind k) => k switch
    {
        OutcomeKind.Pass => "BESTANDEN",
        OutcomeKind.ComputeError => "RECHENFEHLER",
        OutcomeKind.Hang => "ZEITÜBERSCHREITUNG",
        OutcomeKind.WheaError => "WHEA-FEHLER",
        OutcomeKind.ThermalAbort => "TEMPERATURABBRUCH",
        _ => "NICHT AUSWERTBAR",
    };

    private static string Show(int[]? offsets) => offsets is null ? "nicht lesbar" : string.Join(",", offsets);

    private int[]? ReadOffsets()
    {
        try
        {
            var r = smu.Run(smuCliExe, ["--get-offsets-terse"], TimeSpan.FromSeconds(30));
            if (r.ExitCode != 0 || r.TimedOut || r.StartError is not null) return null;
            return RyzenSmuCliContract.ParseOffsetsTerse(r.StdOut, coreCount);
        }
        catch (Exception ex) when (ex is FormatException or GuardViolationException)
        {
            return null;
        }
    }
}
