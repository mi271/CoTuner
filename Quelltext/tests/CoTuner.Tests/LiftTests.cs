using System.Text.Json;
using CoTuner.Core;

namespace CoTuner.Tests;

/// <summary>
/// Anhebungsversuch des Curve Shapers nach der CO-Suche, gegen eine frei geskriptete Nachbildung: Es wird festgelegt, bei
/// welchen Werten ein Test besteht, einfriert oder die CPU einen Wert nicht annimmt.
/// </summary>
public class LiftTests
{
    private sealed class Frozen(string message) : ProcessDeathSimulation(message);

    /// <summary>Vier Kerne, fünf Taktbereiche. Kern 2 ist in Phase 1 bei -26 eingefroren und steht bestätigt auf -25.</summary>
    private sealed class Bench : ISmuPort, IPlatformPort, IStressPort, IClock
    {
        public int[] Co = [0, 0, 0, 0];
        public PlatformSettings Settings = new(5750, [0, 0, 0, 0, 0]);
        public readonly List<int[]> CoWrites = [];
        public readonly List<PlatformSettings> SettingWrites = [];
        public readonly List<(int[] Co, int[] Shaper)> Tests = [];
        /// <summary>Ergebnis eines Tests aus CO und Curve Shaper; null = der Rechner friert ein.</summary>
        public Func<int[], int[], Observation?> Verdict = (_, _) => Pass(5000);
        /// <summary>Was die CPU aus einem geschriebenen Curve-Shaper-Wert macht.</summary>
        public Func<int, int, int> Accept = (_, value) => value;
        public double NowMinutes { get; private set; }

        public int[] ReadOffsets() => (int[])Co.Clone();
        public void WriteOffsets(IReadOnlyList<int> offsets) { Co = [.. offsets]; CoWrites.Add([.. offsets]); }
        public PlatformSettings Read() => new(Settings.BoostLimitMHz, (int[])Settings.Shaper.Clone());
        public void Write(PlatformSettings settings)
        {
            SettingWrites.Add(settings);
            Settings = new(settings.BoostLimitMHz, [.. settings.Shaper.Select((v, r) => Accept(r, v))]);
        }

        public Observation Run(TrialSpec trial)
        {
            NowMinutes += trial.Minutes;
            Tests.Add(((int[])Co.Clone(), (int[])Settings.Shaper.Clone()));
            return Verdict(Co, Settings.Shaper) ?? throw new Frozen("Rechner steht");
        }

        /// <summary>Nach einem Einfrieren und Neustart sind alle per SMU gesetzten Werte verfallen.</summary>
        public void Reboot() { Co = [0, 0, 0, 0]; Settings = new(5750, [0, 0, 0, 0, 0]); }
    }

    private static Observation Pass(double mhz) => new(OutcomeKind.Pass, 10) { PerformanceMHz = mhz };
    private static Observation Crash(string part = "Lastwechsel") => new(OutcomeKind.SystemCrash, 5) { Part = part };

    private static readonly int[] PhaseOne = [-26, -26, -25, -26];
    private static readonly int[] Probe = [-26, -26, -26, -26];

    private static PlatformConfig Config(Func<PlatformConfig, PlatformConfig>? change = null)
    {
        var cfg = new PlatformConfig
        {
            StartCo = PhaseOne, BoostStepMHz = 0, ShaperFirstRegion = 5, MinGainMHz = 5, Minutes = 10, FinalMinutes = 20, IdleMinutes = 2, FinalIdleMinutes = 5,
            Lift = new PlatformLift([2], Probe),
        };
        Assert.Empty(cfg.Validate());
        return change is null ? cfg : change(cfg);
    }

    private static PlatformState Run(Bench bench, PlatformConfig cfg, IStateStore<PlatformState>? store = null, bool resume = false) =>
        new PlatformRunner(cfg, bench, bench, bench, store ?? new InMemoryStateStore<PlatformState>(), new NullEventLog(), bench).Run(resume);

