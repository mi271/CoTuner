using CoTuner.Cli;
using CoTuner.Core;
using CoTuner.Preflight;

namespace CoTuner.Tests;

/// <summary>
/// Sensorüberwachung mit nachgebildeter Quelle. Die Sensornamen entsprechen dem Quelltext von
/// LibreHardwareMonitorLib 0.9.6; die Rohwerte unter fixtures sind nachgebildet.
/// </summary>
public sealed class SensorTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cotuner-sens-").FullName;
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static SensorSample Sample(DateTime t, double eff0, double sum0, double max0) =>
        new(t, 60, new SortedDictionary<int, double>(), 100, new SortedDictionary<int, double>(),
            new SortedDictionary<int, double> { [0] = eff0 }, new SortedDictionary<int, double> { [0] = max0 }, new SortedDictionary<int, double>())
        { CoreLoadSumPct = new SortedDictionary<int, double> { [0] = sum0 }, ThreadsPerCore = 2 };

    [Fact]
    public void Taktmessung_wertet_nur_eingeschwungene_Messpunkte_und_rechnet_auf_den_arbeitenden_Thread_um()
    {
        // Nachbildung: leichte Last auf einem Thread, die Sensorquelle mittelt über beide Threads.
        var t0 = new DateTime(2000, 1, 11, 20, 0, 0, DateTimeKind.Utc);
        var window = new LoadWindow([0], true, t0.AddSeconds(3), t0.AddSeconds(12)) { LaunchUtc = t0 };
        var samples = new List<SensorSample>
        {
            Sample(t0.AddSeconds(-1), 5, 2, 1),      // Leerlauf davor
            Sample(t0.AddSeconds(1), 1400, 52, 50),  // Anlauf: Intervall beginnt vor dem Start
            Sample(t0.AddSeconds(3), 2650, 99, 98),  // Intervall liegt noch in der Anlaufzeit
            Sample(t0.AddSeconds(5), 2730, 101, 100),
            Sample(t0.AddSeconds(7), 2725, 100, 100),
            Sample(t0.AddSeconds(9), 2735, 101, 100),
            Sample(t0.AddSeconds(11), 2728, 100, 100),
            Sample(t0.AddSeconds(13), 2040, 76, 75), // Auslauf: Intervall reicht über das Ende hinaus
        };
        var top = LightLoadClock.PerCore(samples, 1, windows: [window], light: true)[0]!.Value;
        // Vier gültige Messpunkte, je Sensorwert mal 2 geteilt durch die Auslastungssumme: rund 5430 MHz statt 2036 bis 2735.
        Assert.InRange(top, 5400, 5460);
        // Als schwere Last gewertet zählt dasselbe Fenster nicht, und ein Fenster einer anderen Lastart im Intervall verwirft den Messpunkt.
        Assert.Null(LightLoadClock.PerCore(samples, 1, windows: [window], light: false)[0]);
        var other = new LoadWindow([0], false, t0.AddSeconds(6), t0.AddSeconds(8)) { LaunchUtc = t0.AddSeconds(6) };
        Assert.Null(LightLoadClock.PerCore(samples, 1, windows: [window, other], light: true)[0]);
        // Schwere Last: beide Threads rechnen, der Sensorwert bleibt nahezu unverändert; ein Messpunkt mit Lücke im Rechnen fällt weg.
        var heavyWindow = new LoadWindow([0], false, t0.AddSeconds(3), t0.AddSeconds(12)) { LaunchUtc = t0 };
        var heavy = new List<SensorSample>
        {
            Sample(t0.AddSeconds(3), 4900, 198, 99), Sample(t0.AddSeconds(5), 4940, 200, 100), Sample(t0.AddSeconds(7), 4930, 199, 100),
            Sample(t0.AddSeconds(9), 4100, 166, 90), Sample(t0.AddSeconds(11), 4945, 200, 100),
        };
        Assert.InRange(LightLoadClock.PerCore(heavy, 1, windows: [heavyWindow])[0]!.Value, 4935, 4960);
        // Zu wenige gültige Messpunkte: kein Wert statt eines unsicheren.
        Assert.Null(LightLoadClock.PerCore(heavy.Take(3).ToList(), 1, windows: [heavyWindow])[0]);
    }

    [Fact]
    public void Gewinnschwelle_folgt_der_Wiederholstreuung_und_schaltet_sich_bei_zu_grosser_Streuung_ab()
    {
        // Je Kern drei Wiederholungen: Streuung rund 4 MHz.
        double?[][] quiet = [[5000, 4900], [5004, 4896], [4996, 4904]];
        var s = ClockScatter.From(quiet, quiet, 2);
        Assert.InRange(s.HeavySigmaMHz!.Value, 3.9, 4.1);
        Assert.Equal(12, s.CoreGainMHz);  // dreifache Streuung
        Assert.Equal(9, s.MeanGainMHz);   // Mittel aus 2 Kernen: Streuung durch Wurzel 2
        Assert.Equal(12, s.CcdTopGainMHz);
        // Sehr ruhige Messung: Untergrenze 5 MHz.
        double?[][] still = [[5000, 4900], [5001, 4900], [5000, 4901]];
        Assert.Equal(5, ClockScatter.From(still, still, 2).CoreGainMHz);
        // Streuung wie im Probelauf (mehrere hundert MHz): keine Aussage möglich, Kriterium aus statt "kein Gewinn".
        double?[][] wild = [[4768, 5053], [4501, 4900], [4298, 4431]];
        var w = ClockScatter.From(wild, wild, 2);
        Assert.Equal(0, w.CoreGainMHz);
        Assert.Contains(w.Describe(), l => l.Contains("zu gross für eine Aussage") && l.Contains("Kriterium abgeschaltet"));
        // Zu wenige Werte: nicht bestimmbar, ebenfalls aus.
        var none = ClockScatter.From([[null, null], [5000, null]], [], 2);
        Assert.Null(none.HeavySigmaMHz);
        Assert.Equal(0, none.CoreGainMHz);
        Assert.Contains(none.Describe(), l => l.Contains("nicht bestimmbar"));
    }

    [Fact]
    public void Auslastung_je_Kern_wird_als_Hoechstwert_und_als_Summe_der_Threads_gefuehrt()
    {
        var raw = Raw(70);
        raw.AddRange([new("Load", "CPU Core #1", 100), new("Load", "CPU Core #2", 2), new("Load", "CPU Core #3", 40), new("Load", "CPU Core #4", 30)]);
        var s = SensorMapping.Map(DateTime.UtcNow, raw);
        Assert.Equal(2, s.ThreadsPerCore);
        Assert.Equal(102, s.CoreLoadSumPct[0]);
        Assert.Equal(100, s.CoreLoadPct[0]);
        Assert.Equal(70, s.CoreLoadSumPct[1]);
    }

    private static List<SensorValue> Raw(double tctl, double ccd1 = 60, double ccd2 = 55) =>
    [
        new("Temperature", "Core (Tctl/Tdie)", tctl), new("Temperature", "CCD1 (Tdie)", ccd1), new("Temperature", "CCD2 (Tdie)", ccd2),
        new("Temperature", "CCDs Max (Tdie)", Math.Max(ccd1, ccd2)), new("Power", "Package", 180.5), new("Power", "Core #0 (SMU)", 9),
        new("Clock", "Core #0", 5200), new("Clock", "Core #0 (Effective)", 5100), new("Clock", "Core #8", 5650),
        new("Clock", "Core #8 (Effective)", 4900), new("Clock", "Bus Speed", 100), new("Clock", "Cores (Average)", 5300),
        new("Factor", "Core #0", 52), new("Voltage", "Core #0 VID", 1.2), new("Load", "CPU Total", 100),
    ];

    private sealed class FakeSensors(Func<int, IReadOnlyList<SensorValue>> read) : ISensorSource
    {
        public int Reads;
        public bool Disposed;
        public string Description => "Nachbildung";
        public IReadOnlyList<SensorValue> Read() => read(Interlocked.Increment(ref Reads));
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void Rohwerte_werden_den_benoetigten_Groessen_zugeordnet()
    {
        var s = SensorMapping.Map(DateTime.UtcNow, Raw(71.5, 74, 68));
        Assert.Equal(71.5, s.TctlC);
        Assert.Equal(new Dictionary<int, double> { [0] = 74, [1] = 68 }, s.CcdC);
        Assert.Equal(180.5, s.PackageW);
        Assert.Equal(new Dictionary<int, double> { [0] = 5200, [8] = 5650 }, s.CoreClockMHz);
        Assert.Equal(new Dictionary<int, double> { [0] = 5100, [8] = 4900 }, s.CoreEffectiveMHz);
        Assert.Equal(74, s.MaxTemperatureC);
    }

    private static List<SensorValue> RealIdle() => File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "fixtures", "sensoren-nachgebildet", "rohwerte-leerlauf.txt"))
        .Select(l => l.Split("; ")).Select(p => new SensorValue(p[0], p[1], double.Parse(p[2], System.Globalization.CultureInfo.InvariantCulture))).ToList();

    [Fact]
    public void Rohwerte_einer_CPU_mit_16_Kernen_werden_auf_Kerne_ab_0_und_zwei_CCDs_abgebildet()
    {
        var s = SensorMapping.Map(DateTime.UtcNow, RealIdle());
        Assert.Equal(42.3, s.TctlC);
        Assert.Equal(new Dictionary<int, double> { [0] = 31.5, [1] = 29.475 }, s.CcdC);
        Assert.Equal(44.404, s.PackageW);
        Assert.Equal(Enumerable.Range(0, 16), s.CoreClockMHz.Keys);
        Assert.Equal(Enumerable.Range(0, 16), s.CoreEffectiveMHz.Keys);
        Assert.Equal(Enumerable.Range(0, 16), s.CoreLoadPct.Keys);
        Assert.Equal(Enumerable.Range(0, 16), s.CorePowerW.Keys);
        Assert.Equal(3240, s.CoreClockMHz[0]);      // "Core #1"
        Assert.Equal(4932, s.CoreClockMHz[11]);     // "Core #12"
        Assert.Equal(254.7, s.CoreEffectiveMHz[11]);
        Assert.Equal(2.7, s.CoreEffectiveMHz[7]);   // schlafender Kern: wenige MHz effektiv, kein Fehler
        Assert.Equal(1.395, s.CoreLoadPct[0]);       // Threads 1 und 2 -> Kern 0, höherer Wert
        Assert.Equal(3.492, s.CoreLoadPct[11]);      // Threads 23 und 24 -> Kern 11
        Assert.Equal(1.221, s.CorePowerW[11]);
        Assert.Equal(11, SensorSummary.From([s], 0, false, null).BusiestCore);

        var table = SensorView.Table(s, 8);
        Assert.Equal("Temperatur:  Tctl/Tdie 42.3 °C   CCD0 31.5 °C   CCD1 29.5 °C", table[0]);
        Assert.Equal("Leistung:    44 W", table[1]);
        Assert.Equal(2 + 1 + 16 + 1, table.Count);
        Assert.StartsWith("  CCD0    0 ", table[3]);
        Assert.StartsWith("  CCD1    8 ", table[11]);
        Assert.EndsWith("<", table[14]); // Kern 11
        Assert.Contains("aktivster Kern 11 mit 255 MHz effektiv", SensorView.Line(s));
    }

    [Fact]
    public void Unplausible_und_fehlende_Werte_werden_verworfen_statt_erfunden()
    {
        var s = SensorMapping.Map(DateTime.UtcNow,
        [
            new("Temperature", "Core (Tctl/Tdie)", 0), new("Temperature", "CCD1 (Tdie)", 300), new("Temperature", "CCD2 (Tdie)", double.NaN),
            new("Power", "Package", -5), new("Clock", "Core #0", 0), new("Clock", "Core #1", 99999),
        ]);
        Assert.Null(s.TctlC);
        Assert.Empty(s.CcdC);
        Assert.Null(s.PackageW);
        Assert.Empty(s.CoreClockMHz);
        Assert.Null(s.MaxTemperatureC);
        Assert.Null(SensorMapping.Map(DateTime.UtcNow, []).MaxTemperatureC);
    }

    private SensorSummary Record(FakeSensors source, double limit, int untilReads, string? csv = null)
    {
        var r = new SensorRecorder(source, limit, TimeSpan.FromMilliseconds(5), csv);
        r.Start();
        for (var i = 0; i < 2000 && source.Reads < untilReads; i++) Thread.Sleep(2);
        return r.Stop();
    }

    [Fact]
    public void Recorder_bildet_Maxima_und_schreibt_jeden_Messpunkt_in_die_CSV()
    {
        var csv = Path.Combine(_dir, "s.csv");
        var source = new FakeSensors(n => Raw(60 + Math.Min(n, 10)));
        var summary = Record(source, 95, 12, csv);
        Assert.True(summary.Samples >= 12);
        Assert.Equal(70, summary.MaxTctlC);
        Assert.Equal(60, summary.MaxCcdC[0]);
        Assert.Equal(5650, summary.Cores.Single(c => c.Core == 8).MaxClockMHz);
        Assert.Equal(5100, summary.Cores.Single(c => c.Core == 0).AvgEffectiveMHz);
        Assert.Equal(0, summary.BusiestCore);
        Assert.False(summary.ThermalTrip);
        Assert.True(summary.Usable(5));
        var lines = File.ReadAllLines(csv);
        Assert.Equal("zeit_utc;tctl_c;ccd_c;leistung_w;takt_mhz;takt_effektiv_mhz;last_prozent;kernleistung_w;vid_v;art", lines[0]);
        Assert.Equal(summary.Samples, lines.Length - 1);
        Assert.EndsWith(";61.0;0=60.0 1=55.0;180.5;0=5200.0 8=5650.0;0=5100.0 8=4900.0;;0=9.0;0=1.200;raster", lines[1]);
        Assert.Contains("Tctl/Tdie max. 70.0 °C, CCD0 max. 60.0 °C, CCD1 max. 55.0 °C; Leistung max. 18", summary.Describe());
    }

    [Fact]
    public void Uebertemperatur_loest_erst_nach_drei_Messpunkten_in_Folge_aus()
    {
        // Zwei heisse Messpunkte, dann einer darunter, immer im Wechsel: kein Auslösen.
        var flaky = new FakeSensors(n => Raw(n % 3 == 0 ? 80 : 96));
        var r1 = new SensorRecorder(flaky, 95, TimeSpan.FromMilliseconds(2), null);
        r1.Start();
        for (var i = 0; i < 2000 && flaky.Reads < 30; i++) Thread.Sleep(2);
        Assert.Null(r1.AbortReason);
        Assert.False(r1.Stop().ThermalTrip);

        // Ein einzelnes CCD über dem Grenzwert genügt, auch wenn Tctl darunter liegt.
        var hot = new FakeSensors(n => Raw(90, ccd1: n >= 5 ? 97 : 80));
        var r2 = new SensorRecorder(hot, 95, TimeSpan.FromMilliseconds(2), null);
        r2.Start();
        for (var i = 0; i < 2000 && r2.AbortReason is null; i++) Thread.Sleep(2);
        Assert.Contains("95 °C", r2.AbortReason);
        Assert.True(hot.Reads >= 7);
        Assert.True(r2.Stop().ThermalTrip);
    }

    [Fact]
    public void Schnelle_Messung_im_angemeldeten_Fenster_steht_nur_in_der_CSV_und_aendert_Raster_und_Temperaturschutz_nicht()
    {
        var csv = Path.Combine(_dir, "schnell.csv");
        var source = new FakeSensors(_ => Raw(96)); // durchgehend über dem Grenzwert
        var seen = 0;
        var r = new SensorRecorder(source, 95, TimeSpan.FromMilliseconds(1000), csv, onSample: (_, _) => Interlocked.Increment(ref seen));
        Assert.True(r.FastEnabled);
        r.Start();
        var window = r.Fast(TimeSpan.Zero, TimeSpan.FromSeconds(30));
        // Nach gut einer halben Sekunde liegen mehrere schnelle Messpunkte vor, alle heiss, aber die Zeitregel (zwei
        // Messabstände = 2 s) ist noch nicht erfüllt: kein Abbruch allein durch die dichtere Messung.
        for (var i = 0; i < 400 && r.FastSamples < 4; i++) Thread.Sleep(5);
        Assert.True(r.FastSamples >= 4);
        Assert.Null(r.AbortReason);
        r.EndFast(window, TimeSpan.Zero);
        var fastAtEnd = r.FastSamples;
        // Die Zeitregel greift wie bisher nach zwei Messabständen.
        for (var i = 0; i < 1000 && r.AbortReason is null; i++) Thread.Sleep(5);
        Assert.Contains("2 s durchgehend bei oder über 95 °C", r.AbortReason);
        var summary = r.Stop();
        Assert.True(summary.ThermalTrip);
        Assert.True(r.FastSamples <= fastAtEnd + 1); // nach dem Fensterende wird nicht mehr schnell gemessen
        var lines = File.ReadAllLines(csv).Skip(1).ToArray();
        Assert.Equal(summary.Samples, lines.Count(l => l.EndsWith(";raster", StringComparison.Ordinal)));
        Assert.Equal(r.FastSamples, lines.Count(l => l.EndsWith(";schnell", StringComparison.Ordinal)));
        Assert.Equal(summary.Samples, seen); // Anzeige und Auswertung sehen nur das Raster
        Assert.InRange(summary.Samples, 3, 5);
        // Die Nachrechnung der Zuordnung liest aus der Datei ebenfalls nur das Raster.
        Assert.Equal(summary.Samples, CoreMappingCheck.ReadCsv(csv).Count);

        // Ist das Raster selbst schon fein, gibt es keine schnelle Messung.
        var fine = new SensorRecorder(new FakeSensors(_ => Raw(60)), 95, TimeSpan.FromMilliseconds(50), null);
        Assert.False(fine.FastEnabled);
        Assert.Null(fine.Fast(TimeSpan.Zero, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void Lesefehler_und_fehlende_Temperaturen_machen_die_Ueberwachung_unverwertbar_aber_stuerzen_nicht_ab()
    {
        var broken = new FakeSensors(_ => throw new InvalidOperationException("Treiber antwortet nicht"));
        var s = Record(broken, 95, 10);
        Assert.Equal(0, s.Samples);
        Assert.True(s.FailedReads >= 10);
        Assert.Contains("Treiber antwortet nicht", s.LastError);
        Assert.False(s.Usable(1));

        var noTemp = new FakeSensors(_ => [new SensorValue("Power", "Package", 100)]);
        s = Record(noTemp, 95, 10);
        Assert.True(s.Samples >= 10);
        Assert.False(s.Usable(1));
        Assert.Contains("Tctl/Tdie nicht gelesen", s.Describe());

        // Fällt die Quelle mittendrin aus, ist die Überwachung ebenfalls nicht verwertbar.
        var dies = new FakeSensors(n => n <= 10 ? Raw(60) : throw new IOException("weg"));
        s = Record(dies, 95, 30);
        Assert.False(s.Usable(5));
    }

    [Fact]
    public void Vorhandene_Sensor_CSV_wird_nicht_ueberschrieben()
    {
        var csv = Path.Combine(_dir, "alt.csv");
        File.WriteAllText(csv, "alt");
        var s = Record(new FakeSensors(_ => Raw(60)), 95, 5, csv);
        Assert.Equal("alt", File.ReadAllText(csv));
        Assert.Contains("nicht schreibbar", s.LastError);
        Assert.True(s.Samples >= 5); // Messung läuft trotzdem
    }

    // ---- Abbruch eines echten Prozesses ----

    [Fact]
    public void Abbruchanforderung_beendet_den_laufenden_Testprozess_samt_Kindprozess()
    {
        if (OperatingSystem.IsWindows()) return;
        var yc = Path.Combine(_dir, "yc");
        Directory.CreateDirectory(Path.Combine(yc, "Binaries"));
        var bin = Path.Combine(yc, "Binaries", "fake.sh");
        var pidFile = Path.Combine(_dir, "kind.pid");
        File.WriteAllText(bin, $"#!/bin/sh\nsleep 300 &\necho $! > '{pidFile}'\nwait\n");
        File.SetUnixFileMode(bin, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var polls = 0;
        var adapter = new YCruncherStressAdapter(new YCruncherLauncher(yc), bin, Path.Combine(_dir, "run"), "abort", sleep: _ => { });
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var r = adapter.Run(1, 1, new StressRequest { LogicalCpus = [0, 1], SecondsTotal = 60, SecondsPerTest = 20, TotalMemoryBytes = 1L << 30 },
            () => ++polls >= 4 ? "Temperatur zu hoch" : null);
        Assert.Equal(OutcomeKind.ThermalAbort, r.Observation.Kind);
        Assert.Contains("Temperatur zu hoch", r.Observation.Detail);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), "Abbruch kam nicht zeitnah");
        var pid = File.ReadAllText(pidFile).Trim();
        var alive = true;
        for (var i = 0; i < 50 && alive; i++)
        {
            var stat = $"/proc/{pid}/stat";
            alive = File.Exists(stat) && !File.ReadAllText(stat).Contains(") Z ", StringComparison.Ordinal);
            if (alive) Thread.Sleep(100);
        }
        Assert.False(alive, "Kindprozess läuft noch");
    }

    // ---- Einbindung in den Probelauf ----

    private sealed class Smu(Action? onCall = null) : ICommandRunner
    {
        public CommandResult Run(string executable, IReadOnlyList<string> arguments, TimeSpan timeout)
        {
            onCall?.Invoke();
            return new(0, "Current PBO offsets:\n" + string.Join(",", Enumerable.Repeat("0", 16)) + "\n", "");
        }
    }

    private sealed class Launcher(Func<YCruncherInvocation, YCruncherProcessResult> run) : IYCruncherLauncher
    {
        public int Calls;
        public YCruncherProcessResult Run(YCruncherInvocation inv)
        {
            Calls++;
            return run(inv);
        }
        public IReadOnlyList<string> RunningInstances() => [];
    }

    private static YCruncherProcessResult PassAfter(YCruncherInvocation inv, int waitMs)
    {
        // Wartet wie ein laufender Test und reagiert auf die Abbruchanforderung.
        for (var t = 0; t < waitMs; t += 5)
        {
            if (inv.AbortReason?.Invoke() is { } reason) return new YCruncherProcessResult(null, false, true, null, 1, "", "", [], reason);
            Thread.Sleep(5);
        }
        File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", "stress-check-nachgebildet", "stress_trial-0002_attempt-01.log"), inv.LogPath);
        return new YCruncherProcessResult(0, false, true, null, 60.7, "", "", []);
    }

    private (bool Ok, string Output, Launcher Launcher, string Dir) RunCheck(ISensorSource sensors, int waitMs = 150, Action? onSmu = null)
    {
        var dir = Path.Combine(_dir, Guid.NewGuid().ToString("N"));
        var launcher = new Launcher(inv => PassAfter(inv, waitMs));
        var steps = StressCheck.Plan(new StressCheckOptions { SecondsAllCore = 0, Cores = [0] }); // 60 s, Kern 0
        var output = new StringWriter();
        var adapter = new YCruncherStressAdapter(launcher, "x", dir, "s", sleep: _ => { });
        // Intervall 10 s nominal je Messpunkt würde 3 Messpunkte verlangen; hier 5 ms Takt, erwartet werden 60/0.005/2 gekappt.
        var ok = new StressCheck(adapter, new Smu(onSmu), "cli", sensors: sensors, temperatureLimitC: 95,
            sensorInterval: TimeSpan.FromSeconds(10), sensorDirectory: dir).Run(steps, output);
        return (ok, output.ToString(), launcher, dir);
    }

    [Fact]
    public void Probelauf_ohne_lesbare_Sensoren_startet_keinen_Lasttest()
    {
        var (ok, output, launcher, _) = RunCheck(new FakeSensors(_ => throw new InvalidOperationException("kein Treiber")));
        Assert.False(ok);
        Assert.Equal(0, launcher.Calls);
        Assert.Contains("Sensoren nicht lesbar", output);

        (ok, output, launcher, _) = RunCheck(new FakeSensors(_ => [new SensorValue("Power", "Package", 50)]));
        Assert.False(ok);
        Assert.Equal(0, launcher.Calls);
        Assert.Contains("keine plausible CPU-Temperatur", output);

        (ok, output, launcher, _) = RunCheck(new FakeSensors(_ => Raw(96)));
        Assert.False(ok);
        Assert.Equal(0, launcher.Calls);
        Assert.Contains("schon vor dem Test am Grenzwert", output);
    }

    [Fact]
    public void Probelauf_bricht_bei_Uebertemperatur_ab_und_wertet_den_Schritt_nicht_als_bestanden()
    {
        // Vor dem Test kühl (2 Probeablesungen), im Test heiss.
        var sensors = new FakeSensors(n => Raw(n <= 2 ? 50 : 97));
        var dir = Path.Combine(_dir, "hot");
        var launcher = new Launcher(inv => PassAfter(inv, 5000));
        var output = new StringWriter();
        var adapter = new YCruncherStressAdapter(launcher, "x", dir, "s", sleep: _ => { });
        var ok = new StressCheck(adapter, new Smu(), "cli", sensors: sensors, sensorInterval: TimeSpan.FromMilliseconds(5), sensorDirectory: dir, liveEverySamples: 1)
            .Run(StressCheck.Plan(new StressCheckOptions { SecondsAllCore = 0, Cores = [0, 8] }), output);
        Assert.False(ok);
        Assert.Equal(1, launcher.Calls); // zweiter Schritt läuft nicht mehr
        Assert.Contains("TEMPERATURABBRUCH", output.ToString());
        Assert.Contains("max. 97.0 °C", output.ToString());
        Assert.Contains("Tctl/Tdie  97.0 °C", output.ToString()); // Zwischenstand während der Last
        Assert.True(File.Exists(Path.Combine(dir, "sensoren_schritt-01.csv")));
    }

    [Fact]
    public void Probelauf_mit_Sensoren_besteht_und_liest_nie_gleichzeitig_mit_der_SMU_CLI()
    {
        var reading = 0;
        var overlap = false;
        var sensors = new FakeSensors(_ =>
        {
            Interlocked.Increment(ref reading);
            Thread.Sleep(1);
            Interlocked.Decrement(ref reading);
            return Raw(70);
        });
        var dir = Path.Combine(_dir, "ok");
        var launcher = new Launcher(inv => PassAfter(inv, 150));
        var output = new StringWriter();
        var adapter = new YCruncherStressAdapter(launcher, "x", dir, "s", sleep: _ => { });
        var smu = new Smu(() =>
        {
            for (var i = 0; i < 20; i++)
            {
                if (Volatile.Read(ref reading) != 0) overlap = true;
                Thread.Sleep(1);
            }
        });
        var ok = new StressCheck(adapter, smu, "cli", sensors: sensors, sensorInterval: TimeSpan.FromMilliseconds(5), sensorDirectory: dir)
            .Run(StressCheck.Plan(new StressCheckOptions { SecondsAllCore = 0, Cores = [0] }), output);
        // 60 s Sollzeit bei 5 ms Takt verlangt mehr Messpunkte, als in 150 ms entstehen: nicht verwertbar, also nicht bestanden.
        Assert.False(ok);
        Assert.Contains("Sensorüberwachung nicht verwertbar", output.ToString());
        Assert.False(overlap, "Sensorabfrage lief gleichzeitig mit der SMU-CLI");

        // Läuft der Test so lange wie angefordert (1 s bei 20 ms Abstand), entstehen genug Messpunkte: bestanden.
        sensors = new FakeSensors(_ => Raw(70));
        dir = Path.Combine(_dir, "ok2");
        launcher = new Launcher(inv => PassAfter(inv, 1100));
        output = new StringWriter();
        adapter = new YCruncherStressAdapter(launcher, "x", dir, "s", sleep: _ => { });
        ok = new StressCheck(adapter, new Smu(), "cli", sensors: sensors, sensorInterval: TimeSpan.FromMilliseconds(20), sensorDirectory: dir)
            .Run(StressCheck.Plan(new StressCheckOptions { SecondsAllCore = 0, Cores = [0], SecondsPerCore = 1 }), output);
        Assert.True(ok, output.ToString());
        Assert.Contains("Tctl/Tdie max. 70.0 °C", output.ToString());
        Assert.Contains("Kernbindung laut Sensoren: Kern 0 hat am meisten gearbeitet, wie angefordert.", output.ToString());
    }

    [Fact]
    public void Kommandozeile_meldet_unter_Linux_fehlende_Sensoren_ohne_Absturz()
    {
        if (OperatingSystem.IsWindows()) return;
        Assert.Equal(3, Program.Main(["sensors"]));
        Assert.Equal(2, Program.Main(["sensors", "--samples", "0"]));
    }
}
