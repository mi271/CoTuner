using System.Text;
using System.Text.RegularExpressions;
using CoTuner.Core;
using CoTuner.Preflight;

namespace CoTuner.Tests;

/// <summary>
/// Kurzer Suchlauf gegen eine vollständig nachgebildete Umgebung: CPU mit CO-Registern, Lasttest, Sensoren
/// (VID hängt vom CO-Wert des tatsächlich belasteten Kerns ab) und Ereignisprotokoll.
/// </summary>
[Collection("Konsolenausgabe")] // leitet Console.Out um; gilt für den ganzen Prozess, daher nie gleichzeitig
public sealed class SearchRunTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cotuner-tune-").FullName;
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class Freeze() : ProcessDeathSimulation("Rechner eingefroren");

    private sealed class World : ICommandRunner, ISmuSingleCoreWriter, IYCruncherLauncher, ISensorSource, IEventLogQuery, IPlatformPort
    {
        /// <summary>Aufbau der nachgebildeten CPU; ohne Angabe 2 CCDs mit je 8 Kernen und SMT.</summary>
        public CpuLayout Layout { get; }
        /// <summary>Taktgrenze nach dem Einschalten (je Modell verschieden).</summary>
        public int BootBoost { get; }

        public World(CpuLayout? layout = null, int bootBoost = 5750)
        {
            Layout = layout ?? CpuLayout.Default;
            BootBoost = Boost = bootBoost;
            Offsets = new int[Layout.CoreCount];
            _physical = new int[Layout.CoreCount];
        }

        // Taktgrenze und Curve Shaper der nachgebildeten CPU; nach dem Ausschalten wieder auf den Ausgangswerten.
        public int Boost;
        public int[] Shaper = new int[5];
        public List<PlatformSettings> PlatformWrites { get; } = [];
        public Func<World, bool> PlatformError = _ => false;
        public Func<World, bool> PlatformFreeze = _ => false;
        /// <summary>Einfrieren beim kurzen Aufwecken eines einzelnen Kerns in der Leerlaufphase.</summary>
        public Func<World, bool> IdleFreeze = _ => false;
        public List<string> Binaries { get; } = [];

        /// <summary>Ausgangswert der Taktgrenze, den der Lauf dem Schreibweg vor dem ersten Schreiben nennen muss.</summary>
        public int? Anchored { get; private set; }
        void IPlatformPort.Anchor(PlatformSettings start) => Anchored = start.BoostLimitMHz;

        PlatformSettings IPlatformPort.Read()
        {
            Assert.False(Busy, "Zugriff auf Taktgrenze und Curve Shaper während eines Lasttests");
            return new PlatformSettings(Boost, (int[])Shaper.Clone());
        }

        void IPlatformPort.Write(PlatformSettings settings)
        {
            Assert.False(Busy, "Schreibzugriff auf Taktgrenze und Curve Shaper während eines Lasttests");
            Assert.True(Anchored is { } start && CoTuner.Zen.ZenPlatformPort.IsBoostAllowed(settings.BoostLimitMHz, start), "Schreiben ohne festgelegten Ausgangswert oder außerhalb des Bereichs");
            for (var t = 0; t < 5; t++) Assert.True(CoTuner.Zen.ZenPlatformPort.IsShaperAllowed(t, settings.Shaper[t]));
            PlatformWrites.Add(settings);
            Boost = settings.BoostLimitMHz;
            Shaper = (int[])settings.Shaper.Clone();
        }

        public int[] Offsets;
        public List<(int Core, int Offset)> Writes { get; } = [];
        public List<string> Loads { get; } = [];
        /// <summary>Welchen Kern die SMU tatsächlich trifft, wenn "Kern k" geschrieben wird.</summary>
        public Func<int, int> SmuTarget = k => k;
        /// <summary>Instabil, sobald ein belasteter Kern diesen Wert erreicht oder unterschreitet.</summary>
        public Dictionary<int, int> ErrorAt = new();
        public Dictionary<int, int> FreezeAt = new();
        /// <summary>Rechenfehler nur unter Teillast: der Prozess rechnet auf diesem Kern, aber nicht auf allen Kernen.</summary>
        public Dictionary<int, int> PartialErrorAt = new();
        public Func<int[], int[], bool> ErrorWhen = (_, _) => false;
        /// <summary>Einfrieren beim Start einer Last: Kerne dieser Last, tatsächliche CO-Werte.</summary>
        public Func<int[], int[], bool> FreezeWhen = (_, _) => false;
        public bool ClockFollowsOffset = true;
        /// <summary>Takt eines belasteten Kerns bei CO 0, bevor die Taktgrenze begrenzt.</summary>
        public int ClockBase = 4800;
        public string? AbortAfterLoads;
        public int LoadMs = 300;
        public bool Busy => _running > 0;
        public int MaxParallel;
        public int MsPerSecond;       // > 0: Lastdauer folgt SecondsTotal der Konfiguration
        private int _running;
        private readonly object _sync = new();
        private readonly List<int[]> _active = [];
        private int[] Loaded { get { lock (_sync) return _active.SelectMany(a => a).ToArray(); } }
        private readonly int[] _physical; // tatsächlicher Zustand je physischem Kern

        public CommandResult Run(string executable, IReadOnlyList<string> arguments, TimeSpan timeout)
        {
            RyzenSmuCliContract.EnsureReadOnly(arguments);
            Assert.False(Busy, "SMU-Zugriff während eines Lasttests");
            return new CommandResult(0, "Current PBO offsets:\n" + string.Join(",", Offsets) + "\n", "");
        }

        public CommandResult SetSingleCore(string executable, int core, int offset)
        {
            Assert.False(Busy, "Schreibzugriff während eines Lasttests");
            if (!SmuSingleCoreWriter.IsAllowed(core, offset)) throw new GuardViolationException("nicht freigegeben");
            Writes.Add((core, offset));
            Offsets[core] = offset;
            _physical[SmuTarget(core)] = offset;
            return new CommandResult(0, "", "");
        }

        public void Reboot()
        {
            Array.Clear(Offsets);
            Array.Clear(_physical);
            Boost = BootBoost;
            Array.Clear(Shaper);
            lock (_sync) _active.Clear();
            _running = 0;
        }

        public IReadOnlyList<string> RunningInstances() => [];

        public YCruncherProcessResult Run(YCruncherInvocation inv)
        {
            var cpus = Regex.Match(File.ReadAllText(inv.ConfigPath), @"LogicalCores : \[([0-9 ]+)\]").Groups[1].Value
                .Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray();
            Assert.All(cpus, c => Assert.InRange(c, 0, Layout.LogicalProcessors - 1));
            var cores = cpus.Select(c => c / Layout.ThreadsPerCore).Distinct().ToArray();
            var config = File.ReadAllText(inv.ConfigPath);
            var ms = MsPerSecond > 0 ? MsPerSecond * int.Parse(Regex.Match(config, @"SecondsTotal : (\d+)").Groups[1].Value) : LoadMs;
            lock (_sync)
            {
                Loads.Add($"[{string.Join(" ", cores)}] bei {string.Join(",", Offsets)}");
                Assert.False(_active.Any(a => a.Intersect(cores).Any()), "zwei Lastprozesse auf demselben Kern");
                _active.Add(cores);
                MaxParallel = Math.Max(MaxParallel, _active.Sum(a => a.Length));
            }
            Interlocked.Increment(ref _running);
            try
            {
                if (cores.Any(c => FreezeAt.TryGetValue(c, out var f) && _physical[c] <= f) || PlatformFreeze(this) || FreezeWhen(cores, _physical)
                    || (inv.BinaryPath == "leicht" && cpus.Length == 1 && IdleFreeze(this))) throw new Freeze();
                lock (_sync) Binaries.Add($"{inv.BinaryPath}:{cpus.Length}");
                var all = Loaded;
                var until = Environment.TickCount64 + ms;
                while (Environment.TickCount64 < until)
                {
                    if (inv.AbortReason?.Invoke() is { } reason) return new YCruncherProcessResult(null, false, true, null, 1, "", "", [], reason);
                    Thread.Sleep(5);
                }
                var failed = cores.Any(c => ErrorAt.TryGetValue(c, out var e) && _physical[c] <= e) || ErrorWhen(all, _physical) || PlatformError(this)
                             || (cores.Length < Layout.CoreCount && cores.Any(c => PartialErrorAt.TryGetValue(c, out var e) && _physical[c] <= e));
                var sb = new StringBuilder("\r\nComponent Stress Tester\r\n\r\n  0   Start Stress-Testing!\r\n\r\n\r\nAllocating Memory...\r\n");
                foreach (var c in cpus) sb.Append($"  Core {c,3}:   512 MiB  node 0 (100%)\r\n");
                sb.Append("\r\nIteration: 0  Total Elapsed Time: 1.2 seconds  ( 0.020 minutes )\r\n");
                sb.Append(failed
                    ? "Running N63: Failed  Test Speed:  1.11 * 10^10  bits / sec\r\nErrors encountered. Stopping test...\r\n"
                    : "Running N63: Passed  Test Speed:  1.11 * 10^10  bits / sec\r\n\r\nTest Finished. Waiting for threads to terminate...\r\n");
                File.WriteAllText(inv.LogPath, sb.ToString());
                return new YCruncherProcessResult(failed ? 1 : 0, false, true, null, 60, "", "", []);
            }
            finally
            {
                lock (_sync) _active.Remove(cores);
                Interlocked.Decrement(ref _running);
                if (AbortAfterLoads is not null && Loads.Count >= 8) Cancel = AbortAfterLoads;
            }
        }

        public string? Cancel;
        public string Description => "Nachbildung";
        public void Dispose() { }

        public IReadOnlyList<SensorValue> Read()
        {
            var loaded = Loaded;
            var raw = new List<SensorValue> { new("Temperature", "Core (Tctl/Tdie)", 70), new("Temperature", "CCD1 (Tdie)", 68), new("Power", "Package", 120) };
            if (Layout.CcdCount > 1) raw.Add(new("Temperature", "CCD2 (Tdie)", 60));
            for (var k = 0; k < Layout.CoreCount; k++)
            {
                var on = loaded.Contains(k);
                raw.Add(new("Clock", $"Core #{k + 1}", 5200));
                raw.Add(new("Clock", $"Core #{k + 1} (Effective)", on ? Math.Min(Boost - 850, ClockBase - (ClockFollowsOffset ? 10 * _physical[k] : 0) - 20 * Shaper[3]) : 5));
                raw.Add(new("Power", $"Core #{k + 1} (SMU)", on ? 12 : 0.1));
                raw.Add(new("Voltage", $"Core #{k + 1} VID", on ? 0.45 : 0.33));
                raw.Add(new("Load", $"CPU Core #{Layout.ThreadsPerCore * k + 1}", on ? 100 : 1));
                if (Layout.ThreadsPerCore > 1) raw.Add(new("Load", $"CPU Core #{2 * k + 2}", on ? 100 : 0));
            }
            return raw;
        }

        public List<string> WheaXml { get; } = [];
        public CommandResult Query(bool wheaOnly, DateTime sinceUtc, int maxEvents) => new(0, wheaOnly
            ? "<Events></Events>"
            : "<Events><Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><Provider Name='Service Control Manager'/><EventID>7036</EventID><Level>4</Level><TimeCreated SystemTime='2000-01-10T06:00:00.1234567Z'/><Channel>System</Channel></System><EventData></EventData></Event></Events>", "");
    }

    private (bool Ok, string Output) Execute(World w, SearchPlan? plan, string? dir = null, bool? stopAtNoGain = null, IRunView? view = null, bool precheck = false, PlatformRequest request = PlatformRequest.None)
    {
        dir ??= Path.Combine(_dir, "lauf");
        var output = new StringWriter();
        var whea = new WheaMonitor(w);
        var smu = new CliSmuPort(w, w, "cli", w.Layout.CoreCount);
        var n = Directory.Exists(dir) ? Directory.GetFiles(dir, "*.cfg").Length : 0;
        var run = new SearchRun(dir, smu, () => new MonitoredLoad(
            new YCruncherStressAdapter(w, "x", dir, "t" + n, sleep: _ => { }, lightBinaryPath: "leicht"), whea, w, 95, dir, output, w.Layout.CoreCount,
            sensorInterval: TimeSpan.FromMilliseconds(15), liveEverySamples: 0, externalAbort: () => w.Cancel, coresPerCcd: w.Layout.CoresPerCcd, pause: _ => Thread.Sleep(1), millisecondsPerProfileSecond: w.MsPerSecond > 0 ? w.MsPerSecond : 1, threadsPerCore: w.Layout.ThreadsPerCore), whea, w, output, "test", platform: w, view: view);
        var ok = run.Execute(plan, stopAtNoGain: stopAtNoGain, precheck: precheck, request: request);
        return (ok, output.ToString());
    }

    private static readonly SearchPlan Plan = new() { Minutes = 1, MappingSeconds = 30 };

    private sealed class LoadedView : IRunView
    {
        public readonly List<string> Seen = [];
        public void Stage(string title) { }
        public void TestStarted(TrialSpec trial, string description, int totalSeconds) { }
        public void Part(string part) { }
        public void Sample(SensorSample sample) { }
        public void TestFinished(TrialSpec trial, Observation observation) { }
        public void Message(string text, Tone tone) { }
        public void CoState(TunerState state) { }
        public void PlatformState(PlatformState state) { }
        public void Loaded(IReadOnlyCollection<int> cores) { lock (Seen) Seen.Add(string.Join(",", cores)); }
        public readonly List<string> Failed = [];
        public void CoreFailed(int core, int value) { lock (Failed) Failed.Add($"{core}:{value}"); }
    }

    [Fact]
    public void Die_Anzeige_erfaehrt_aus_der_laufenden_Laststufe_auf_welchen_Kernen_gerade_Last_laeuft()
    {
        var w = new World { LoadMs = 30, MsPerSecond = 2 };
        var view = new LoadedView();
        var dir = Path.Combine(_dir, "last");
        Directory.CreateDirectory(dir);
        var load = new MonitoredLoad(new YCruncherStressAdapter(w, "x", dir, "t", sleep: _ => { }, lightBinaryPath: "leicht"), new WheaMonitor(w), w, 95, dir, new StringWriter(),
            sensorInterval: TimeSpan.FromMilliseconds(15), liveEverySamples: 0, pause: _ => Thread.Sleep(1), millisecondsPerProfileSecond: 2, view: view);
        // Vortest: acht Stufen, je ein Kernpaar unter Last, dazwischen Pause.
        var staged = load.RunStages(1, LoadChangeProfile.PretestStages(16, 8));
        Assert.True(staged.Observation.IsPass, staged.Observation.Kind + " " + staged.Observation.Detail);
        var pairs = Enumerable.Range(0, 8).Select(k => $"{k},{k + 8}").ToList();
        Assert.Equal(pairs, view.Seen.Where(x => x.Length > 0));
        Assert.Equal(8, view.Seen.Count(x => x.Length == 0)); // nach jeder Stufe: keine Last
        Assert.Equal("", view.Seen[^1]);
        // Volllast: alle Kerne, danach wieder keiner. Einzelkernlast: nur dieser Kern.
        view.Seen.Clear();
        var full = load.Run(2, null, 60);
        Assert.True(full.Observation.IsPass, full.Observation.Kind + " " + full.Observation.Detail);
        Assert.Equal(new[] { string.Join(",", Enumerable.Range(0, 16)), "" }, view.Seen);
        view.Seen.Clear();
        Assert.True(load.Run(3, 5, 60).Observation.IsPass);
        Assert.Equal(new[] { "5", "" }, view.Seen);
    }

    private static void AssertScope(World w)
    {
        // Umfang des kurzen Suchlaufs: nur Kern 0 und 8, nur 5er-Stufen bis -20; alle anderen Kerne nie verändert.
        Assert.All(w.Writes, x => Assert.Contains(x.Core, new[] { 0, 8 }));
        Assert.All(w.Writes, x => Assert.Contains(x.Offset, new[] { 0, -5, -10, -15, -20 }));
        Assert.All(w.Offsets, v => Assert.Equal(0, v));
    }

    [Fact]
    public void Stabiler_Lauf_bestaetigt_Zuordnung_erreicht_minus_20_und_endet_auf_null()
    {
        var w = new World();
        var (ok, output) = Execute(w, Plan);
        Assert.True(ok, output);
        Assert.True(output.Contains("Kernzuordnung bestätigt."), output);
        Assert.Contains("Alle Kerne stehen auf 0.", output);
        Assert.Equal(6 + 14, w.Loads.Count);
        AssertScope(w);
        var state = new FileCheckpointStore(Path.Combine(_dir, "lauf", "checkpoint.json")).Load()!;
        Assert.Equal(Phase.Done, state.Phase);
        Assert.Equal(-20, state.FinalOffsets![0]);
        Assert.Equal(-20, state.FinalOffsets[8]);
        Assert.Equal(14, state.FinalOffsets.Count(v => v == 0));
        // Einzelkerntests belasten genau den geänderten Kern, mit allen anderen auf bestätigten Werten.
        Assert.Contains("[0] bei -5,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0", w.Loads);
        Assert.Contains("[8] bei -5,0,0,0,0,0,0,0,-5,0,0,0,0,0,0,0", w.Loads);
        Assert.True(File.Exists(Path.Combine(_dir, "lauf", "events.jsonl")));
        Assert.Equal(20, Directory.GetFiles(Path.Combine(_dir, "lauf"), "sensoren_test-*.csv").Length);
    }

    [Fact]
    public void Rechenfehler_eines_Kerns_laesst_ihn_auf_der_letzten_bestandenen_Stufe_ohne_Zwischenwerte()
    {
        var w = new World { ErrorAt = { [8] = -15 } };
        var (ok, output) = Execute(w, Plan);
        Assert.True(ok, output);
        AssertScope(w);
        var state = new FileCheckpointStore(Path.Combine(_dir, "lauf", "checkpoint.json")).Load()!;
        Assert.Equal(-20, state.FinalOffsets![0]);
        Assert.Equal(-10, state.FinalOffsets[8]);
        Assert.Contains(-15, state.Cores[8].Failed);
    }

    [Fact]
    public void Einfrieren_und_Fortsetzen_wertet_den_laufenden_Kandidaten_als_fehlgeschlagen_und_setzt_ihn_nie_wieder()
    {
        var w = new World { FreezeAt = { [0] = -15 } };
        var (ok, output) = Execute(w, Plan);
        Assert.False(ok);
        var checkpoint = new FileCheckpointStore(Path.Combine(_dir, "lauf", "checkpoint.json"));
        var frozen = checkpoint.Load()!;
        Assert.NotNull(frozen.InFlight); // stand vor dem Schreiben auf dem Datenträger
        Assert.Equal(-15, frozen.InFlight!.Candidate);
        var eventsBefore = File.ReadAllLines(Path.Combine(_dir, "lauf", "events.jsonl"));
        Assert.Contains("trial_started", eventsBefore[^2] + eventsBefore[^1]);

        w.Reboot();
        var writesBefore = w.Writes.Count;
        (ok, output) = Execute(w, null);
        Assert.True(ok, output);
        Assert.Contains("Fortsetzen eines begonnenen Laufs.", output);
        Assert.DoesNotContain("Zuordnung, Phase", output); // die Zuordnungsprüfung läuft nicht noch einmal
        AssertScope(w);
        Assert.DoesNotContain(w.Writes.Skip(writesBefore), x => x == (0, -15) || x == (0, -20));
        var state = checkpoint.Load()!;
        Assert.Equal(Phase.Done, state.Phase);
        Assert.Equal(1, state.SystemCrashes);
        Assert.Equal(-10, state.FinalOffsets![0]);
        Assert.Equal(-20, state.FinalOffsets[8]);
    }

    [Fact]
    public void Trifft_die_SMU_einen_anderen_Kern_ist_die_Zuordnung_nicht_bestaetigt_und_die_Suche_beginnt_nicht()
    {
        foreach (var target in new Func<int, int>[] { k => k == 0 ? 8 : k == 8 ? 0 : k, k => k == 8 ? 3 : k })
        {
            var w = new World { SmuTarget = target };
            var dir = Path.Combine(_dir, Guid.NewGuid().ToString("N"));
            var (ok, output) = Execute(w, Plan, dir);
            Assert.False(ok);
            Assert.True(output.Contains("Zuordnung NICHT bestätigt"), output);
            Assert.Contains("Die Suche beginnt nicht", output);
            Assert.Equal(6, w.Loads.Count);
            Assert.False(File.Exists(Path.Combine(dir, "checkpoint.json")));
            AssertScope(w);
            Assert.All(w.Writes, x => Assert.Contains(x.Offset, new[] { 0, -10 }));
        }
    }

    [Fact]
    public void Ohne_Taktgewinn_ist_die_Zuordnung_nicht_bestaetigt()
    {
        var w = new World { ClockFollowsOffset = false };
        var dir = Path.Combine(_dir, Guid.NewGuid().ToString("N"));
        var (ok, output) = Execute(w, Plan, dir);
        Assert.False(ok);
        Assert.Contains("Zuordnung NICHT bestätigt", output);
        Assert.Equal(6, w.Loads.Count);
        AssertScope(w);
        // Fehler bis 0.21.0: Das Fortsetzen eines solchen Laufs begann die Suche trotzdem. Jetzt: kein Lasttest, kein Schreibzugriff über das Zurückstellen hinaus.
        var (loads, writes) = (w.Loads.Count, w.Writes.Count(x => x.Offset != 0));
        var (resumed, text) = Execute(w, null, dir);
        Assert.False(resumed);
        Assert.Contains("Die Kernzuordnung dieses Laufs ist NICHT bestätigt", text);
        Assert.Contains("Er wird nicht fortgesetzt. Bitte einen neuen Suchlauf starten.", text);
        Assert.DoesNotContain("Die Suche beginnt.", text);
        Assert.Equal(loads, w.Loads.Count);
        Assert.Equal(writes, w.Writes.Count(x => x.Offset != 0));
        Assert.False(File.Exists(Path.Combine(dir, "checkpoint.json")));
    }

    [Fact]
    public void Mit_Lastwechseln_laufen_Schichten_gleichzeitig_und_ein_Fehler_nur_unter_Teillast_wird_gefunden()
    {
        var plan = Plan with { Minutes = 2, LoadStyle = LoadStyle.Mixed, Floor = -5, MappingProbeOffset = -5 };
        var w = new World { LoadMs = 150, MsPerSecond = 12 };
        var (ok, output) = Execute(w, plan);
        Assert.True(ok, output);
        Assert.Contains("Lastschichten bestanden", output);
        Assert.Equal(16, w.MaxParallel); // Schichten haben sich zu Volllast überlagert
        AssertScope(w);

        // Kern 8 rechnet bei -5 nur falsch, wenn genau die Kerne 8 und 9 belastet sind (Teillast): Dauerlast findet das nicht.
        w = new World { LoadMs = 150, MsPerSecond = 12, ErrorWhen = (loaded, physical) => loaded.OrderBy(c => c).SequenceEqual(new[] { 8, 9 }) && physical[8] <= -5 };
        var dir = Path.Combine(_dir, "zwei");
        (ok, output) = Execute(w, plan, dir);
        Assert.True(ok, output);
        var state = new FileCheckpointStore(Path.Combine(dir, "checkpoint.json")).Load()!;
        Assert.Equal(-5, state.FinalOffsets![0]);
        Assert.Equal(0, state.FinalOffsets[8]);
        Assert.Contains(-5, state.Cores[8].Failed);
        AssertScope(w);
    }

    [Fact]
    public void Stufenprofile_enthalten_alle_Uebergaenge_zwischen_Leerlauf_Teillast_und_Volllast()
    {
        var all = LoadChangeProfile.StagesForAllCores(600);
        Assert.All(all, st => Assert.Empty(st.Validate(16)));
        Assert.True(LoadChangeProfile.NominalSeconds(all) >= 600);
        // Zuerst die Kurzlasten: jeder Kern genau einmal je Zyklus in einer Zweiergruppe aus beiden CCDs.
        Assert.All(all.Take(8), st => { Assert.Equal("2", st.Levels()); Assert.Equal(LoadChangeProfile.MeasureSeconds, st.Seconds); });
        Assert.Equal(Enumerable.Range(0, 16), all.Take(8).SelectMany(st => st.Layers[0].Cores).OrderBy(c => c));
        Assert.All(all.Take(8), st => Assert.All(st.Layers, l => Assert.False(l.Light)));
        // Danach dieselben Paare unter leichter Last: ein skalarer Test, damit die Kerne nahe an die Taktgrenze kommen.
        Assert.All(all.Skip(8).Take(8), st => { Assert.Equal("2", st.Levels()); Assert.True(st.Layers[0].Light); Assert.Equal("BKT", st.Layers[0].Test); });
        Assert.Equal(Enumerable.Range(0, 16), all.Skip(8).Take(8).SelectMany(st => st.Layers[0].Cores).OrderBy(c => c));
        Assert.Equal("1>2>4>8>16>8>4>2>1", all[16].Levels());   // Treppe ohne Leerlauf dazwischen
        Assert.Equal("16", all[17].Levels());                   // Leerlauf, Volllast, Leerlauf
        Assert.Equal("4>16>4", all[18].Levels());               // Teillast, Volllast, Teillast
        Assert.Equal("16>8", all[19].Levels());                 // Volllast, Teillast, Leerlauf
        // Die großen Folgen wechseln je Test die Reihenfolge, damit auch kurze Tests jede einmal enthalten.
        Assert.Equal("16", LoadChangeProfile.StagesForAllCores(600, rotate: 1)[16].Levels());
        // Leerlaufphase: fast nur Leerlauf, alle 15 s ein kurzes Aufwecken auf wechselnden Kernen.
        var idle = LoadChangeProfile.IdleStages(120);
        Assert.Equal(8, idle.Count);
        Assert.All(idle, st => { Assert.Equal(2, st.Seconds); Assert.Equal(13, st.PauseSeconds); Assert.True(st.Layers[0].Light); Assert.Single(st.Layers[0].Cores); });
        Assert.Equal(8, idle.Select(st => st.Layers[0].Cores[0]).Distinct().Count());
        Assert.Equal(all.Select(s => s.Label + s.Levels()), LoadChangeProfile.StagesForAllCores(600).Select(s => s.Label + s.Levels()));
        // Über die Zyklen ist jeder Kern von CCD0 einmal die erste, allein belastete Stufe.
        var first = LoadChangeProfile.StagesForAllCores(4000).Where(s => s.Label == "Treppe auf und ab").Select(s => s.Layers[0].Cores[0]).Distinct().ToList();
        Assert.Equal(Enumerable.Range(0, 8), first.OrderBy(c => c));

        var one = LoadChangeProfile.StagesForCore(11, 300);
        Assert.All(one, st => Assert.Empty(st.Validate(16)));
        Assert.Equal("1>2>8>16>8>2>1", one[0].Levels());
        Assert.All(one, st => Assert.Contains(st.Layers, l => l.Cores.Contains(11)));
        Assert.Contains(one, st => st.Levels() == "16>1");
        Assert.Contains(one, st => st.Levels() == "1" && st.Seconds == 4);

        // Gleichzeitige Schichten auf demselben Kern sind unzulässig.
        Assert.NotEmpty(new LoadStage("x", [new LoadLayer([0, 1], 0, 10, "SVT"), new LoadLayer([1, 2], 5, 10, "SVT")], 0).Validate(16));
        Assert.Empty(new LoadStage("x", [new LoadLayer([0, 1], 0, 10, "SVT"), new LoadLayer([1, 2], 10, 10, "SVT")], 0).Validate(16));
    }

    [Fact]
    public void Neuer_Lauf_beginnt_nur_bei_null_und_Fortsetzen_nur_mit_vorhandenem_Lauf()
    {
        var w = new World();
        w.Offsets[4] = -23;
        var (ok, output) = Execute(w, Plan);
        Assert.False(ok);
        Assert.Contains("Abbruch ohne Schreibzugriff", output);
        Assert.Empty(w.Writes);
        Assert.Empty(w.Loads);
        Assert.Equal(-23, w.Offsets[4]);

        (ok, output) = Execute(new World(), null, Path.Combine(_dir, "gibt-es-nicht"));
        Assert.False(ok);
        Assert.Contains("kein begonnener Lauf", output);
    }

    [Fact]
    public void Abbruch_durch_den_Benutzer_beendet_den_Test_haelt_an_und_stellt_auf_null()
    {
        var w = new World { AbortAfterLoads = "Abbruch durch Benutzer (Strg+C)" };
        var (ok, output) = Execute(w, Plan);
        Assert.False(ok);
        Assert.Contains("Abbruch durch Benutzer", output);
        Assert.Contains("Alle Kerne stehen auf 0.", output);
        Assert.Equal(9, w.Loads.Count);
        AssertScope(w);
        // Kein Stabilitätsergebnis: Der Lauf ist unterbrochen und fortsetzbar, nicht angehalten.
        var paused = new FileCheckpointStore(Path.Combine(_dir, "lauf", "checkpoint.json")).Load()!;
        Assert.NotEqual(Phase.Halted, paused.Phase);
        Assert.Contains("Abbruch durch Benutzer", paused.PausedDetail);
        Assert.Null(paused.InFlight);
        Assert.Empty(paused.Failures);
    }

    [Fact]
    public void Mitschrift_eines_Menuepunkts_enthaelt_Ausgabe_Fehlerausgabe_farbige_Zeilen_und_stellt_die_Konsole_wieder_her()
    {
        // Entwurfsvorgabe: Das Fenster wird bei der Rückkehr ins Menü geleert. Alles Ausgegebene muss vorher in einer Datei stehen.
        var runs = Directory.CreateTempSubdirectory("cotuner-mitschrift-").FullName;
        var (beforeOut, beforeError) = (Console.Out, Console.Error);
        var (screen, errors) = (new StringWriter(), new StringWriter());
        try
        {
            Console.SetOut(CoTuner.Cli.ColorConsole.ForTest(screen, _ => { }));
            Console.SetError(errors);
            var (path, note, stop) = CoTuner.Cli.Program.StartTranscript(runs, "8");
            Assert.NotNull(path);
            Assert.Equal("", note);
            Assert.StartsWith(Path.Combine(runs, "menue-ausgaben"), path);
            Assert.EndsWith("-probelauf.txt", path);
            Console.WriteLine("  Ergebnis:     NICHT BESTANDEN: ComputeError");
            Console.Error.WriteLine("Fehler: Beispiel");
            CoTuner.Cli.ColorConsole.WriteLine("  farbige Zeile", Tone.Bad);
            // Die Datei ist schon während des Laufs lesbar und vollständig (wichtig bei einem Einfrieren).
            using (var during = new StreamReader(new FileStream(path!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
                Assert.Contains("farbige Zeile", during.ReadToEnd());
            stop();
            Console.WriteLine("nach der Mitschrift");
            var saved = File.ReadAllText(path!);
            Assert.Contains("Menüpunkt 8 (probelauf)", saved);
            Assert.Contains("NICHT BESTANDEN: ComputeError", saved);
            Assert.Contains("Fehler: Beispiel", saved);
            Assert.Contains("farbige Zeile", saved);
            Assert.DoesNotContain("nach der Mitschrift", saved);
            Assert.DoesNotContain('\u001b', saved);
            // Am Bildschirm kommt weiterhin alles an.
            Assert.Contains("NICHT BESTANDEN", screen.ToString());
            Assert.Contains("farbige Zeile", screen.ToString());
            Assert.Contains("nach der Mitschrift", screen.ToString());
            Assert.Contains("Fehler: Beispiel", errors.ToString());
            Assert.Null(CoTuner.Cli.ColorConsole.Transcript);
        }
        finally
        {
            Console.SetOut(beforeOut);
            Console.SetError(beforeError);
            CoTuner.Cli.ColorConsole.Uninstall();
            CoTuner.Cli.ColorConsole.Transcript = null;
            Directory.Delete(runs, recursive: true);
        }
    }

    [Fact]
    public void Farben_mit_fester_Bedeutung_erreichen_die_Konsole_auch_hinter_der_Huelle_von_Console_SetOut()
    {
        // Fehler aus 0.20.0: Console.SetOut verpackt den Writer; die Typprüfung auf Console.Out schlug fehl und das Menü blieb einfarbig.
        var text = new StringWriter();
        var colors = new List<ConsoleColor?>();
        var before = Console.Out;
        try
        {
            var writer = CoTuner.Cli.ColorConsole.ForTest(text, c => { if (c is not null) colors.Add(c); });
            Console.SetOut(writer);
            Assert.IsNotType<CoTuner.Cli.ColorConsole>(Console.Out);
            CoTuner.Cli.ColorConsole.WriteLine("  SUCHE  (schreibt auf die CPU)", Tone.Writes);
            CoTuner.Cli.ColorConsole.Write("    [3] ", Tone.ReadOnly);
            Console.WriteLine("Stabilitätstest");
            // Laufende Ausgabe: ganze Zeilen werden nach ihrem Inhalt eingefärbt.
            Console.WriteLine("  Ergebnis:     BESTANDEN");
            Console.WriteLine("  Ergebnis:     NICHT BESTANDEN: ComputeError");
            Console.Out.Flush();
        }
        finally
        {
            Console.SetOut(before);
            CoTuner.Cli.ColorConsole.Uninstall();
        }
        Assert.Equal(new ConsoleColor?[] { ConsoleColor.Yellow, ConsoleColor.Green, ConsoleColor.Green, ConsoleColor.Red }, colors);
        Assert.DoesNotContain('\u001b', text.ToString());
        Assert.Contains("    [3] Stabilitätstest", text.ToString());
    }

    private static readonly SearchPlan DescentPlan = SearchPlan.ForDescent(-6, -6, -9) with
    {
        Cores = [0, 1, 8, 9], Minutes = 2, FinalMinutes = 2, MappingProbeOffset = -5, MinGainMHz = 0,
    };

    [Fact]
    public void Abstieg_ordnet_einen_Teillastfehler_dem_gebundenen_Kern_zu_und_laesst_die_anderen_weiter_sinken()
    {
        var w = new World { LoadMs = 150, MsPerSecond = 10, PartialErrorAt = { [8] = -8 } };
        var (ok, output) = Execute(w, DescentPlan);
        Assert.True(ok, output);
        // Der Fehler tritt in der Zweiergruppe aus Kern 0 und 8 auf. Im Vortest ist nur Kern 8 abgesenkt: Er ist der Auslöser,
        // ohne weiteren Test zwischen den beiden.
        Assert.Matches(@"Vortest, nur Kern 8 auf -8; 8 mal schwere Last auf einem Kernpaar \(zuerst Kern \d+ und \d+\), je 12 s", output);
        var state = new FileCheckpointStore(Path.Combine(_dir, "lauf", "checkpoint.json")).Load()!;
        Assert.Equal(Phase.Done, state.Phase);
        Assert.Equal(new[] { -9, -9, 0, 0, 0, 0, 0, 0, -7, -9, 0, 0, 0, 0, 0, 0 }, state.FinalOffsets);
        Assert.Equal(new[] { -8 }, state.Cores[8].Failed);
        Assert.Equal(CoreStatus.FloorReached, state.Cores[0].Status);
        Assert.Equal(CoreStatus.Converged, state.Cores[8].Status);
        var events = File.ReadAllText(Path.Combine(_dir, "lauf", "events.jsonl"));
        // Im Vortest war nur Kern 8 verändert: Zuordnung über die einzige Veränderung, keine Eingrenzung.
        Assert.Contains("\"basis\":\"SingleVariable\"", events);
        Assert.DoesNotContain("\"kind\":\"Isolation\"", events);
        // Geschrieben wurden nur die vier Kerne des Laufs, nie etwas unter der Untergrenze; am Ende steht alles auf 0.
        Assert.All(w.Writes, x => Assert.Contains(x.Core, new[] { 0, 1, 8, 9 }));
        Assert.All(w.Writes, x => Assert.InRange(x.Offset, -9, 0));
        Assert.All(w.Offsets, v => Assert.Equal(0, v));
        Assert.Contains("Tiefste Werte, die Abstieg und Endprüfung bestanden haben", output);
        // Nur CO-Suche: Blatt mit CO, Curve Shaper und Taktgrenze als unverändert vermerkt; Fehler der Phase 1 in der Übersicht.
        Assert.Contains("CoTuner: Werte zum Übertragen ins UEFI", output);
        Assert.Contains("  In diesem Lauf nicht verändert: im UEFI so lassen, wie sie beim Lauf standen.", output);
        Assert.Contains("CO-Suche, Vortest Kern 8: Rechenfehler im Lasttest", output);
        Assert.Contains("    Kern:         Der fehlgeschlagene Lastprozess rechnete auf Kern 0, 8.", output);
        Assert.Contains("    Folge:        Kern 8: -8 gilt als nicht stabil", output);
        // Jeder Endwert hat trotzdem einen Test der ganzen Runde bestanden; der Vortest allein bestätigt nichts.
        Assert.Equal(new[] { -7, -6, 0 }, state.Cores[8].Passed.Take(3));
        Assert.Contains("Kern 8: -8 gilt als nicht stabil", output);
        Assert.Contains("-7,-7,0,0,0,0,0,0,-5,-7,0,0,0,0,0,0", output); // mit Reserve 2
        Assert.Contains("  Leistung:     effektiver Takt unter Volllast (", output);
        Assert.NotEmpty(state.RoundPerformance);
        Assert.Contains("  Takt je Kern, schwere Last auf 2 Kernen (eingeschwungen): ", output);
        // Vor dem ersten Schreibzugriff: Messstreuung bei unveränderten Werten, gespeichert für das Fortsetzen.
        Assert.Contains("Messstreuung der Taktmessung: 3 Wiederholungen", output);
        Assert.True(File.Exists(Path.Combine(_dir, "lauf", "messstreuung.json")));
        Assert.True(output.IndexOf("Wiederholung 3 von 3", StringComparison.Ordinal) < output.IndexOf("Die Suche beginnt.", StringComparison.Ordinal));
        Assert.Contains("Messstreuung und Messschwellen dieses Laufs:", output);
        Assert.All(new[] { 0, 1, 8, 9 }, c => Assert.NotEmpty(state.Cores[c].LightClock));
        // Die Nachbildung liefert 4800 MHz minus 10 je CO-Punkt: Der gemessene Takt folgt dem Wert des Kerns.
        Assert.True(state.Cores[0].LightClock[^1] > state.Cores[0].LightClock[0]);
        Assert.Contains("Leistung je Runde:", output);
    }

    [Fact]
    public void Abstieg_ordnet_ein_Einfrieren_im_Vortest_sofort_dem_Kern_zu_und_setzt_den_Wert_nie_wieder()
    {
        var w = new World { LoadMs = 150, MsPerSecond = 10, FreezeAt = { [1] = -8 } };
        var (ok, output) = Execute(w, DescentPlan);
        Assert.False(ok);
        // Taktregel: Vorgabe eines neuen Laufs ist "weitersuchen"; sie steht im Laufordner und gilt beim Fortsetzen weiter,
        // bis ein Start ausdrücklich anders wählt.
        var rule = Path.Combine(_dir, "lauf", SearchRun.GainRuleFileName);
        Assert.Equal("weitersuchen", File.ReadAllText(rule));
        Assert.Contains("Taktregel: weitersuchen.", output);
        Assert.False(SearchRun.StoredStopAtNoGain(Path.Combine(_dir, "lauf")));
        Assert.False(SearchRun.StoredStopAtNoGain(Path.Combine(_dir, "gibt-es-nicht"))); // Lauf ohne gespeicherte Wahl
        var reboots = 0;
        var writesBefore = 0;
        while (!ok && reboots < 6)
        {
            w.Reboot();
            reboots++;
            writesBefore = w.Writes.Count;
            // Nach dem Einfrieren ist die Anzeige neu. Beim Fortsetzen meldet das Suchverfahren ihr den dadurch ausgeschlossenen
            // Kern mit seinem Wert, bevor der nächste Test beginnt: Die Zeile "Stand" kann dort "Fehler" zeigen.
            var board = new LoadedView();
            (ok, output) = Execute(w, null, stopAtNoGain: true, view: board);
            Assert.Equal("1:-8", board.Failed[0]);
            Assert.Equal("aufhoeren", File.ReadAllText(rule));
            Assert.Contains("Taktregel: aufhören.", output);
        }
        Assert.True(SearchRun.StoredStopAtNoGain(Path.Combine(_dir, "lauf")));
        Assert.True(ok, output);
        Assert.Equal(1, reboots); // Vortest von Kern 1 auf -8; kein Halbieren mehr nötig
        var state = new FileCheckpointStore(Path.Combine(_dir, "lauf", "checkpoint.json")).Load()!;
        Assert.Equal(Phase.Done, state.Phase);
        Assert.Equal(1, state.SystemCrashes);
        Assert.Equal(new[] { -9, -7, 0, 0, 0, 0, 0, 0, -9, -9, 0, 0, 0, 0, 0, 0 }, state.FinalOffsets);
        Assert.DoesNotContain(w.Writes.Skip(writesBefore), x => x.Core == 1 && x.Offset <= -8);
        Assert.All(w.Offsets, v => Assert.Equal(0, v));
    }

    [Fact]
    public void Abstuerze_immer_am_selben_Uebergang_werden_als_Haeufung_erkannt_und_der_Uebergang_laeuft_danach_zuerst_und_mehrfach()
    {
        // Der Rechner friert dreimal ein, sobald die Last auf Kern 1 und 9 beginnt und irgendein Kern auf einem neuen, tieferen Wert steht:
        // unabhängig davon, welcher Kern gerade geprüft wird. Davor endete jeweils die Last auf Kern 0 und 8. Die Reihenfolge der
        // Paare beginnt je Test an anderer Stelle.
        var crashes = 0;
        var w = new World { LoadMs = 150, MsPerSecond = 10 };
        string? before = null;
        w.FreezeWhen = (cores, co) =>
        {
            if (cores.Length != 2) return false;
            var last = before;
            before = string.Join("+", cores);
            return cores.SequenceEqual(new[] { 1, 9 }) && last == "0+8" && crashes < 3 && co.Min() <= -4 && ++crashes > 0;
        };
        var (ok, output) = Execute(w, DescentPlan);
        var all = output;
        for (var reboots = 0; !ok && reboots < 8; reboots++)
        {
            w.Reboot();
            before = null;
            (ok, output) = Execute(w, null);
            all += output;
        }
        Assert.True(ok, output);
        Assert.Equal(3, crashes);
        // Die Stelle steht im Laufordner: je Absturz Test, Stufe, Kerne und der Übergang.
        var sites = CrashSites.Read(Path.Combine(_dir, "lauf"));
        Assert.Equal(3, sites.Count);
        Assert.Equal(3, sites.Select(s => s.Trial).Distinct().Count());
        Assert.All(sites, s => Assert.Equal(("0+8", "1+9"), (string.Join("+", s.From!), string.Join("+", s.To!))));
        Assert.Contains("Absturzstelle: Test", all);
        var focus = CrashSites.Focus(sites)!;
        Assert.Equal(("0+8", "1+9"), (string.Join("+", focus.From), string.Join("+", focus.To)));
        // Mit erkannter Häufung beginnt jeder weitere Lastwechsel mit diesem Übergang, dreimal hintereinander; es entfällt nichts.
        Assert.Contains("Schwerpunkt:", all);
        Assert.Contains("zwischen der Last auf Kern 0 und 8 und der Last auf Kern 1 und 9", all);
        var loads = w.Loads.Select(l => l[..l.IndexOf(']')]).ToList();
        var pattern = new[] { "[0 8", "[1 9", "[0 8", "[1 9", "[0 8", "[1 9" };
        Assert.True(Enumerable.Range(0, loads.Count - 5).Any(i => loads.Skip(i).Take(6).SequenceEqual(pattern)), "Der Übergang lief nie dreimal hintereinander.");
        Assert.Contains("Häufung an einem Übergang", all);
        Assert.All(w.Offsets, v => Assert.Equal(0, v));
    }

    private static readonly SearchPlan FullPlan = DescentPlan with { PlatformPhases = true };

    [Fact]
    public void Einfrieren_im_Leerlauf_der_Endpruefung_nimmt_nur_den_geweckten_Kern_zurueck_und_der_Lauf_endet_mit_Ergebnis()
    {
        // Kern 0 friert mit -9 nur ein, wenn er in der Leerlaufphase der Endprüfung geweckt wird. Der Vermerk auf dem Datenträger
        // nennt den geweckten Kern: Nur er geht einen Punkt zurück, die anderen bleiben.
        var w = new World { LoadMs = 150, MsPerSecond = 10 };
        var checkpoint = Path.Combine(_dir, "lauf", "checkpoint-phasen-2-3.json");
        w.IdleFreeze = x => File.Exists(checkpoint) && x.Offsets[0] <= -9;
        var (ok, output) = Execute(w, FullPlan);
        Assert.False(ok);
        var marker = Path.Combine(_dir, "lauf", "testteil.txt");
        var open = PlatformCheckpoint().InFlight!;
        Assert.Equal(PlatformTrialKind.Stabilize, open.Kind);
        Assert.Equal("Leerlauf", HardwareStressPort.ReadMarker(marker, open.Id));
        Assert.Equal(0, HardwareStressPort.ReadMarkerCore(marker, open.Id));
        w.Reboot();
        (ok, output) = Execute(w, null);
        Assert.True(ok, output);
        var state = PlatformCheckpoint();
        Assert.Equal(PlatformPhase.Done, state.Phase);
        Assert.Equal(0, state.IdleReliefs);
        Assert.Equal(0, state.IdleCoReliefs);
        Assert.Equal(new[] { -8, -9, 0, 0, 0, 0, 0, 0, -9, -9, 0, 0, 0, 0, 0, 0 }, state.Co);
        Assert.All(state.Shaper, v => Assert.Equal(0, v));
        Assert.Contains("Einfrieren oder Neustart des Rechners (beim Fortsetzen festgestellt)", output);
        Assert.Contains("Einfrieren im Leerlauf beim Aufwecken von Kern 0: nur dieser Kern geht auf -8 zurück", output);
        Assert.Contains("dann 30 s Leerlauf mit kurzem Aufwecken", output);
        // Die Leerlaufphase weckt einzelne Kerne mit der leichten Binary auf einem Thread; die schwere Last nutzt beide Threads.
        Assert.Contains("leicht:1", w.Binaries);
        Assert.Contains("x:32", w.Binaries);
        Assert.DoesNotContain(w.Binaries, b => b.StartsWith("leicht:", StringComparison.Ordinal) && b != "leicht:1" && b != "leicht:2");
        var result = System.Text.Json.JsonSerializer.Deserialize<TuneResult>(File.ReadAllText(Path.Combine(_dir, "lauf", "ergebnis.json")), Json.Options)!;
        Assert.Equal(state.Co, result.Co);
        Assert.Equal(new[] { -6, -7, 0, 0, 0, 0, 0, 0, -7, -7, 0, 0, 0, 0, 0, 0 }, result.CoReserve);
        Assert.Equal(5750, result.BoostLimitMHz);
        Assert.All(w.Offsets, v => Assert.Equal(0, v));
    }

    [Fact]
    public void Wecktest_im_Vortest_findet_einen_Kern_der_nur_beim_Aufwecken_einfriert_schon_in_der_CO_Suche()
    {
        var w = new World { LoadMs = 150, MsPerSecond = 10 };
        w.IdleFreeze = x => x.Offsets[1] <= -8;
        var (ok, output) = Execute(w, DescentPlan);
        Assert.False(ok);
        w.Reboot();
        (ok, output) = Execute(w, null);
        Assert.True(ok, output);
        var state = new FileCheckpointStore(Path.Combine(_dir, "lauf", "checkpoint.json")).Load()!;
        Assert.Equal(1, state.SystemCrashes);
        Assert.Equal(new[] { -8 }, state.Cores[1].Failed);
        Assert.Equal(new[] { -9, -7, 0, 0, 0, 0, 0, 0, -9, -9, 0, 0, 0, 0, 0, 0 }, state.FinalOffsets);
        Assert.Contains("dann 4 mal Aufwecken von Kern 1 aus der Ruhe", output);
    }

    [Fact]
    public void Vorpruefung_bei_CO_0_laeuft_ohne_Schreibzugriff_und_ein_Fehler_dabei_laesst_den_Suchlauf_nicht_beginnen()
    {
        var w = new World { LoadMs = 150, MsPerSecond = 2 };
        w.ErrorWhen = (_, _) => true; // instabil schon ohne jede Absenkung
        var (ok, output) = Execute(w, DescentPlan, precheck: true);
        Assert.False(ok);
        Assert.Contains("Vorprüfung bei CO 0, ohne Schreibzugriff: 8 min Lastwechsel, 2 min Leerlauf.", output);
        Assert.Contains("Die Vorprüfung bei CO 0 ist NICHT bestanden", output);
        Assert.Contains("Die Ursache liegt nicht am Curve Optimizer", output);
        Assert.Empty(w.Writes);
        Assert.Empty(w.PlatformWrites);
        // Ein solcher Lauf wird nicht fortgesetzt.
        w.ErrorWhen = (_, _) => false;
        (ok, output) = Execute(w, null);
        Assert.False(ok);
        Assert.Contains("Die Vorprüfung bei CO 0 dieses Laufs ist nicht bestanden", output);
        Assert.Empty(w.Writes);
    }

    [Fact]
    public void Stabilitaetstest_schreibt_nichts_vergleicht_mit_dem_Ergebnis_und_nennt_nach_einem_Einfrieren_den_Testteil()
    {
        var runs = Path.Combine(_dir, "runs");
        var tune = Path.Combine(runs, "tune-20000111-100000");
        Directory.CreateDirectory(tune);
        var sheet = new TuneResult(DateTime.UtcNow, "test", Enumerable.Repeat(-20, 16).ToArray(), Enumerable.Repeat(-18, 16).ToArray(), [3, 3, -2, 0, 0], 5800);
        File.WriteAllText(Path.Combine(tune, "ergebnis.json"), System.Text.Json.JsonSerializer.Serialize(sheet, Json.Options));
        var (found, source) = StabilityTest.LatestResult(runs);
        Assert.Equal("tune-20000111-100000", source);

        // Vergleich: Satz A, Satz B, Abweichung, nicht eingetragen.
        Assert.Contains("  CO: entspricht Satz A (gemessen).", StabilityTest.Compare(new ActiveValues(sheet.Co, 5800, [3, 3, -2, 0, 0], null), found, source));
        Assert.Contains("  CO: entspricht Satz B (Reserve).", StabilityTest.Compare(new ActiveValues(sheet.CoReserve, 5800, [3, 3, -2, 0, 0], null), found, source));
        var other = Enumerable.Repeat(-20, 16).ToArray();
        other[5] = -25;
        var diff = StabilityTest.Compare(new ActiveValues(other, 5750, [0, 0, 0, 0, 0], null), found, source);
        Assert.Contains("  CO: entspricht WEDER Satz A NOCH Satz B.", diff);
        Assert.Contains("    Abweichung von Satz A: Kern 5: aktiv -25, Blatt -20", diff);
        Assert.Contains("  Curve Shaper: WEICHT AB. Aktiv [0 0 0 0 0], Blatt [3 3 -2 0 0].", diff);
        Assert.Contains("  Taktgrenze: WEICHT AB. Aktiv 5750 MHz, Blatt 5800 MHz.", diff);
        Assert.Contains(StabilityTest.Compare(new ActiveValues(new int[16], null, null, "kein Zugang"), found, source), l => l.Contains("offenbar nicht im UEFI eingetragen"));
        Assert.Contains(StabilityTest.Compare(new ActiveValues(new int[16], null, null, null), null, null), l => l.Contains("kein vollständiges Suchergebnis"));

        // Lauf ohne Fehler: ein Zyklus mit allen drei Teilen, schwere und leichte Last, kein einziger Schreibzugriff.
        var w = new World { LoadMs = 30, MsPerSecond = 2 };
        w.Offsets = (int[])sheet.Co.Clone();
        StabilityTest Make(string name, StringWriter output)
        {
            var dir = Path.Combine(runs, name);
            var whea = new WheaMonitor(w);
            var load = new MonitoredLoad(new YCruncherStressAdapter(w, "x", dir, "s", sleep: _ => { }, lightBinaryPath: "leicht"), whea, w, 95, dir, output,
                sensorInterval: TimeSpan.FromMilliseconds(15), liveEverySamples: 0, pause: _ => Thread.Sleep(1), millisecondsPerProfileSecond: 2);
            return new StabilityTest(dir, () => new ActiveValues((int[])w.Offsets.Clone(), w.Boost, (int[])w.Shaper.Clone(), null), load, output);
        }
        var text = new StringWriter();
        Assert.True(Make("stability-test-20000111-110000", text).Execute(10, found, source, cycleSeconds: 600), text.ToString());
        Assert.Contains("Ergebnis Stabilitätstest: BESTANDEN, 1 Zyklen", text.ToString());
        Assert.Contains("Zyklus 1 von 1, Testteil Volllast", text.ToString());
        Assert.Contains("Zyklus 1 von 1, Testteil Lastwechsel", text.ToString());
        Assert.Contains("Zyklus 1 von 1, Testteil Leerlauf", text.ToString());
        Assert.Contains("leicht:2", w.Binaries);
        Assert.Contains("leicht:1", w.Binaries);
        Assert.Contains("x:4", w.Binaries);
        Assert.Empty(w.Writes);
        Assert.Empty(w.PlatformWrites);
        Assert.Null(StabilityTest.UnfinishedNote(runs));

        // Einfrieren in der Leerlaufphase: Das Journal zeigt beim nächsten Start den begonnenen Teil; geschrieben wurde nichts.
        w.IdleFreeze = _ => true;
        Assert.ThrowsAny<Exception>(() => Make("stability-test-20000111-120000", new StringWriter()).Execute(10, found, source, cycleSeconds: 600));
        var note = StabilityTest.UnfinishedNote(runs);
        Assert.Contains("stability-test-20000111-120000", note);
        Assert.Contains("Zuletzt begonnen und nicht beendet: Zyklus 1 von 1, Testteil Leerlauf", note);
        Assert.Empty(w.Writes);
        Assert.Empty(w.PlatformWrites);

        // Rechenfehler unter Teillast: Test endet mit Testteil, Lastart und Kern.
        w = new World { LoadMs = 30, MsPerSecond = 2, PartialErrorAt = { [8] = 0 } };
        w.Offsets = (int[])sheet.Co.Clone();
        text = new StringWriter();
        Assert.False(Make("stability-test-20000111-130000", text).Execute(10, found, source, cycleSeconds: 600));
        Assert.Contains("Ergebnis Stabilitätstest: NICHT BESTANDEN in Zyklus 1 von 1, Testteil Lastwechsel.", text.ToString());
        Assert.Contains("Der fehlgeschlagene Lastprozess rechnete auf Kern 0, 8.", text.ToString());
        Assert.Contains("unter schwere Last", text.ToString());

        // Der Stabilitätstest und der Startbefehl für das Menü haben keinen Weg, etwas zu verändern.
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var source2 = File.ReadAllText(Path.Combine(root, "src", "CoTuner.Preflight", "StabilityTest.cs"));
        foreach (var forbidden in new[] { "WriteOffsets", "ISmuPort", "IPlatformPort", "SmuSingleCoreWriter", "ZenPlatformPort", "SendRsmuCommand", "--offset" })
            Assert.DoesNotContain(forbidden, source2);
        var launcher = File.ReadAllText(Path.Combine(root, "..", "CoTuner starten.cmd"));
        foreach (var forbidden in new[] { "reg ", "bcdedit", "schtasks", "sc ", "ExecutionPolicy", "Set-MpPreference", "powercfg", "netsh" })
            Assert.DoesNotContain(forbidden, launcher, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("-Verb RunAs", launcher);
        Assert.Contains("where pwsh", launcher);                      // PowerShell 7, falls vorhanden
        Assert.Contains("set \"COTUNER_PS=powershell\"", launcher);   // sonst Windows PowerShell 5.1
        Assert.Contains("' menu'", launcher);
        // Erklärung im Menü (Punkt 1): nennt Programme und die Grenze der Aussage. Ob jede Seite ins Fenster passt, prüfen die UiTests.
        var program = File.ReadAllText(Path.Combine(root, "src", "CoTuner.Cli", "Program.cs")) + File.ReadAllText(Path.Combine(root, "src", "CoTuner.Cli", "Program.Menu.cs"));
        Assert.Contains("if (choice == \"1\")", program);
        string Const(string name) => (string)typeof(CoTuner.Cli.ColorConsole).Assembly.GetTypes()
            .SelectMany(t => t.GetFields(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static))
            .Single(f => f.Name == name).GetRawConstantValue()!;
        var intro = string.Join(" ", string.Join("\n", CoTuner.Cli.Program.ExplanationPages).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        foreach (var word in new[] { "ryzen-smu-cli", "ZenStates-Core", "y-cruncher", "LibreHardwareMonitor", "PawnIO", "WHEA", "beweist keine dauerhafte Stabilität" })
            Assert.Contains(word, intro);
        // Kurzeinführung auf der Startseite: höchstens vier Zeilen, passt in den Rahmen.
        var home = Const("HomeIntro").TrimEnd().Split('\n');
        Assert.InRange(home.Length, 1, 4);
        Assert.All(home, l => Assert.True(l.TrimEnd('\r').Length <= 96, l));
        // Reihenfolge seit 0.21.0: 1 Erklärung, 2 Suchlauf, 3 Fortsetzen, 4 Stabilitätstest ... 8 Programme prüfen.
        Assert.Contains("Item(\"2\", \"Suchlauf starten", program);
        Assert.Contains("Main(Root(\"tune\", \"--resume\", \"letzter\", \"--taktregel\", resumeRule, \"--start\", \"ja\", \"--anzeige\", \"tafel\"))", program);
        Assert.Contains("Main(Root(\"tools\"));", program);
        // Fortsetzen und Suchlauf beginnen im Menü nur nach Bestätigung. "ja" ist dort vorbelegt: die Eingabetaste allein oder
        // "ja" startet, Esc (null) und jede andere Eingabe starten nichts. Vor der Abfrage werden gedrückte Tasten verworfen.
        Assert.Contains("if (ConfirmStart(\"Suchlauf fortsetzen\", preset: true)) Main(Root(\"tune\", \"--resume\"", program);
        Assert.Contains("var answer = AskStartPreset();", program);
        Assert.Contains("if (IsPresetYes(answer)) { Main([.. command, \"--start\", \"ja\", \"--anzeige\", \"tafel\"]); break; }", program);
        Assert.Contains("DiscardPendingKeys();\n        return Ask(\"Eingabe\", \"[ja]\");", program.Replace("\r\n", "\n"));
        Assert.True(CoTuner.Cli.Program.IsPresetYes(""));
        Assert.True(CoTuner.Cli.Program.IsPresetYes("ja"));
        foreach (var reply in new[] { null, "n", "nein", "j", "JA", "ja ja", "d", "1", "x" }) Assert.False(CoTuner.Cli.Program.IsPresetYes(reply));
        // Lauf abschließen, Stabilitätstest und Probelauf verlangen weiter das ausgeschriebene "ja".
        Assert.Contains("if (ConfirmStart(\"diese Werte übernehmen und abschließen\")) Main(", program);
        Assert.Contains("if (preset ? IsPresetYes(AskStartPreset()) : Ask(\"Eingabe\") == \"ja\") return true;", program);
        Assert.Contains("Fortsetzen: Menüpunkt 3.", program);
        Assert.DoesNotContain("Fortsetzen: Menüpunkt 2.", program);
        Assert.Contains("Menüpunkt 3 (Fortsetzen)", intro);
        Assert.Contains("Stabilitätstest starten (Menüpunkt 5)", intro);
        // Neuaufbau ohne Verlauf: Steuerfolge "Verlauf löschen" und Cursor nach oben; nie bei umgeleiteter Ausgabe.
        Assert.Equal("\u001b[3J\u001b[H", CoTuner.Cli.Screen.EraseScrollback);
        CoTuner.Cli.Screen.Reset(); // unter Test ist die Ausgabe umgeleitet: darf nichts schreiben und nicht scheitern
        // Fehler aus 0.20.0: Replace mit [char] und zwei Zeichen scheiterte, der Befehl blieb leer.
        Assert.Contains("$q=[string][char]39;", launcher);
        Assert.DoesNotContain("$q=[char]39", launcher);
        // In einem Fenster, das schon Administratorrechte hat, startet das Menü dort, ohne neues Fenster.
        Assert.True(launcher.IndexOf("net session", StringComparison.Ordinal) < launcher.IndexOf("-Verb RunAs", StringComparison.Ordinal));
        Assert.Contains("-Command \"& dotnet $env:COTUNER_DLL menu\"", launcher);
        // Keine Skriptdatei, kein verschlüsselter Befehl, kein Eingriff in die Ausführungsrichtlinie.
        foreach (var forbidden in new[] { ".ps1", "-File ", "Bypass", "Unrestricted", "EncodedCommand", "-enc " })
            Assert.DoesNotContain(forbidden, launcher, StringComparison.OrdinalIgnoreCase);
        Assert.All(launcher, ch => Assert.True(ch < 128, "Startdatei enthält ein Zeichen außerhalb von ASCII"));
        // Das Manifest der exe verlangt Administratorrechte über die normale Windows-Abfrage, sonst nichts.
        var manifest = File.ReadAllText(Path.Combine(root, "src", "CoTuner.Cli", "app.manifest"));
        Assert.Contains("level=\"requireAdministrator\" uiAccess=\"false\"", manifest);

        // Farben folgen der Bedeutung der Zeile; der Text selbst bleibt unverändert und frei von Steuerzeichen.
        Assert.Equal(Tone.Bad, LineTone.Classify("  Ergebnis:     NICHT BESTANDEN: ComputeError"));
        Assert.Equal(Tone.Good, LineTone.Classify("  Ergebnis:     BESTANDEN"));
        Assert.Equal(Tone.Bad, LineTone.Classify("CoTuner: UNVOLLSTÄNDIG - NICHT INS UEFI ÜBERTRAGEN"));
        Assert.Equal(Tone.Bad, LineTone.Classify("Fehler: Unbekannter Befehl"));
        Assert.Equal(Tone.None, LineTone.Classify("Fehlerübersicht (jeder Test, der nicht bestanden wurde)"));
        Assert.Equal(Tone.Warn, LineTone.Classify("  HINWEIS: Der Suchlauf wurde ohne Stabilitätsergebnis unterbrochen"));
        Assert.Equal(Tone.Bad, LineTone.Classify("  HINWEIS: Der Suchlauf tune-1 wurde MITTEN IN EINEM TEST unterbrochen"));
        Assert.Equal(Tone.Heading, LineTone.Classify(new string('=', 78)));
        Assert.Equal(Tone.None, LineTone.Classify("  CO-Werte:     -20,-20"));
        Assert.Equal(Tone.None, LineTone.Classify("     Temperaturgrenze erreicht oder Strg+C: kein Fehler der Werte; der Lauf wird unterbrochen und ist fortsetzbar."));
        Assert.Equal(Tone.None, LineTone.Classify("Obergrenze ohne Fehler und ohne Abbruch nach Gewinn: 86 Tests."));
        Assert.Equal(Tone.Warn, LineTone.Classify("Abbruch ohne Schreibzugriff: Sensoren nicht lesbar"));
        Assert.DoesNotContain('\u001b', text.ToString());

        // Entwurfsvorgabe: Das Programm gibt keine Hinweise mehr aus, andere Programme zu schließen.
        foreach (var file in Directory.GetFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)))
            foreach (var line in File.ReadLines(file).Where(l => l.Contains('"') && !l.TrimStart().StartsWith("//", StringComparison.Ordinal)))
                Assert.False(line.Contains("Ryzen Master") || line.Contains("HWiNFO") || line.Contains("müssen geschlossen"), $"{Path.GetFileName(file)}: {line.Trim()}");
    }

    private PlatformState PlatformCheckpoint() => new FileStateStore<PlatformState>(Path.Combine(_dir, "lauf", "checkpoint-phasen-2-3.json")).Load()!;

    [Fact]
    public void Nach_der_CO_Suche_folgt_die_Endpruefung_besteht_sie_ist_der_Lauf_fertig_und_Folgeschritte_sind_einzeln_waehlbar()
    {
        // Kern 8 scheitert unter Teillast bei -8 und endet auf -7; die Taktgrenze verträgt 5775 MHz.
        var w = new World { LoadMs = 150, MsPerSecond = 10, PartialErrorAt = { [8] = -8 } };
        w.PlatformError = x => x.Boost >= 5800;
        var lauf = Path.Combine(_dir, "lauf");
        var (ok, output) = Execute(w, FullPlan, precheck: true);
        Assert.True(ok, output);
        Assert.Contains("Vorprüfung bei CO 0 bestanden.", output);
        Assert.True(output.IndexOf("Vorprüfung bei CO 0 bestanden.", StringComparison.Ordinal) < output.IndexOf("Kernzuordnung", StringComparison.Ordinal));
        var co = new FileCheckpointStore(Path.Combine(lauf, "checkpoint.json")).Load()!;
        var state = PlatformCheckpoint();
        Assert.Equal(2, state.Procedure);
        Assert.Equal(PlatformPhase.Done, state.Phase);
        Assert.Equal(new[] { -9, -9, 0, 0, 0, 0, 0, 0, -7, -9, 0, 0, 0, 0, 0, 0 }, state.Co);
        Assert.Equal(co.FinalOffsets, state.Co);
        // Die CO-Suche hat keine eigene Endprüfung mehr: genau eine lange Prüfung, im zweiten Teil, mit Leerlaufphase.
        Assert.DoesNotContain(co.Failures, f => f.Test == "Endprüfung");
        var only = Assert.Single(state.History);
        Assert.Equal(PlatformTrialKind.Stabilize, only.Kind);
        Assert.Equal(OutcomeKind.Pass, only.Outcome);
        Assert.NotNull(only.FullLoadMHz);
        Assert.True(only.Trial > co.TrialsRun);
        // Bestanden ohne Absturz: Curve Shaper und Taktgrenze wurden nie verändert, alles steht auf den Ausgangswerten.
        Assert.All(w.PlatformWrites, s => { Assert.Equal(5750, s.BoostLimitMHz); Assert.All(s.Shaper, v => Assert.Equal(0, v)); });
        Assert.Equal(5750, w.Boost);
        Assert.All(w.Offsets, v => Assert.Equal(0, v));
        Assert.Contains("CO-Suche abgeschlossen. Es folgt die Endprüfung", output);
        Assert.Contains("Endprüfung, Stabilisieren mit dem Curve Shaper, Folgeschritte", output);
        var sheet = File.ReadAllText(Path.Combine(lauf, "uebertragung-uefi.txt"));
        Assert.StartsWith(new string('=', 78) + Environment.NewLine + "CoTuner: Werte zum Übertragen ins UEFI", sheet);
        Assert.Contains("Status:   Endprüfung bestanden.", sheet);
        Assert.Contains("Satz B = Reserve, rechnerisch, als Ganzes NICHT getestet.", sheet);
        Assert.Contains("  Kern  0       -9       -7   [ ]       Kern  8       -7       -5   [ ]", sheet); // Satz A und B nebeneinander
        Assert.Contains("  Kern  7        0        0   [ ]       Kern 15        0        0   [ ]", sheet);
        Assert.Contains(sheet, output);
        Assert.Equal(SearchRun.RunSituation.Finished, SearchRun.Inspect(lauf));
        Assert.True(SearchRun.FollowUpPossible(lauf));

        // Folgeschritt Taktgrenze: 5775 MHz besteht, 5800 nicht; danach eine Endprüfung mit dem neuen Stand.
        w.ClockBase = 4900; // ab hier begrenzt die Taktgrenze den Takt: Ein höherer Wert bringt messbar mehr
        (ok, output) = Execute(w, null, request: PlatformRequest.Boost);
        Assert.True(ok, output);
        state = PlatformCheckpoint();
        Assert.Equal(PlatformPhase.Done, state.Phase);
        Assert.Equal(5775, state.BoostLimitMHz);
        Assert.Equal(PlatformTrialKind.Final, state.History[^1].Kind);
        Assert.Equal(OutcomeKind.Pass, state.History[^1].Outcome);
        Assert.Contains("Folgeschritt Taktgrenze, Taktgrenze 5800 MHz: Rechenfehler im Lasttest", output);
        sheet = File.ReadAllText(Path.Combine(lauf, "uebertragung-uefi.txt"));
        Assert.Contains("  Anhebung gegenüber dem Startwert: +25 MHz        [ ]", sheet);
        Assert.Contains("  (Startwert 5750 MHz, Ergebnis 5775 MHz)", sheet);
        Assert.All(w.PlatformWrites, s => Assert.InRange(s.BoostLimitMHz, 5750, 5950));
        Assert.Equal(5750, w.Boost);

        // Folgeschritt "CO tiefer": Kern 0, 1 und 9 stehen an der Untergrenze des Laufs und bleiben; Kern 8 wird mit -8 geprüft und
        // scheitert wieder. Das letzte bestandene Ergebnis bleibt.
        var writes = w.Writes.Count;
        (ok, output) = Execute(w, null, request: PlatformRequest.Deepen);
        Assert.True(ok, output);
        state = PlatformCheckpoint();
        Assert.Equal(PlatformPhase.Done, state.Phase);
        Assert.Equal(new[] { -9, -9, 0, 0, 0, 0, 0, 0, -7, -9, 0, 0, 0, 0, 0, 0 }, state.Co);
        Assert.Equal(5775, state.BoostLimitMHz);
        Assert.Equal(PlatformTrialKind.Deepen, state.History[^1].Kind);
        Assert.Equal(new[] { -9, -9, 0, 0, 0, 0, 0, 0, -8, -9, 0, 0, 0, 0, 0, 0 }, state.History[^1].Co);
        Assert.Contains(w.Writes.Skip(writes), x => x is { Core: 8, Offset: -8 });
        Assert.All(w.Writes, x => Assert.InRange(x.Offset, -9, 0));
        Assert.Contains("CO tiefer versuchen beendet", output);
        Assert.Contains("Status:   Endprüfung bestanden.", File.ReadAllText(Path.Combine(lauf, "uebertragung-uefi.txt")));
        Assert.All(w.Offsets, v => Assert.Equal(0, v));
        Assert.All(w.Shaper, v => Assert.Equal(0, v));

        // Ohne gewählten Folgeschritt gibt es an einem abgeschlossenen Lauf nichts zu tun: kein Test, kein Schreibzugriff auf neue Werte.
        var tests = PlatformCheckpoint().TrialsRun;
        (ok, output) = Execute(w, null);
        Assert.Equal(tests, PlatformCheckpoint().TrialsRun);
    }

    /// <summary>
    /// Derselbe Ablauf auf jedem unterstützten Aufbau: Vorprüfung, Kernzuordnung, Messstreuung, CO-Suche mit einem Fehler unter
    /// Teillast, Endprüfung, Blatt, danach der Folgeschritt Taktgrenze. Die Taktgrenze der nachgebildeten CPU ist je Aufbau eine
    /// andere; geschrieben wird nur zwischen dem gelesenen Wert und 200 MHz darüber. Die Nachbildung lehnt jeden logischen
    /// Prozessor ab, den es bei diesem Aufbau nicht gibt.
    /// </summary>
    [Theory]
    [InlineData("1x6x2", 5450)]
    [InlineData("1x8x2", 5250)]
    [InlineData("2x6x2", 5650)]
    [InlineData("2x8x1", 5750)]
    [InlineData("1x6x1", 5450)]
    public void Ganzer_Suchlauf_laeuft_auf_jedem_unterstuetzten_Aufbau_mit_dessen_Kernen_und_dessen_Taktgrenze(string code, int bootBoost)
    {
        var layout = CpuLayout.Parse(code);
        var last = layout.CoreCount - 1;
        // Takt wie bei der Vorgabe: 950 MHz unter der Taktgrenze, damit der CO-Wert den Takt sichtbar ändert.
        var w = new World(layout, bootBoost) { LoadMs = 150, MsPerSecond = 10, PartialErrorAt = { [last] = -8 }, ClockBase = bootBoost - 950 };
        w.PlatformError = x => x.Boost >= bootBoost + 50;
        var plan = SearchPlan.ForDescent([.. Enumerable.Repeat(-6, layout.CcdCount)], -9, layout) with
        {
            Cores = [0, 1, last - 1, last], Minutes = 2, FinalMinutes = 2, MappingProbeOffset = -5, MinGainMHz = 0, PlatformPhases = true,
        };
        Assert.Empty(plan.Validate());
        var lauf = Path.Combine(_dir, "lauf-" + code);
        var (ok, output) = Execute(w, plan, lauf, precheck: true);
        Assert.True(ok, output);
        Assert.Contains("Vorprüfung bei CO 0 bestanden.", output);
        Assert.Contains("Kernzuordnung bestätigt.", output);
        var expected = new int[layout.CoreCount];
        expected[0] = expected[1] = expected[last - 1] = -9;
        expected[last] = -7;
        var co = new FileCheckpointStore(Path.Combine(lauf, "checkpoint.json")).Load()!;
        Assert.Equal(expected, co.FinalOffsets);
        var state = new FileStateStore<PlatformState>(Path.Combine(lauf, "checkpoint-phasen-2-3.json")).Load()!;
        Assert.Equal(PlatformPhase.Done, state.Phase);
        Assert.Equal(expected, state.Co);
        Assert.Equal(bootBoost, state.BoostStartMHz);
        Assert.Equal(OutcomeKind.Pass, Assert.Single(state.History).Outcome);
        // Der Plan des Laufs trägt den Aufbau; die Konfiguration der Suche folgt ihm.
        var stored = System.Text.Json.JsonSerializer.Deserialize<SearchRunFile>(File.ReadAllText(Path.Combine(lauf, "lauf.json")), Json.Options)!.Plan;
        Assert.Equal((layout.CcdCount, layout.CoresPerCcd), (stored.CcdCount, stored.CoresPerCcd));
        Assert.Equal(layout.CoreCount, stored.ToConfig().CoreCount);
        // Jeder Kern stand in einer Zweiergruppe unter Last, und die Volllast lief auf allen Kernen dieses Aufbaus.
        var loads = w.Loads.Select(l => l[1..l.IndexOf(']')].Split(' ').Select(int.Parse).ToArray()).ToList();
        Assert.Equal(Enumerable.Range(0, layout.CoreCount), loads.Where(l => l.Length == 2).SelectMany(l => l).Distinct().Order());
        Assert.Contains(loads, l => l.Length == layout.CoreCount);
        Assert.All(loads, l => Assert.All(l, c => Assert.InRange(c, 0, last)));
        // Zweiergruppen: bei zwei CCDs je ein Kern aus jedem CCD, bei einem CCD je ein Kern aus jeder Hälfte.
        Assert.All(loads.Where(l => l.Length == 2), l => Assert.True(l.Min() < layout.CoreCount / 2 && l.Max() >= layout.CoreCount / 2, string.Join(" ", l)));
        // Geschrieben wurden nur die vier Kerne des Laufs im Wertebereich; am Ende steht alles auf den Ausgangswerten.
        Assert.All(w.Writes, x => Assert.Contains(x.Core, new[] { 0, 1, last - 1, last }));
        Assert.All(w.Writes, x => Assert.InRange(x.Offset, -9, 0));
        Assert.All(w.Offsets, v => Assert.Equal(0, v));
        Assert.Equal(bootBoost, w.Boost);
        Assert.Equal(bootBoost, w.Anchored);
        var sheet = File.ReadAllText(Path.Combine(lauf, "uebertragung-uefi.txt"));
        Assert.Contains("Status:   Endprüfung bestanden.", sheet);
        Assert.Contains(layout.CcdCount == 1 ? $"Kern 0 bis {last} liegen in einem CCD" : $"Kern 0 bis {layout.CoresPerCcd - 1} = CCD0, Kern {layout.CoresPerCcd} bis {last} = CCD1", sheet);
        Assert.Contains($"Kern {last,2}       -7       -5   [ ]", sheet);
        Assert.DoesNotContain($"Kern {last + 1,2} ", sheet);

        // Folgeschritt Taktgrenze: 25 MHz über dem Ausgangswert bestehen, 50 MHz nicht.
        w.ClockBase = bootBoost - 850;
        (ok, output) = Execute(w, null, lauf, request: PlatformRequest.Boost);
        Assert.True(ok, output);
        state = new FileStateStore<PlatformState>(Path.Combine(lauf, "checkpoint-phasen-2-3.json")).Load()!;
        Assert.Equal(PlatformPhase.Done, state.Phase);
        Assert.Equal(bootBoost + 25, state.BoostLimitMHz);
        Assert.Contains($"(Startwert {bootBoost} MHz, Ergebnis {bootBoost + 25} MHz)", File.ReadAllText(Path.Combine(lauf, "uebertragung-uefi.txt")));
        Assert.All(w.PlatformWrites, s => Assert.InRange(s.BoostLimitMHz, bootBoost, bootBoost + 200));
        Assert.Contains(w.PlatformWrites, s => s.BoostLimitMHz == bootBoost + 50);
        Assert.Equal(bootBoost, w.Boost);
        Assert.All(w.Offsets, v => Assert.Equal(0, v));
    }

    [Fact]
    public void Lauf_beginnt_nicht_mit_unplausibler_Taktgrenze_und_der_Plan_lehnt_fremde_Aufbauten_ab()
    {
        var layout = new CpuLayout(1, 6, 2);
        var plan = SearchPlan.ForDescent([-6], -9, layout) with { Minutes = 2, FinalMinutes = 2, MappingProbeOffset = -5, MinGainMHz = 0, PlatformPhases = true };
        foreach (var boost in new[] { 5460, 4400, 6000 })
        {
            var w = new World(layout, boost);
            var (ok, output) = Execute(w, plan, Path.Combine(_dir, "takt-" + boost));
            Assert.False(ok);
            Assert.Contains($"Abbruch ohne Schreibzugriff: Die Taktgrenze steht auf {boost} MHz.", output);
            Assert.Empty(w.Writes);
            Assert.Empty(w.PlatformWrites);
        }
        // Startwerte je CCD müssen zum Aufbau passen; Kerne außerhalb des Aufbaus gibt es nicht.
        Assert.NotEmpty((plan with { StartPerCcd = [-6, -6] }).Validate());
        Assert.NotEmpty((plan with { Cores = [0, 6] }).Validate());
        Assert.NotEmpty((plan with { CcdCount = 4 }).Validate());
        Assert.NotEmpty((plan with { CoresPerCcd = 4 }).Validate());
        // Ein Lauf, der vor 0.34.0 begonnen wurde, nennt keinen Aufbau: Es gilt der damals feste.
        var old = System.Text.Json.JsonSerializer.Deserialize<SearchPlan>("{\"Descent\":true,\"Cores\":[0,1,8,9],\"StartPerCcd\":[-6,-6],\"Floor\":-9,\"Step\":2,\"Minutes\":2,\"MappingProbeOffset\":-5}", Json.Options)!;
        Assert.Equal((2, 8, 16), (old.CcdCount, old.CoresPerCcd, old.CoreCount));
        Assert.Equal(DescentPlan.ToConfig().Hash(), (DescentPlan with { CcdCount = 2, CoresPerCcd = 8 }).ToConfig().Hash());
    }

    [Fact]
    public void Einfrieren_in_der_Endpruefung_Fortsetzen_liest_erst_alle_drei_Einstellungen_und_stabilisiert_ohne_Rueckfrage()
    {
        var w = new World { LoadMs = 150, MsPerSecond = 10 };
        var checkpoint = Path.Combine(_dir, "lauf", "checkpoint-phasen-2-3.json");
        // Die Endprüfung friert gleich beim Aufwärmen ein, solange Kern 0 auf -9 steht. Die nicht gesuchten Kerne stehen auf CO 0:
        // Der Curve Shaper darf dann nicht ins Positive (kein Kern über Werksspannung), also gehen alle CO-Werte einen Punkt zurück.
        w.PlatformFreeze = x => File.Exists(checkpoint) && x.Offsets[0] <= -9;
        var (ok, output) = Execute(w, FullPlan);
        Assert.False(ok);
        Assert.Equal(SearchRun.RunSituation.Open, SearchRun.Inspect(Path.Combine(_dir, "lauf")));
        w.Reboot();
        var before = w.Writes.Count;
        (ok, output) = Execute(w, null);
        Assert.True(ok, output);
        Assert.Contains("Beim Fortsetzen gelesen: CO [0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0] = Ausgangswert; Curve Shaper [0 0 0 0 0] = Ausgangswert; Taktgrenze 5750 MHz = Ausgangswert.", output);
        var state = PlatformCheckpoint();
        Assert.Equal(PlatformPhase.Done, state.Phase);
        Assert.Equal(1, state.SystemCrashes);
        Assert.Equal(new[] { -8, -8, 0, 0, 0, 0, 0, 0, -8, -8, 0, 0, 0, 0, 0, 0 }, state.Co);
        Assert.All(state.Shaper, v => Assert.Equal(0, v));
        Assert.DoesNotContain(w.Writes.Skip(before), x => x.Core == 0 && x.Offset <= -9);
        Assert.Contains("Fortsetzen nach Unterbrechung:", output);
        Assert.Contains("Endprüfung, Endprüfung, bei Bedarf Stabilisieren: Einfrieren oder Neustart des Rechners (beim Fortsetzen festgestellt)", output);
        Assert.Contains("CoTuner: Werte zum Übertragen ins UEFI", output);
        Assert.Equal(5750, w.Boost);
        Assert.All(w.Shaper, v => Assert.Equal(0, v));
    }

    [Fact]
    public void Lauf_aus_dem_frueheren_Verfahren_wird_nicht_fortgesetzt_sondern_als_neuer_Lauf_uebernommen_und_bleibt_selbst_unveraendert()
    {
        var w = new World { LoadMs = 150, MsPerSecond = 10 };
        var old = Path.Combine(_dir, "lauf");
        var checkpoint = Path.Combine(old, "checkpoint-phasen-2-3.json");
        w.PlatformFreeze = x => File.Exists(checkpoint);
        var (ok, output) = Execute(w, FullPlan);
        Assert.False(ok);
        w.Reboot();
        w.PlatformFreeze = _ => false;
        // Den Ordner so herrichten, wie ihn eine Version bis 0.29 hinterließ: Endprüfung der CO-Suche einmal abgestürzt, danach
        // im früheren zweiten Teil ein Einfrieren im Leerlauf, während laut Messdatei nur Kern 9 geweckt war.
        var coStore = new FileCheckpointStore(Path.Combine(old, "checkpoint.json"));
        var co = coStore.Load()!;
        int[] searchEnd = [-9, -9, 0, 0, 0, 0, 0, 0, -9, -9, 0, 0, 0, 0, 0, 0];
        Assert.Equal(searchEnd, co.FinalOffsets);
        co.Failures.Add(new FailureRecord("Phase 1 (CO)", 901, "Endprüfung", OutcomeKind.SystemCrash, searchEnd, null, null, null, "Testteil Lastwechsel: eingefroren", "alle Kerne einen Punkt zurück"));
        // Gezählt wird ein Absturz nur, wenn das Setzen der Testwerte laut Protokoll bestätigt war.
        File.AppendAllLines(Path.Combine(old, "events.jsonl"),
        [
            "{\"type\":\"trial_started\",\"data\":{\"trial\":900}}",
            "{\"type\":\"trial_started\",\"data\":{\"trial\":901}}", "{\"type\":\"smu_write\",\"data\":{\"purpose\":\"trial\",\"ok\":true}}",
        ]);
        co.Failures.Add(new FailureRecord("Phase 1 (CO)", 900, "Endprüfung", OutcomeKind.SystemCrash, searchEnd, null, null, null, "vor dem Setzen abgestürzt", "alle Kerne einen Punkt zurück"));
        co.FinalRelaxations = 1;
        co.FinalOffsets = [.. searchEnd.Select(v => Math.Min(0, v + 1))];
        foreach (var c in co.Cores) c.Current = co.FinalOffsets[c.Core];
        coStore.Save(co);
        var platformStore = new FileStateStore<PlatformState>(checkpoint);
        var platform = platformStore.Load()!;
        platform.Procedure = 0;
        platform.InFlight = null;
        platform.History.Add(new PlatformHistoryEntry(902, PlatformTrialKind.Baseline, null, new int[5], 5750, co.FinalOffsets, OutcomeKind.SystemCrash, null, null, "angehoben") { Detail = "Testteil Leerlauf: eingefroren" });
        platformStore.Save(platform);
        File.WriteAllLines(Path.Combine(old, "sensoren_test-0902-leerlauf.csv"),
        [
            "zeit_utc;tctl_c;ccd_c;leistung_w;takt_mhz;takt_effektiv_mhz;last_prozent;kernleistung_w;vid_v;art",
            "2000-01-10T06:00:00.000Z;50;0=40 1=40;50;0=5000 9=5700;0=10 9=5700;0=0.0 1=3.0 9=12.5;0=0.1;0=0.4;n",
            "2000-01-10T06:00:02.000Z;50;0=40 1=40;50;0=5000 9=5700;0=10 9=5700;0=0.0 1=3.0 9=100.0;0=0.1;0=0.4;n",
            "2000-01-10T06:00:04.000Z;50;0=40 1=40;50;0=50", // beim Einfrieren abgeschnittene Zeile
        ]);
        Assert.Equal(9, SearchRun.WokenCoreAtEnd(Path.Combine(old, "sensoren_test-0902-leerlauf.csv")));
        string Fingerprint() => string.Join("|", Directory.GetFiles(old).OrderBy(f => f, StringComparer.Ordinal).Select(f => Path.GetFileName(f) + ":" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f)))));
        var before = Fingerprint();

        Assert.Equal(SearchRun.RunSituation.NeedsTakeover, SearchRun.Inspect(old));
        var (coWrites, platformWrites) = (w.Writes.Count, w.PlatformWrites.Count);
        (ok, output) = Execute(w, null);
        Assert.False(ok);
        Assert.Contains("früheren Verfahren", output);
        Assert.Contains("--uebernehmen", output);
        Assert.Equal((coWrites, platformWrites), (w.Writes.Count, w.PlatformWrites.Count));
        File.Delete(Path.Combine(old, "uebertragung-uefi.txt")); // das Blatt schreibt jeder Aufruf neu; es gehört nicht zum Stand
        before = Fingerprint();

        var plan = SearchRun.PlanTakeover(old, out var refusal)!;
        Assert.Null(refusal);
        Assert.Equal(searchEnd, plan.SearchEnd); // Ende der CO-Suche, nicht der danach zurückgenommene Stand
        Assert.Equal(new[] { -9, -9, 0, 0, 0, 0, 0, 0, -9, -7, 0, 0, 0, 0, 0, 0 }, plan.Start); // Kern 9: eingefroren mit -8, also -7
        Assert.Equal(1, plan.FinalCrashes);
        Assert.Equal(2, plan.TopLift);
        Assert.Equal(0, plan.IdleLift);
        Assert.Contains(plan.Reasons, r => r.StartsWith("Kern 9: in Test 902 im Leerlauf eingefroren") && r.Contains("Startwert deshalb -7 statt -9."));
        Assert.Contains(plan.Reasons, r => r.StartsWith("Maximum +2:") && r.Contains("(Test 901)"));

        var neu = Path.Combine(_dir, "neu");
        SearchRun.TakeOver(old, neu, "test");
        Assert.Equal(before, Fingerprint());
        Assert.Throws<TunerStartException>(() => SearchRun.TakeOver(old, neu, "test")); // nie in einen vorhandenen Lauf hinein
        Assert.Equal(SearchRun.RunSituation.Open, SearchRun.Inspect(neu));
        var loads = w.Loads.Count;
        (ok, output) = Execute(w, null, dir: neu);
        Assert.True(ok, output);
        Assert.Equal(before, Fingerprint());
        var state = new FileStateStore<PlatformState>(Path.Combine(neu, "checkpoint-phasen-2-3.json")).Load()!;
        Assert.Equal(2, state.Procedure);
        Assert.Equal(PlatformPhase.Done, state.Phase);
        Assert.Equal(plan.Start, state.Co);
        // Kein Kern darf über die Werksspannung: Mit Kernen auf CO 0 bleibt Maximum trotz des Plans auf 0.
        Assert.All(state.Shaper, v => Assert.Equal(0, v));
        Assert.Equal(PlatformTrialKind.Stabilize, Assert.Single(state.History).Kind);
        // Weder Kernzuordnung noch CO-Suche laufen erneut: Der erste Test ist die Endprüfung mit den übernommenen Werten.
        Assert.Contains("bei -9,-9,0,0,0,0,0,0,-9,-7,0,0,0,0,0,0", w.Loads[loads]);
        Assert.Contains("CO-Ergebnis übernommen aus dem Lauf lauf", output);
        Assert.DoesNotContain("Kernzuordnung:", output.Split("Endprüfung")[0].Replace("Kernzuordnung bestätigt", ""));
        Assert.All(w.Offsets, v => Assert.Equal(0, v));

        // Ein Lauf, dessen CO-Suche noch offen ist, wird nicht übernommen.
        var open = Path.Combine(_dir, "offen");
        var w2 = new World { LoadMs = 150, MsPerSecond = 10, FreezeAt = { [1] = -8 } };
        Assert.False(Execute(w2, FullPlan, dir: open).Ok);
        Assert.Null(SearchRun.PlanTakeover(open, out refusal));
        Assert.Contains("CO-Suche dieses Laufs ist noch offen", refusal);
        Assert.Equal(SearchRun.RunSituation.Open, SearchRun.Inspect(open));
    }

    [Fact]
    public void Fortsetzen_mit_fremdem_Wert_bricht_ohne_Schreibzugriff_ab()
    {
        var w = new World { LoadMs = 150, MsPerSecond = 10 };
        var checkpoint = Path.Combine(_dir, "lauf", "checkpoint-phasen-2-3.json");
        w.PlatformFreeze = x => File.Exists(checkpoint) && x.Offsets[0] <= -9;
        var (ok, first) = Execute(w, FullPlan);
        Assert.False(ok);
        // Nicht abgeschlossen: Das Blatt ist deutlich als unvollständig gekennzeichnet und nennt keinen Wertesatz zum Übertragen.
        Assert.Contains("CoTuner: UNVOLLSTÄNDIG - NICHT INS UEFI ÜBERTRAGEN", first);
        Assert.DoesNotContain("A. GEMESSEN", first);
        Assert.Contains("Zwischenstand, nur zur Information", File.ReadAllText(Path.Combine(_dir, "lauf", "uebertragung-uefi.txt")));
        w.Reboot();
        w.Boost = 5850; // steht so weder im Ausgangszustand noch hat der Lauf es gesetzt
        var (platformWrites, coWrites) = (w.PlatformWrites.Count, w.Writes.Count);
        var (ok2, output) = Execute(w, null);
        Assert.False(ok2);
        Assert.Contains("Taktgrenze 5850 MHz = UNERWARTET", output);
        Assert.Contains("Abbruch ohne Schreibzugriff", output);
        Assert.Equal(platformWrites, w.PlatformWrites.Count);
        Assert.Equal(coWrites, w.Writes.Count);
        Assert.Equal(5850, w.Boost);
    }

    [Fact]
    public void Phasen_2_und_3_beginnen_nicht_wenn_Phase_1_nicht_abgeschlossen_ist_oder_der_Ausgangszustand_nicht_passt()
    {
        var w = new World { LoadMs = 150, MsPerSecond = 10 };
        w.Shaper[2] = 3; // positiver Wert im UEFI: damit beginnt der Lauf nicht
        var (ok, output) = Execute(w, FullPlan);
        Assert.False(ok);
        Assert.Contains("Abbruch ohne Schreibzugriff: Der Curve Shaper enthält Werte außerhalb von -50 bis 0", output);
        Assert.Empty(w.Writes);
        Assert.Empty(w.PlatformWrites);
        Assert.NotEmpty((DescentPlan with { PlatformPhases = true, LoadStyle = LoadStyle.Steady }).Validate());
        Assert.NotEmpty((Plan with { PlatformPhases = true }).Validate());
    }

    [Fact]
    public void Abstiegsplan_begrenzt_Kerne_Untergrenze_und_Startwerte()
    {
        var plan = SearchPlan.ForDescent(-20, -18, -50);
        Assert.Empty(plan.Validate());
        Assert.Equal(16, plan.Cores.Length);
        var cfg = plan.ToConfig();
        Assert.Empty(cfg.Validate());
        Assert.Equal(SearchMode.Descent, cfg.Mode);
        Assert.Equal(new[] { -20, -18 }, cfg.StartOffsetPerCcd);
        Assert.NotEmpty((plan with { Floor = -51 }).Validate());
        Assert.NotEmpty((plan with { StartPerCcd = [-20, 1] }).Validate());
        Assert.NotEmpty((plan with { StartPerCcd = [-31, -20], Floor = -30 }).Validate());
        Assert.Empty((plan with { StartPerCcd = [-31, -20] }).Validate());
        Assert.NotEmpty((plan with { StartPerCcd = [-20] }).Validate());
        Assert.NotEmpty((plan with { Cores = [0, 16] }).Validate());
        Assert.NotEmpty((plan with { Step = 6 }).Validate());
        Assert.Contains("CCD0 (Kerne 0 bis 7) auf -20, CCD1 (Kerne 8 bis 15) auf -18", plan.Describe());
    }

    [Fact]
    public void Plan_laesst_nur_den_freigegebenen_Umfang_zu()
    {
        Assert.Empty(Plan.Validate());
        Assert.NotEmpty((Plan with { Cores = [0, 1] }).Validate());
        Assert.NotEmpty((Plan with { Cores = [0] }).Validate());
        Assert.NotEmpty((Plan with { Floor = -25 }).Validate());
        Assert.NotEmpty((Plan with { Floor = -12 }).Validate());
        Assert.NotEmpty((Plan with { Step = 1 }).Validate());
        Assert.NotEmpty((Plan with { Minutes = 30 }).Validate());
        Assert.NotEmpty((Plan with { Floor = -5 }).Validate()); // Prüfwert -10 läge unter der Untergrenze
        Assert.Empty((Plan with { Floor = -5, MappingProbeOffset = -5 }).Validate());
        var cfg = Plan.ToConfig();
        Assert.Empty(cfg.Validate());
        Assert.Equal(FineStrategy.CoarseOnly, cfg.FineStrategy);
    }

    [Fact]
    public void Schreibschnittstelle_lehnt_einen_Vektor_ausserhalb_der_Freigabe_vollstaendig_ab()
    {
        var w = new World();
        var smu = new CliSmuPort(w, w, "cli");
        foreach (var (core, value) in new[] { (1, -51), (0, -60), (8, 1), (15, -100), (0, 5) })
        {
            var v = new int[16];
            v[0] = -5; // zulässiger Teil darf nicht geschrieben werden, wenn ein anderer Teil unzulässig ist
            v[core] = value;
            Assert.Throws<GuardViolationException>(() => smu.WriteOffsets(v));
        }
        Assert.Empty(w.Writes);
        Assert.True(SmuSingleCoreWriter.IsAllowed(1, -5));
        Assert.True(SmuSingleCoreWriter.IsAllowed(15, -50));
        Assert.True(SmuSingleCoreWriter.IsAllowed(5, 0));
        Assert.False(SmuSingleCoreWriter.IsAllowed(0, -51));
        Assert.False(SmuSingleCoreWriter.IsAllowed(0, 1));
        Assert.False(SmuSingleCoreWriter.IsAllowed(16, 0));
        Assert.False(SmuSingleCoreWriter.IsAllowed(-1, 0));
    }

    [Fact]
    public void Urteil_der_Zuordnung_verlangt_deutlichen_Taktgewinn_und_ruhige_Kontrollen()
    {
        // Nachgebildeter Verlauf eines Lasttests: zwei Rechenverfahren mit verschieden hohem Takt, davor Anlauf, danach Auslauf.
        // "ramp" verschiebt den Lastbeginn um Messpunkte mit halber Last; sie zählen nicht, verschieben aber die Zeit.
        static IReadOnlyList<(int Slot, double MHz)> Series(double high, double low, int ramp = 1, int n = 14)
        {
            var at = new DateTime(2000, 1, 10, 0, 0, 0, DateTimeKind.Utc);
            var samples = new List<SensorSample>();
            void Add(double mhz, double load)
            {
                samples.Add(new SensorSample(at, null, new SortedDictionary<int, double>(), null, new SortedDictionary<int, double>(),
                    new SortedDictionary<int, double> { [3] = mhz }, new SortedDictionary<int, double> { [3] = load }, new SortedDictionary<int, double>()));
                at = at.AddSeconds(2);
            }
            Add(300, 2);
            for (var i = 0; i < ramp; i++) Add(high - 2400, 55);
            for (var i = 0; i < n; i++) Add(high, 100);
            Add(low - 2000, 60); // Pause zwischen zwei Rechenverfahren
            for (var i = 0; i < n; i++) Add(low, 100);
            Add(low - 2300, 52);
            return CoreMappingCheck.Steady(samples, 3);
        }
        var compared = CoreMappingCheck.Compare(Series(5150, 4925), Series(5235, 5015), Series(5147, 4929));
        Assert.NotNull(compared);
        Assert.InRange(compared.Value.GainMHz, 84, 90);
        Assert.InRange(compared.Value.DriftMHz, 3, 4);
        Assert.Equal(28, compared.Value.Pairs); // nur voll rechnende Messpunkte
        Assert.True(CoreMappingCheck.Judge(0, compared).Confirmed);
        // Der Befund, der das Verfahren ausgelöst hat: Eine Kontrolle hat einen Randmesspunkt mehr. Ihr Mittel verschiebt sich
        // dadurch deutlich, der Vergleich zu gleichen Zeiten bleibt stehen (nur die Punkte am Wechsel weichen ab; der Median fängt sie ab).
        var shifted = CoreMappingCheck.Compare(Series(5150, 4925, ramp: 2), Series(5235, 5015), Series(5147, 4929));
        Assert.True(CoreMappingCheck.Judge(1, shifted).Confirmed);
        Assert.InRange(shifted!.Value.DriftMHz, 0, 10);
        // Kleiner, aber echter Gewinn (im zweiten Abschnitt nur rund 47 MHz): bestätigt.
        Assert.True(CoreMappingCheck.Judge(9, CoreMappingCheck.Compare(Series(5372, 5110), Series(5466, 5162), Series(5368, 5120))).Confirmed);
        // Falsche Zuordnung: abgesenkt wurde ein anderer Kern, der belastete zeigt keinen Gewinn.
        Assert.False(CoreMappingCheck.Judge(0, CoreMappingCheck.Compare(Series(5150, 4925), Series(5158, 4931), Series(5147, 4929))).Confirmed);
        // Die Kontrollen laufen auseinander: Der Gewinn ist nicht vom Driften zu trennen.
        Assert.False(CoreMappingCheck.Judge(0, CoreMappingCheck.Compare(Series(5150, 4925), Series(5235, 5015), Series(5200, 4980))).Confirmed);
        // Zu wenige Messpunkte unter Last: kein Urteil, also nicht bestätigt.
        Assert.Null(CoreMappingCheck.Compare(Series(5150, 4925, n: 3), Series(5235, 5015, n: 3), Series(5147, 4929, n: 3)));
        Assert.False(CoreMappingCheck.Judge(0, null).Confirmed);
    }
}