    private static void AssertRestored(Bench bench)
    {
        Assert.All(bench.Co, v => Assert.Equal(0, v));
        Assert.Equal(new[] { 0, 0, 0, 0, 0 }, bench.Settings.Shaper);
        Assert.Equal(5750, bench.Settings.BoostLimitMHz);
    }

    /// <summary>Der gebremste Kern friert bei -26 ein, solange die genannte Bedingung an den Curve Shaper nicht erfüllt ist.</summary>
    private static Func<int[], int[], Observation?> FreezesUnless(Func<int[], bool> helped) =>
        (co, shaper) => co[2] <= -26 && !helped(shaper) ? Crash() : Pass(5000 + (co[2] <= -26 ? 2 : 0));

    [Fact]
    public void Anhebung_von_Minimum_und_Niedrig_wird_behalten_wenn_der_gebremste_Kern_damit_besteht()
    {
        var bench = new Bench { Verdict = FreezesUnless(s => s[0] >= 3 && s[1] >= 3) };
        var state = Run(bench, Config());
        Assert.Equal(PlatformPhase.Done, state.Phase);
        Assert.Equal(Probe, state.Co);
        Assert.Equal(new[] { 3, 3, 0, 0, 0 }, state.Shaper);
        Assert.Equal(0, state.LiftKept);
        Assert.Single(state.History, h => h.Kind == PlatformTrialKind.Lift);
        Assert.Contains("behalten", Assert.Single(state.LiftNotes));
        // Der Bereich Maximum wurde nie angefasst, kein anderer Kern je tiefer gesetzt als sein Ergebnis der Phase 1.
        Assert.All(bench.SettingWrites, w => Assert.Equal(0, w.Shaper[4]));
        Assert.All(bench.CoWrites, w => { Assert.True(w[0] >= -26 && w[1] >= -26 && w[3] >= -26); Assert.True(w[2] >= -26); });
        Assert.Contains("tiefer, mit angehobenem Curve Shaper bestanden", PlatformReport.Render(state, Config()));
        AssertRestored(bench);
    }

    [Fact]
    public void Hilft_die_untere_Anhebung_nicht_wird_sie_zurueckgestellt_und_Maximum_bis_plus_3_versucht()
    {
        var bench = new Bench { Verdict = FreezesUnless(s => s[4] >= 3) };
        // Die oberen Bereiche würden anschliessend abgesenkt; jeder Absenkschritt scheitert hier sofort.
        var inner = bench.Verdict;
        bench.Verdict = (co, s) => s.Skip(2).Take(2).Any(v => v < 0) || s[4] < 0 ? new Observation(OutcomeKind.ComputeError, 1) : inner(co, s);
        var state = Run(bench, Config(c => c with { ShaperFirstRegion = 2 }));
        Assert.Equal(PlatformPhase.Done, state.Phase);
        Assert.Equal(Probe, state.Co);
        Assert.Equal(new[] { 0, 0, 0, 0, 3 }, state.Shaper);
        Assert.Equal(1, state.LiftKept);
        Assert.Equal(2, state.History.Count(h => h.Kind == PlatformTrialKind.Lift));
        Assert.Contains("nicht bestanden (SystemCrash, Testteil Lastwechsel); zurückgestellt", state.LiftNotes[0]);
        Assert.Contains("Taktbereich Maximum auf +3", state.LiftNotes[1]);
        // Beim zweiten Versuch standen die unteren Bereiche wieder auf dem Startwert, und Maximum war nie über +3.
        var second = bench.Tests[2];
        Assert.Equal(new[] { 0, 0, 0, 0, 3 }, second.Shaper);
        Assert.All(bench.SettingWrites, w => Assert.InRange(w.Shaper[4], 0, 3));
        // Der angehobene Bereich Maximum wird danach nicht abgesenkt; die Bereiche dazwischen wurden wie üblich versucht.
        Assert.DoesNotContain(state.History, h => h.Kind == PlatformTrialKind.Shaper && h.Region == 4);
        Assert.Contains(state.History, h => h.Kind == PlatformTrialKind.Shaper && h.Region == 2);
        // Ein Einfrieren im Anhebungsversuch löst keine Leerlauf-Anhebung und keine CO-Rücknahme aus.
        Assert.Equal(0, state.IdleReliefs + state.IdleCoReliefs);
        AssertRestored(bench);
    }

