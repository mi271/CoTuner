using System.Globalization;
using CoTuner.Core;

namespace CoTuner.Preflight;

public sealed record LoadResult(Observation Observation, StressRunResult Run, SensorSummary Summary,
    IReadOnlyList<SensorSample> Samples, string WheaLine)
{
    /// <summary>Nur Lastwechsel: Zeitfenster der einzelnen Lastschichten.</summary>
    public IReadOnlyList<LoadWindow> Windows { get; init; } = [];
}

/// <summary>
/// Ein Lasttest mit vollständiger Überwachung für den Suchlauf: y-cruncher, Sensoraufzeichnung mit
/// Temperaturabbruch, WHEA-Abfrage und Gegenprobe der Kernbindung. Anders als im Probelauf sind Sensoren
/// und WHEA hier Pflicht. Während der Messung findet kein SMU-Zugriff statt; der Aufrufer liest und
/// schreibt CO-Werte nur vor und nach diesem Aufruf.
/// </summary>
public sealed class MonitoredLoad(YCruncherStressAdapter adapter, WheaMonitor whea, ISensorSource sensors, double temperatureLimitC,
    string directory, TextWriter output, int coreCount = 16, int memoryMiBPerThread = 512, Func<DateTime>? utcNow = null,
    TimeSpan? sensorInterval = null, int liveEverySamples = 15, Func<string?>? externalAbort = null, int coresPerCcd = 8, Action<TimeSpan>? pause = null, int millisecondsPerProfileSecond = 1000, IRunView? view = null)
{
    private readonly Func<DateTime> _now = utcNow ?? (() => DateTime.UtcNow);
    private readonly TimeSpan _interval = sensorInterval ?? TimeSpan.FromSeconds(2);
    private volatile SensorRecorder? _recorder;
    private readonly Dictionary<int, int> _busy = [];

    /// <summary>Führt eine Last aus und meldet der Anzeige, auf welchen Kernen gerade Last läuft (auch bei überlappenden Schichten).</summary>
    private T OnCores<T>(IEnumerable<int> cores, Func<T> run)
    {
        var list = cores.ToArray();
        void Change(int by)
        {
            int[] now;
            lock (_busy)
            {
                foreach (var c in list)
                {
                    var n = _busy.GetValueOrDefault(c) + by;
                    if (n > 0) _busy[c] = n; else _busy.Remove(c);
                }
                now = [.. _busy.Keys.Order()];
            }
            view.Safe(v => v.Loaded(now));
        }
        Change(+1);
        try { return run(); }
        finally { Change(-1); }
    }

    /// <summary>Schnelle Messung beginnt so lange vor dem geplanten Lastende und läuft so lange über das tatsächliche hinaus.</summary>
    public const double FastLeadSeconds = 1, FastLingerSeconds = 2;
    /// <summary>Endet eine Last später als geplant, wird höchstens so lange über das geplante Ende hinaus schnell gemessen.</summary>
    public const double FastMaxOverrunSeconds = 8;

    private TimeSpan Profile(double seconds) => TimeSpan.FromMilliseconds(seconds * millisecondsPerProfileSecond);

    /// <summary>
    /// Führt eine Last aus und lässt rund um ihr Ende schnell messen: ab kurz vor dem geplanten Ende bis kurz nach dem
    /// tatsächlichen. Liest nur Sensoren; an der Last selbst ändert sich nichts.
    /// </summary>
    private StressRunResult AroundEnd(int plannedSeconds, Func<StressRunResult> run)
    {
        var recorder = _recorder;
        var window = recorder?.Fast(Profile(Math.Max(0, plannedSeconds - FastLeadSeconds)), Profile(FastLeadSeconds + FastMaxOverrunSeconds + FastLingerSeconds));
        try { return run(); }
        finally { recorder?.EndFast(window, Profile(FastLingerSeconds)); }
    }

    public static StressRequest Request(int? singleCore, int seconds, int coreCount, int memoryMiBPerThread)
    {
        var cpus = singleCore is { } core ? YCruncherStressConfig.LogicalCpusOfCore(core, coreCount) : YCruncherStressConfig.AllLogicalCpus(coreCount);
        return new StressRequest
        {
            LogicalCpus = cpus,
            SecondsTotal = seconds,
            SecondsPerTest = Math.Min(seconds, Math.Clamp(seconds / 3, 20, 120)),
            TotalMemoryBytes = (long)memoryMiBPerThread * 1024 * 1024 * cpus.Length,
        };
    }

    /// <param name="id">Eindeutige Nummer; bestimmt die Dateinamen von Konfiguration, Protokoll und Sensor-CSV.</param>
    /// <param name="singleCore">Kern für Einzelkernlast oder null für Volllast auf allen logischen Prozessoren.</param>
    public LoadResult Run(int id, int? singleCore, int seconds)
    {
        var request = Request(singleCore, seconds, coreCount, memoryMiBPerThread);
        return Measure(id, "", singleCore, abort => OnCores(singleCore is { } one ? [one] : Enumerable.Range(0, coreCount), () => AroundEnd(seconds, () => adapter.Run(id, 1, request, abort))));
    }

    /// <summary>
    /// Mehrstufige Lastwechsel: Jede Stufe besteht aus Lastschichten, die als eigene y-cruncher-Läufe auf
    /// disjunkten Kernen zeitversetzt starten und enden. So wechselt die Last zwischen Leerlauf, Teillast und
    /// Volllast, ohne zwischen den Stufen einer Folge auf Leerlauf zu fallen. Schlägt eine Schicht fehl, werden die
    /// übrigen beendet; der erste echte Fehler bestimmt das Ergebnis. Bestanden ist die Folge nur, wenn jede
    /// Schicht jeder Stufe bestanden ist.
    /// </summary>
    public LoadResult RunStages(int id, IReadOnlyList<LoadStage> stages, int firstAttempt = 1, string suffix = "-stufen")
    {
        var sleep = pause ?? Thread.Sleep;
        foreach (var st in stages)
            if (st.Validate(coreCount) is { Count: > 0 } errors) throw new ArgumentException($"Stufe '{st.Label}': " + string.Join(" ", errors));
        var windows = new List<LoadWindow>();
        var layerCount = stages.Sum(s => s.Layers.Count);
        return Measure(id, suffix, null, abort =>
        {
            double seconds = 0;
            var attempt = firstAttempt;
            var layersPassed = 0;
            StressRunResult? last = null;
            for (var n = 0; n < stages.Count; n++)
            {
                var stage = stages[n];
                var running = adapter.RunningInstances();
                if (running.Count > 0)
                    return new StressRunResult(new Observation(OutcomeKind.ToolError, seconds / 60, Detail: "Programmfehler: y-cruncher läuft noch (" + string.Join(", ", running) + ")"), "", "", null, layersPassed, [], null, seconds);
                var results = new StressRunResult?[stage.Layers.Count];
                string? siblingFailed = null;
                ProcessDeathSimulation? death = null;
                var begin = Environment.TickCount64;
                var threads = stage.Layers.Select((layer, i) =>
                {
                    var number = attempt + i;
                    var thread = new Thread(() =>
                    {
                        try
                        {
                            string? Stop() => abort() ?? Volatile.Read(ref siblingFailed);
                            while (Environment.TickCount64 - begin < layer.StartSecond * (long)millisecondsPerProfileSecond)
                            {
                                if (Stop() is not null) return; // nicht gestartet
                                sleep(TimeSpan.FromMilliseconds(100));
                            }
                            // Leichte Last: nur der erste Thread je Kern, damit der Kern möglichst hoch taktet.
                            var cpus = layer.Cores.SelectMany(c => layer.Light ? [YCruncherStressConfig.LogicalCpusOfCore(c, coreCount)[0]] : YCruncherStressConfig.LogicalCpusOfCore(c, coreCount)).ToArray();
                            var request = new StressRequest
                            {
                                LogicalCpus = cpus, Tests = [layer.Test], SecondsTotal = layer.Seconds, SecondsPerTest = layer.Seconds,
                                TotalMemoryBytes = (long)memoryMiBPerThread * 1024 * 1024 * cpus.Length, Light = layer.Light,
                            };
                            var from = _now();
                            var r = OnCores(layer.Cores, () => AroundEnd(layer.Seconds, () => adapter.Run(id, number, request, Stop, sibling: true)));
                            results[i] = r;
                            if (r.Observation.IsPass) lock (windows) windows.Add(new LoadWindow(layer.Cores.ToArray(), layer.Light, from.AddMilliseconds(LoadChangeProfile.SettleSeconds * (double)millisecondsPerProfileSecond), _now()) { LaunchUtc = from });
                            if (!r.Observation.IsPass) Interlocked.CompareExchange(ref siblingFailed, "andere Lastschicht nicht bestanden", null);
                        }
                        catch (ProcessDeathSimulation ex)
                        {
                            // Nur in Tests: nachgebildetes Einfrieren. Es wird nach dem Ende der Schichten weitergereicht.
                            Volatile.Write(ref death, ex);
                            Interlocked.CompareExchange(ref siblingFailed, "Rechner steht", null);
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException)
                        {
                            results[i] = new StressRunResult(new Observation(OutcomeKind.ToolError, 0, Detail: $"Programmfehler in Lastschicht: {ex.GetType().Name}: {ex.Message}"), "", "", null, 0, [], null, 0);
                            Interlocked.CompareExchange(ref siblingFailed, "andere Lastschicht nicht bestanden", null);
                        }
                    }) { IsBackground = true };
                    thread.Start();
                    return thread;
                }).ToList();
                foreach (var t in threads) t.Join();
                if (death is not null) throw death;
                attempt += stage.Layers.Count;
                seconds += (Environment.TickCount64 - begin) / 1000.0;
                // Der erste echte Fehler zählt; Schichten, die nur wegen einer anderen beendet wurden, sind kein eigener Befund.
                var external = abort();
                // Jede Schicht rechnet nur auf ihren Kernen; ein Rechenfehler dort grenzt den Verursacher auf diese Kerne ein.
                var failed = results.Select((r, i) => r is null || r.Observation.IsPass ? null : r with
                    {
                        Observation = r.Observation with
                        {
                            SuspectCores = stage.Layers[i].Cores.Count < coreCount ? stage.Layers[i].Cores.ToArray() : null,
                            LoadKind = stage.Layers[i].Light ? "leichte Last" : "schwere Last",
                        },
                    })
                    .Where(r => r is not null).Select(r => r!)
                    .OrderBy(r => external is null && r.Observation.Kind == OutcomeKind.ThermalAbort ? 1 : 0).FirstOrDefault();
                last = results.LastOrDefault(r => r is not null) ?? last;
                if (failed is not null || results.Any(r => r is null))
                {
                    failed ??= new StressRunResult(new Observation(OutcomeKind.ToolError, 0, Detail: "Programmfehler: Lastschicht wurde nicht ausgeführt"), "", "", null, 0, [], null, 0);
                    output.WriteLine($"    Stufe {n + 1} von {stages.Count} ({stage.Label}, Kerne unter Last {stage.Levels()}): NICHT BESTANDEN");
                    return failed with { Observation = failed.Observation with { ElapsedMinutes = seconds / 60 }, ElapsedSeconds = seconds, PassedTests = layersPassed };
                }
                layersPassed += stage.Layers.Count;
                for (var waited = 0; waited < stage.PauseSeconds * 4; waited++)
                {
                    if (abort() is { } reason)
                        return last! with { Observation = new Observation(OutcomeKind.ThermalAbort, seconds / 60, Detail: "Abbruch: " + reason), ElapsedSeconds = seconds, PassedTests = layersPassed };
                    sleep(TimeSpan.FromMilliseconds(250));
                }
                seconds += stage.PauseSeconds;
            }
            if (last is null) throw new ArgumentException("Lastwechsel ohne Stufen.");
            output.WriteLine($"    {stages.Count} Stufen mit {layersPassed} Lastschichten bestanden.");
            return last with { Observation = new Observation(OutcomeKind.Pass, seconds / 60), ElapsedSeconds = seconds, PassedTests = layersPassed };
        }, $"{layerCount} Lastprozesse; jeder rechnete laut seinem y-cruncher-Protokoll genau auf den ihm zugewiesenen Kernen") with { Windows = windows };
    }

    private LoadResult Measure(int id, string suffix, int? singleCore, Func<Func<string?>, StressRunResult> execute, string? bindingNote = null)
    {
        var samples = new List<SensorSample>();
        var started = _now().AddSeconds(-2);
        var stepStart = _now();
        var inv = CultureInfo.InvariantCulture;
        try { Directory.CreateDirectory(directory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* der Recorder meldet die fehlende Datei */ }
        var csv = Path.Combine(directory, string.Create(CultureInfo.InvariantCulture, $"sensoren_test-{id:D4}{suffix}.csv"));
        var recorder = new SensorRecorder(sensors, temperatureLimitC, _interval, csv, _now, (n, sample) =>
        {
            lock (samples) samples.Add(sample);
            view.Safe(v => v.Sample(sample));
            if (liveEverySamples > 0 && n % liveEverySamples == 0)
                output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"    {(sample.TimeUtc - stepStart).TotalSeconds,4:F0} s  {SensorView.Line(sample)}"));
        });
        recorder.Start();
        _recorder = recorder;
        var startTicks = Environment.TickCount64;
        StressRunResult run;
        SensorSummary summary;
        try
        {
            run = execute(() => externalAbort?.Invoke() ?? recorder.AbortReason);
            // Nach dem letzten Lastende noch kurz weitermessen, damit auch dieser Lastabfall schnell erfasst ist.
            if (recorder.FastEnabled && run.Observation.IsPass) (pause ?? Thread.Sleep)(Profile(FastLingerSeconds));
        }
        finally
        {
            _recorder = null;
            summary = recorder.Stop(); // danach läuft kein Sensorzugriff mehr
        }
        // Erwartete Messpunkte aus der tatsächlichen Dauer der Aufzeichnung, mindestens die Hälfte davon muss vorliegen.
        var o = StressVerdict.WithSensors(run.Observation, summary, Math.Max(3, (int)((Environment.TickCount64 - startTicks) / 1000.0 / _interval.TotalSeconds / 2)));
        o = StressVerdict.WithBinding(o, summary, singleCore);
        (o, var wheaLine) = StressVerdict.WithWhea(o, whea.WheaSince(started));

        output.WriteLine($"  Ergebnis:     {(o.IsPass ? "BESTANDEN" : "NICHT BESTANDEN: " + o.Kind)}{(string.IsNullOrEmpty(o.Detail) ? "" : " (" + o.Detail + ")")}");
        output.WriteLine(string.Create(inv, $"  Laufzeit:     {run.ElapsedSeconds:F1} s, Exit-Code {run.ExitCode?.ToString(inv) ?? "keiner"}, {(bindingNote is not null ? (o.IsPass ? bindingNote : "Lastwechsel nicht vollständig") : "gerechnet auf " + (run.AllocatedCpus.Count == 0 ? "unbekannt" : "[" + string.Join(" ", run.AllocatedCpus) + "]"))}"));
        output.WriteLine($"  WHEA:         {wheaLine}");
        output.WriteLine($"  Sensoren:     {summary.Describe()}{(recorder.FastSamples > 0 ? string.Create(inv, $"; dazu {recorder.FastSamples} schnelle Messpunkte rund um Lastenden (nur in der CSV-Datei)") : "")}");
        if (singleCore is { } c && summary.Cores.FirstOrDefault(x => x.Core == c) is { } cs)
            output.WriteLine(string.Create(inv, $"  Kern {c}:       effektiv im Mittel {cs.AvgEffectiveMHz:F0} MHz, höchstens {cs.MaxEffectiveMHz:F0} MHz, Last {cs.AvgLoadPct:F0} %, {cs.AvgPowerW:F1} W; aktivster Kern laut Sensoren: {summary.BusiestCore?.ToString(inv) ?? "unbekannt"}"));
        else
            foreach (var line in SensorView.Table(summary, coresPerCcd)) output.WriteLine("    " + line);
        List<SensorSample> copy;
        lock (samples) copy = [.. samples];
        return new LoadResult(o, run, summary, copy, wheaLine);
    }
}