    [Fact]
    public void Hilft_kein_Versuch_bleibt_alles_beim_Ergebnis_der_CO_Suche()
    {
        var bench = new Bench { Verdict = (co, _) => co[2] <= -26 ? Crash("Leerlauf") : Pass(5000) };
        var state = Run(bench, Config());
        Assert.Equal(PlatformPhase.Done, state.Phase);
        Assert.Equal(PhaseOne, state.Co);
        Assert.Equal(new[] { 0, 0, 0, 0, 0 }, state.Shaper);
        Assert.Null(state.LiftKept);
        Assert.Equal(2, state.LiftNotes.Count);
        Assert.Equal(2, state.SystemCrashes);
        Assert.Equal(0, state.IdleReliefs + state.IdleCoReliefs);
        // Die Schlussprüfung lief mit dem Ergebnis der Phase 1.
        Assert.Equal(PhaseOne, bench.Tests[^1].Co);
        AssertRestored(bench);
    }

    [Fact]
    public void Bestandener_Versuch_mit_messbarem_Taktverlust_wird_nicht_behalten()
    {
        var bench = new Bench { Verdict = (_, s) => Pass(s[0] > 0 || s[4] > 0 ? 4990 : 5000) };
        var state = Run(bench, Config());
        Assert.Equal(PlatformPhase.Done, state.Phase);
        Assert.Equal(PhaseOne, state.Co);
        Assert.Equal(new[] { 0, 0, 0, 0, 0 }, state.Shaper);
        Assert.All(state.LiftNotes, n => Assert.Contains("der Takt sank um 10 MHz", n));
    }

    [Fact]
    public void Einfrieren_im_Anhebungsversuch_ist_fortsetzbar_und_aendert_das_CO_Ergebnis_nicht()
    {
        var store = new InMemoryStateStore<PlatformState>();
        var cfg = Config();
        var bench = new Bench { Verdict = (co, _) => co[2] <= -26 ? null : Pass(5000) };
        Assert.Throws<Frozen>(() => Run(bench, cfg, store));
        var open = store.Load()!;
        Assert.Equal(PlatformTrialKind.Lift, open.InFlight!.Kind);
        Assert.Equal(PhaseOne, open.Co); // bestätigt ist weiter das Ergebnis der Phase 1
        bench.Reboot();
        Assert.Throws<Frozen>(() => Run(bench, cfg, store, resume: true)); // zweiter Versuch (Maximum) friert ebenfalls ein
        bench.Reboot();
        var state = Run(bench, cfg, store, resume: true);
        Assert.Equal(PlatformPhase.Done, state.Phase);
        Assert.Equal(PhaseOne, state.Co);
        Assert.Equal(new[] { 0, 0, 0, 0, 0 }, state.Shaper);
        Assert.Equal(2, state.History.Count(h => h.Kind == PlatformTrialKind.Lift && h.Outcome == OutcomeKind.SystemCrash));
        Assert.Equal(2, state.LiftNotes.Count);
        AssertRestored(bench);
    }

    [Fact]
    public void Nimmt_die_CPU_positive_Werte_nicht_an_wird_der_Versuch_uebersprungen_und_klar_gemeldet()
    {
        var bench = new Bench { Accept = (_, value) => Math.Min(value, 0) };
        var state = Run(bench, Config());
        Assert.Equal(PlatformPhase.Done, state.Phase); // kein Anhalten, kein Stabilitätsfehler
        Assert.Equal(PhaseOne, state.Co);
        Assert.Equal(0, state.SystemCrashes);
        Assert.Equal(2, state.LiftNotes.Count);
        Assert.All(state.LiftNotes, n => { Assert.Contains("übersprungen", n); Assert.Contains("nicht angenommen", n); Assert.Contains("Kein Stabilitätsergebnis", n); });
        // Kein Test lief je mit dem tieferen CO-Wert: Geprüft wurde nur, was auch wirklich gesetzt war.
        Assert.All(bench.Tests, t => Assert.Equal(PhaseOne, t.Co));
        Assert.Contains("übersprungen", PlatformReport.Render(state, Config()));
        AssertRestored(bench);
    }

    [Fact]
    public void Scheitert_die_Schlusspruefung_wird_zuerst_der_Anhebungsversuch_zurueckgenommen()
    {
        var finals = 0;
        var bench = new Bench();
        bench.Verdict = (co, s) => bench.NowMinutes > 25 && co[2] <= -26 && finals++ == 0 ? new Observation(OutcomeKind.ComputeError, 3) : Pass(5000);
        var state = Run(bench, Config());
        Assert.Equal(PlatformPhase.Done, state.Phase);
        Assert.Equal(PhaseOne, state.Co);
        Assert.Null(state.LiftKept);
        Assert.Equal(new[] { 3, 3, 0, 0, 0 }, state.Shaper); // mehr Spannung bei niedrigem Takt bleibt, sie schadet nicht
        Assert.Contains(state.LiftNotes, n => n.Contains("Schlussprüfung nicht bestanden"));
    }

    [Fact]
    public void Schranke_erlaubt_nur_die_gebremsten_Kerne_tiefer_und_nur_Maximum_bis_plus_3()
    {
        var cfg = Config();
        var state = new PlatformState { ShaperStart = [0, 0, 0, 0, 0], BoostStartMHz = 5750 };
        PlatformGuard.Check(Probe, new PlatformSettings(5750, [3, 3, 0, 0, 3]), state, cfg);
        Assert.Throws<GuardViolationException>(() => PlatformGuard.Check(Probe, new PlatformSettings(5750, [0, 0, 0, 0, 4]), state, cfg));
        Assert.Throws<GuardViolationException>(() => PlatformGuard.Check(Probe, new PlatformSettings(5750, [0, 0, 0, 1, 0]), state, cfg));
        Assert.Throws<GuardViolationException>(() => PlatformGuard.Check(Probe, new PlatformSettings(5750, [0, 0, 1, 0, 0]), state, cfg));
        Assert.Throws<GuardViolationException>(() => PlatformGuard.Check([-26, -26, -27, -26], new PlatformSettings(5750, [0, 0, 0, 0, 0]), state, cfg));
        Assert.Throws<GuardViolationException>(() => PlatformGuard.Check([-27, -26, -26, -26], new PlatformSettings(5750, [0, 0, 0, 0, 0]), state, cfg));
        // Ohne Anhebungsversuch gilt unverändert: kein Kern tiefer, Maximum nie über dem Startwert.
        var plain = cfg with { Lift = null };
        Assert.Throws<GuardViolationException>(() => PlatformGuard.Check(Probe, new PlatformSettings(5750, [0, 0, 0, 0, 0]), state, plain));
        Assert.Throws<GuardViolationException>(() => PlatformGuard.Check(PhaseOne, new PlatformSettings(5750, [0, 0, 0, 0, 1]), state, plain));
        // Steht Maximum beim Start schon tiefer, endet die Anhebung drei Punkte darüber, nicht bei +3.
        var low = new PlatformState { ShaperStart = [0, 0, 0, 0, -10], BoostStartMHz = 5750 };
        PlatformGuard.Check(Probe, new PlatformSettings(5750, [0, 0, 0, 0, -7]), low, cfg);
        Assert.Throws<GuardViolationException>(() => PlatformGuard.Check(Probe, new PlatformSettings(5750, [0, 0, 0, 0, -6]), low, cfg));
        // Die Konfiguration selbst lehnt weitergehende Angaben ab.
        Assert.NotEmpty((cfg with { Lift = new PlatformLift([2], Probe, 4) }).Validate());
        Assert.NotEmpty((cfg with { Lift = new PlatformLift([2], [-26, -26, -28, -26]) }).Validate());
        Assert.NotEmpty((cfg with { Lift = new PlatformLift([2], [-27, -26, -26, -26]) }).Validate());
        Assert.NotEmpty((cfg with { Lift = new PlatformLift([], PhaseOne) }).Validate());
    }