public enum LoadStyle
{
    /// <summary>Dauerlast über die gesamte Testzeit.</summary>
    Steady,
    /// <summary>Erste Hälfte Dauerlast, zweite Hälfte mehrstufige Lastwechsel (Leerlauf, Teillast, Volllast).</summary>
    Mixed,
}

/// <summary>
/// Lasttest des Suchlaufs: Einzelkernlast für Einzelkern- und Gegentests mit Kernangabe, sonst Volllast.
/// Im Stil Mixed folgt auf die Dauerlast eine Wechsellastphase mit schwerer und leichter Last und, wenn der Test
/// es verlangt, eine Leerlaufphase; bestanden ist der Test nur, wenn alle Teile bestehen.
/// Vor jedem Teil wird sein Name bis auf den Datenträger geschrieben, damit nach einem Einfrieren feststeht, in welchem
/// Teil der Rechner stehen blieb.
/// </summary>
public sealed class HardwareStressPort(MonitoredLoad load, TextWriter output, LoadStyle style = LoadStyle.Steady, int coreCount = 16, int coresPerCcd = 8, string? markerPath = null, IRunView? view = null) : IStressPort
{
    public const string PartSteady = "Volllast", PartChange = "Lastwechsel", PartIdle = "Leerlauf";

    /// <summary>Testteil, der für diesen Test zuletzt begonnen wurde; null, wenn nichts vermerkt ist.</summary>
    public string? InterruptedPart(int trialId) => ReadMarker(markerPath, trialId);

    public static string? ReadMarker(string? path, int trialId)
    {
        try
        {
            if (path is null || !File.Exists(path)) return null;
            var parts = File.ReadAllText(path).Trim().Split(';');
            return parts.Length == 2 && parts[0] == trialId.ToString(System.Globalization.CultureInfo.InvariantCulture) ? parts[1] : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private void Mark(int trialId, string part)
    {
        if (markerPath is null) return;
        try
        {
            using var fs = new FileStream(markerPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            fs.Write(System.Text.Encoding.UTF8.GetBytes(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{trialId};{part}")));
            fs.Flush(flushToDisk: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* ohne Vermerk bleibt der Testteil nach einem Einfrieren unbekannt */ }
    }

    private static Observation Tag(Observation o, string part) => o.IsPass ? o : o with
    {
        Part = part,
        Detail = $"Testteil {part}{(o.LoadKind is null ? "" : ", " + o.LoadKind)}: {o.Detail}",
    };

    public Observation Run(TrialSpec trial)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (trial.Kind == TrialKind.PreTest && style == LoadStyle.Mixed) return RunPretest(trial);
        var single = trial.Core is not null && trial.Kind is TrialKind.PerCore or TrialKind.CounterTest ? trial.Core : null;
        var total = Math.Max(1, (int)Math.Round(trial.Minutes * 60));
        var idle = style == LoadStyle.Mixed && single is null ? Math.Clamp((int)Math.Round(trial.IdleMinutes * 60), 0, total / 2) : 0;
        var seconds = total - idle;
        var steady = style == LoadStyle.Mixed ? Math.Max(1, seconds / 2) : seconds;
        output.WriteLine();
        output.WriteLine($"Test {trial.Id}: {Describe(trial)}; {(single is { } c ? $"Last auf Kern {c}" : "Volllast auf allen Kernen")}, {steady} s" +
                         (style == LoadStyle.Mixed ? $", danach {seconds - steady} s Lastwechsel mit schwerer und leichter Last" : "") +
                         (idle > 0 ? $", danach {idle} s Leerlauf mit kurzem Aufwecken" : ""));
        output.WriteLine($"  CO-Werte:     {string.Join(",", trial.Vector)}");
        view.Safe(v => { v.TestStarted(trial, Describe(trial), total); v.Part(PartSteady); });
        var finished = RunParts(trial, single, total, idle, seconds, steady);
        view.Safe(v => v.TestFinished(trial, finished));
        return finished;
    }

    /// <summary>
    /// Kurzer Vortest: nur die schwere Last nacheinander auf jedem Kernpaar. Es gelten dieselben Regeln wie im vollen Test
    /// (Rechenfehler, WHEA, Sensoren, vollständiges Protokoll). Bestanden heisst nur: Der volle Test lohnt sich.
    /// </summary>
    private Observation RunPretest(TrialSpec trial)
    {
        var stages = LoadChangeProfile.PretestStages(coreCount, coresPerCcd);
        var planned = LoadChangeProfile.NominalSeconds(stages);
        output.WriteLine();
        output.WriteLine($"Test {trial.Id}: {Describe(trial)}; {stages.Count} mal schwere Last auf einem Kernpaar, je {LoadChangeProfile.MeasureSeconds} s, zusammen rund {planned} s");
        output.WriteLine($"  CO-Werte:     {string.Join(",", trial.Vector)}");
        view.Safe(v => { v.TestStarted(trial, Describe(trial), planned); v.Part(PartChange); });
        Mark(trial.Id, PartChange);
        var finished = Tag(load.RunStages(trial.Id, stages).Observation, PartChange);
        view.Safe(v => v.TestFinished(trial, finished));
        return finished;
    }

    /// <summary>Mittlerer effektiver Takt je Kern aus den Messpunkten mit Last ab 90 % auf diesem Kern; Kerne ohne solchen Messpunkt fehlen.</summary>
    public static List<double> FullLoadClocks(IReadOnlyList<SensorSample> samples, int coreCount)
    {
        var clocks = new List<double>();
        for (var core = 0; core < coreCount; core++)
        {
            var steady = samples.Where(s => s.CoreLoadPct.TryGetValue(core, out var load) && load >= CoreMappingCheck.SteadyLoadPct && s.CoreEffectiveMHz.ContainsKey(core))
                .Select(s => s.CoreEffectiveMHz[core]).ToList();
            if (steady.Count > 0) clocks.Add(steady.Average());
        }
        return clocks;
    }

    private Observation RunParts(TrialSpec trial, int? single, int total, int idle, int seconds, int steady)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        Mark(trial.Id, PartSteady);
        var firstRun = load.Run(trial.Id, single, steady);
        var first = Tag(firstRun.Observation, PartSteady);
        // Leistungsmessgrösse nur aus der Volllastphase: Mittel des effektiven Takts über alle Kerne. Je Kern zählen nur
        // Messpunkte, in denen er voll rechnete. An- und Auslauf und Pausen zwischen den Rechenverfahren liefern Bruchteile des
        // Takts; ihre Zahl schwankt von Test zu Test und würde das Mittel um zweistellige MHz-Beträge verschieben.
        var clocks = single is null ? FullLoadClocks(firstRun.Samples, coreCount) : [];
        if (first.IsPass && clocks.Count == coreCount)
        {
            first = first with { PerformanceMHz = clocks.Average() };
            output.WriteLine(string.Create(inv, $"  Leistung:     effektiver Takt unter Volllast im Mittel {clocks.Average():F0} MHz (langsamster Kern {clocks.Min():F0}, schnellster {clocks.Max():F0})"));
        }
        if (style != LoadStyle.Mixed || !first.IsPass) return first;
        var stages = single is { } core
            ? LoadChangeProfile.StagesForCore(core, seconds - steady, coreCount, coresPerCcd)
            : LoadChangeProfile.StagesForAllCores(seconds - steady, coreCount, coresPerCcd, rotate: trial.Id);
        output.WriteLine($"  Lastwechsel:  {stages.Count} Stufenfolgen, {(single is { } k ? $"Kern {k} im Mittelpunkt" : "alle Kerne")}; erste Folge: Kerne unter Last {stages[0].Levels()}");
        Mark(trial.Id, PartChange);
        view.Safe(v => v.Part(PartChange));
        var secondRun = load.RunStages(trial.Id, stages, firstAttempt: 2);
        var second = Tag(secondRun.Observation, PartChange);
        if (second.IsPass && single is null)
        {
            // Takt je Kern: unter schwerer Last in der Zweiergruppe (Messgrösse der CO-Suche) und unter leichter Last (Messgrösse der Taktgrenze).
            var windows = secondRun.Windows.Count > 0 ? secondRun.Windows : null;
            var light = LightLoadClock.PerCore(secondRun.Samples, coreCount, windows: windows);
            second = second with { CoreLightMHz = light };
            output.WriteLine("  Takt je Kern, schwere Last auf 2 Kernen (eingeschwungen): " + Clocks(light) + " MHz");
            if (windows is not null)
            {
                var top = LightLoadClock.PerCore(secondRun.Samples, coreCount, windows: windows, light: true);
                second = second with { CoreTopMHz = top };
                output.WriteLine("  Takt je Kern, leichte Last auf 2 Kernen (arbeitender Thread, eingeschwungen): " + Clocks(top) + " MHz");
            }
        }
        if (second.SuspectCores is { } group && second.Kind == OutcomeKind.ComputeError)
            output.WriteLine($"  Zuordnung:    Der Rechenfehler trat in einem Lastprozess auf ({second.LoadKind}), der an Kern {string.Join(", ", group)} gebunden war.");
        var result = second with { ElapsedMinutes = first.ElapsedMinutes + second.ElapsedMinutes, PerformanceMHz = second.IsPass ? first.PerformanceMHz : null };
        if (idle == 0 || !result.IsPass) return result;
        var idleStages = LoadChangeProfile.IdleStages(idle, coreCount, firstCore: trial.Id % coreCount);
        output.WriteLine($"  Leerlauf:     {idle} s, alle {LoadChangeProfile.NominalSeconds(idleStages) / idleStages.Count} s ein kurzes Aufwecken auf einem Kern (reihum)");
        Mark(trial.Id, PartIdle);
        view.Safe(v => v.Part(PartIdle));
        var third = Tag(load.RunStages(trial.Id, idleStages, firstAttempt: 2 + stages.Sum(s => s.Layers.Count), suffix: "-leerlauf").Observation, PartIdle);
        return third.IsPass
            ? result with { ElapsedMinutes = result.ElapsedMinutes + third.ElapsedMinutes }
            : third with { ElapsedMinutes = result.ElapsedMinutes + third.ElapsedMinutes };
    }

    private static string Clocks(double?[] values) => string.Join(" ", values.Select(v => v is { } x ? x.ToString("F0", System.Globalization.CultureInfo.InvariantCulture) : "-"));

    public static string Describe(TrialSpec t) => t.Kind switch
    {
        TrialKind.Baseline => "Ausgangstest mit den Startwerten",
        TrialKind.PerCore => $"Kern {t.Core} mit Kandidat {t.Candidate}",
        TrialKind.Combo => "Rundentest aller Kerne mit den neuen Werten",
        TrialKind.Isolation => $"Eingrenzung, Kerne {string.Join(", ", t.Subset)}",
        TrialKind.FinalValidation => "Endvalidierung",
        TrialKind.CounterTest => "Gegentest mit bestätigten Werten",
        TrialKind.PreTest => $"Vortest, nur Kern {t.Core} auf {t.Candidate}",
        _ => t.Kind.ToString(),
    };
}