    [Fact]
    public void Ohne_Anhebungsversuch_bleibt_die_gespeicherte_Konfiguration_wie_in_der_Vorversion()
    {
        var plain = Config(c => c with { Lift = null });
        var json = JsonSerializer.Serialize(plain, Json.Compact);
        Assert.DoesNotContain("Lift", json);
        Assert.NotEqual(plain.Hash(), Config().Hash());
        // Ein Stand aus der Vorversion (ohne die neuen Felder) wird gelesen und läuft ohne Anhebungsversuch weiter.
        var old = JsonSerializer.Deserialize<PlatformState>("""{"ConfigHash":"x","Phase":"Shaper","Co":[-26],"Shaper":[0],"ShaperStart":[0],"RegionResult":[null]}""", Json.Options)!;
        Assert.Equal(0, old.LiftStage);
        Assert.Empty(old.LiftNotes);
        Assert.Null(old.LiftKept);
    }

    [Fact]
    public void Gebremst_ist_nur_ein_Kern_dessen_Wert_knapp_unter_dem_Ergebnis_an_einem_Einfrieren_gescheitert_ist()
    {
        var state = new TunerState();
        for (var c = 0; c < 4; c++) state.Cores.Add(new CoreState { Core = c });
        // Kern 1: -26 eingefroren (über die Eingrenzung benannt), bestätigt -25. Kern 2: -26 Rechenfehler. Kern 3: -27 eingefroren, aber -26 nie geprüft.
        state.Cores[1].Failed.Add(-26);
        state.Cores[2].Failed.Add(-26);
        state.Cores[3].Failed.Add(-27);
        state.Failures.Add(new FailureRecord("Phase 1 (CO)", 8, "Eingrenzung (Kern 1)", OutcomeKind.SystemCrash, [], null, null, null, null,
            "Auslöser wird eingegrenzt unter Kern 1; Ergebnis der Eingrenzung: Kern 1: -26 gilt als nicht stabil"));
        state.Failures.Add(new FailureRecord("Phase 1 (CO)", 9, "Rundentest", OutcomeKind.ComputeError, [], null, null, [2], null, "Kern 2: -26 gilt als nicht stabil"));
        state.Failures.Add(new FailureRecord("Phase 1 (CO)", 11, "Eingrenzung (Kern 3)", OutcomeKind.SystemCrash, [], null, null, null, null, "Kern 3: -27 gilt als nicht stabil"));
        var lift = PlatformLift.From(state, [-26, -25, -25, -25])!;
        // Kern 3: Der Wert dazwischen (-26) ist ungeprüft, etwa nach einem vorzeitigen Abschluss; versucht wird der eingefrorene Wert.
        Assert.Equal(new[] { 1, 3 }, lift.Cores);
        Assert.Equal(new[] { -26, -26, -25, -27 }, lift.ProbeCo);
        Assert.Equal(3, lift.Points);
        Assert.Empty(new PlatformConfig { StartCo = [-26, -25, -25, -25], Lift = lift }.Validate());
        Assert.Null(PlatformLift.From(state, [-26, -23, -25, -24])); // mehr als 2 Punkte über dem eingefrorenen Wert: kein Versuch
        Assert.Null(PlatformLift.From(new TunerState(), [-26]));
    }
}
