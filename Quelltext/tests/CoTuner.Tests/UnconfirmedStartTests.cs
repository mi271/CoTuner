using CoTuner.Core;
using CoTuner.Preflight;
using CoTuner.Simulation;

namespace CoTuner.Tests;

/// <summary>Absturz, bevor das Setzen der Testwerte bestätigt ist: kein Ergebnis. Dazu die Endprüfung ohne Grenze der Rücknahmen.</summary>
public class UnconfirmedStartTests
{
    private static readonly int[] Limits = [-13, -15, -12, -20];

    private static TunerConfig Config(bool noLimit = true) => new()
    {
        CoreCount = 4, CoresPerCcd = 2, Mode = SearchMode.Descent, StartOffsetPerCcd = [-10, -10], FloorOffset = -20, CoarseStep = 2, SafetyMargin = 0,
        ComboMinutes = 10, FinalValidationMinutes = 20, MaxSystemCrashes = 20, NoCrashLimit = true, NoFinalRelaxationLimit = noLimit, SingleCorePretest = true,
    };

    private static Observation Decide(TrialSpec t) =>
        Enumerable.Range(0, 4).Where(i => t.Vector[i] < Limits[i]).ToArray() is { Length: > 0 } bad ? new Observation(OutcomeKind.ComputeError, 1) { SuspectCores = [bad[0]] } : Harness.Pass(t);

    /// <summary>Lässt das Setzen dieses Vektors als Testwerte so oft abstürzen; der bestätigte Stand bleibt setzbar.</summary>
    private static void CrashWhileSetting(Harness h, Func<TrialSpec, bool> which, int times)
    {
        var left = times;
        h.CrashOnWrite = _ => h.Store.Load() is { InFlight: { } open, InFlightWritten: false } && which(open) && left-- > 0;
    }

    private static TunerState Clean() => new Harness(4) { Decide = Decide }.RunToEnd(Config());

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Absturz_vor_bestaetigtem_Setzen_der_Endpruefung_nimmt_nichts_zurueck_und_wiederholt_den_Test(int crashes)
    {
        var h = new Harness(4) { Decide = Decide };
        CrashWhileSetting(h, t => t.Kind == TrialKind.FinalValidation, crashes);
        var s = h.RunToEnd(Config());
        Assert.Equal(Phase.Done, s.Phase);
        Assert.Equal(Clean().FinalOffsets, s.FinalOffsets);
        Assert.Equal(0, s.FinalRelaxations);
        Assert.Empty(h.Events("final_relaxed"));
        Assert.Single(h.Trials, t => t.Kind == TrialKind.FinalValidation);
        Assert.Equal(crashes, h.Events("start_crash_inconclusive").Count());
        Assert.Equal(crashes, s.SystemCrashes);
        Assert.Equal(crashes, s.Failures.Count(f => f.NoResult));
        Assert.Contains("kein Stabilitätsergebnis", FailureOverview.Render(s, null));
        Assert.Null(s.UnconfirmedStart);
    }

    [Fact]
    public void Dritter_Absturz_in_Folge_mit_denselben_Werten_zaehlt_als_Fehler_und_der_Lauf_endet()
    {
        var clean = Clean().FinalOffsets!;
        var h = new Harness(4) { Decide = Decide };
        // Diese Werte lassen den Rechner immer schon beim Setzen einfrieren: Es darf keine Endlosschleife entstehen.
        CrashWhileSetting(h, t => t.Kind == TrialKind.FinalValidation && t.Vector.SequenceEqual(clean), int.MaxValue);
        var s = h.RunToEnd(Config());
        Assert.Equal(Phase.Done, s.Phase);
        Assert.Equal(clean.Select(v => v + 1), s.FinalOffsets);
        Assert.Equal(2, h.Events("start_crash_inconclusive").Count());
        Assert.Equal(1, s.FinalRelaxations);
        Assert.Contains(s.Failures, f => !f.NoResult && f.Detail?.Contains("3 mal in Folge") == true);
    }

    [Fact]
    public void Absturz_nach_bestaetigtem_Setzen_zaehlt_weiter_sofort_und_beginnt_die_Zaehlung_neu()
    {
        var h = new Harness(4);
        var finals = 0;
        h.Decide = t => t.Kind == TrialKind.FinalValidation && finals++ == 0 ? Harness.Fail(OutcomeKind.SystemCrash) : Decide(t);
        CrashWhileSetting(h, t => t.Kind == TrialKind.FinalValidation, 2);
        var s = h.RunToEnd(Config());
        Assert.Equal(Clean().FinalOffsets!.Select(v => v + 1), s.FinalOffsets);
        Assert.Single(h.Events("final_relaxed"));
        Assert.Contains("Kern 0, 1, 2, 3 geht einen Punkt zurück", s.Failures[^1].Consequence);
    }

    [Fact]
    public void Jeder_Test_der_Suche_darf_vor_dem_Beginn_abstuerzen_ohne_das_Ergebnis_zu_aendern()
    {
        var plain = new Harness(4) { Decide = Decide };
        var expected = plain.RunToEnd(Config());
        // Jeder Test, auch Vortest und Eingrenzung, stürzt beim ersten Anlauf vor der Bestätigung ab.
        var h = new Harness(4) { Decide = Decide };
        var seen = new HashSet<string>();
        h.CrashOnWrite = _ => h.Store.Load() is { InFlight: { } t, InFlightWritten: false } && seen.Add($"{t.Kind}{t.Core}{string.Join(',', t.Vector)}");
        var s = h.RunToEnd(Config());
        Assert.Equal(expected.FinalOffsets, s.FinalOffsets);
        Assert.Equal(expected.TrialsRun, s.TrialsRun);
        for (var c = 0; c < 4; c++) Assert.Equal(expected.Cores[c].Failed, s.Cores[c].Failed);
        Assert.Equal(plain.Trials.Select(t => string.Join(',', t.Vector)), h.Trials.Select(t => string.Join(',', t.Vector)));
        // Der Befund einer Eingrenzung steht nie an einem Eintrag ohne Ergebnis; sonst leitete Phase 2 daraus einen Anhebungsversuch ab.
        Assert.All(s.Failures.Where(f => f.NoResult), f => Assert.DoesNotContain("gilt als nicht stabil", f.Consequence));
        Assert.Null(PlatformLift.From(s, s.FinalOffsets!));
    }

    [Theory]
    [InlineData(null, true)]   // ohne Protokoll wie bisher: der Absturz zählt
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Stand_einer_aelteren_Version_ohne_Vermerk_richtet_sich_nach_dem_Ereignisprotokoll(bool? confirmed, bool counts)
    {
        var h = new Harness(4) { Decide = Decide };
        CrashWhileSetting(h, t => t.Kind == TrialKind.FinalValidation, 1);
        Assert.Throws<SimulatedSystemCrashException>(() => new TunerRunner(Config(), h, h, h.Store, h.Log, h).Run(false));
        var old = h.Store.Load()!;
        old.InFlightWritten = null;
        h.Store.Save(old);
        h.Reboot();
        var s = new TunerRunner(Config(), h, h, h.Store, h.Log, h, writeConfirmed: _ => confirmed).Run(true);
        Assert.Equal(counts ? 1 : 0, s.FinalRelaxations);
    }

    [Fact]
    public void Ereignisprotokoll_belegt_das_Setzen_nur_mit_bestaetigtem_Schreiben_desselben_Tests()
    {
        var path = Path.GetTempFileName();
        try
        {
            string Started(int id, string type = "trial_started") => $$$"""{"seq":1,"tMinutes":1,"type":"{{{type}}}","data":{"trial":{{{id}}}}}""";
            string Write(string purpose, string ok, string type = "smu_write") => $$$"""{"seq":2,"tMinutes":1,"type":"{{{type}}}","data":{"purpose":"{{{purpose}}}","ok":{{{ok}}}}}""";
            File.WriteAllLines(path, [Started(7), Write("trial", "true"), Write("confirmed", "true"), Started(8), Write("confirmed", "true"), Started(9), Write("trial", "false"),
                Started(10, "platform_trial_started"), Write("trial", "true", "platform_write"), Started(11), "{\"seq\":3,\"tMin"]);
            // Das Protokoll ist beim Fortsetzen zum Schreiben offen.
            using var open = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            Assert.True(SearchRun.WriteConfirmed(path, 7));
            Assert.False(SearchRun.WriteConfirmed(path, 8));
            Assert.False(SearchRun.WriteConfirmed(path, 9));
            Assert.True(SearchRun.WriteConfirmed(path, 10));
            Assert.False(SearchRun.WriteConfirmed(path, 11));
            Assert.False(SearchRun.WriteConfirmed(path, 12));
            Assert.Null(SearchRun.WriteConfirmed(path + ".fehlt", 7));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Endpruefung_nimmt_ohne_Grenze_zurueck_bis_sie_besteht_und_haelt_erst_beim_Rueckfallwert()
    {
        var h = new Harness(4);
        h.Decide = t => t.Kind == TrialKind.FinalValidation && t.Vector.Min() < -9 ? Harness.Fail(OutcomeKind.SystemCrash) : Decide(t);
        var s = h.RunToEnd(Config());
        Assert.Equal(Phase.Done, s.Phase);
        Assert.True(s.FinalRelaxations > 5);
        Assert.Equal(-9, s.FinalOffsets!.Min());

        var never = new Harness(4);
        never.Decide = t => t.Kind == TrialKind.FinalValidation ? Harness.Fail() : Decide(t);
        s = never.RunToEnd(Config());
        Assert.Equal(HaltReason.ReferenceUnstable, s.HaltReason);
        Assert.Equal(0, never.Trials[^1].Vector.Sum());
        // Der Schalter gehört nicht zum Prüfwert: begonnene Läufe bleiben fortsetzbar.
        Assert.Equal(Config(noLimit: false).Hash(), Config().Hash());
        Assert.Equal(new PlatformConfig { StartCo = [-9] }.Hash(), new PlatformConfig { StartCo = [-9], NoFinalRelaxationLimit = true }.Hash());
        var plan = SearchPlan.ForDescent(-20, -20, -50);
        Assert.True(plan.ToConfig().NoFinalRelaxationLimit);
        Assert.True(plan.ToPlatformConfig([-9]).NoFinalRelaxationLimit);
    }

    private static Scenario Platform() => PlatformDryRun.Example() with
    {
        HazardPerMinuteAtOneStep = 1000, HazardGrowth = 1, NoiseHazardPerMinute = 0, WeightComputeError = 1, WeightSystemCrash = 0, WeightHang = 0, WeightWhea = 0,
    };

    private static PlatformConfig PlatformCfg(Scenario sc) => new()
    {
        StartCo = [.. sc.SingleThreshold.Select(v => v + 2)], NoCrashLimit = true, NoFinalRelaxationLimit = true, MaxSystemCrashes = 200, MinGainMHz = 0,
    };

    [Fact]
    public void Phasen_2_und_3_werten_einen_Absturz_vor_bestaetigtem_Setzen_ebenso_als_ohne_Ergebnis()
    {
        var sc = Platform();
        var clean = PlatformDryRun.Execute(PlatformCfg(sc), sc, 1);
        Assert.Equal(PlatformPhase.Done, clean.State.Phase);

        var world = new SimWorld(sc, 1);
        var store = new InMemoryStateStore<PlatformState>();
        var seen = new HashSet<string>();
        world.CrashOnWrite = (_, _) => store.Load() is { InFlight: { } t, InFlightWritten: false } && seen.Add($"{t.Kind}{t.BoostLimitMHz}{string.Join(',', t.Shaper)}/{string.Join(',', t.Co)}");
        var r = PlatformDryRun.Execute(PlatformCfg(sc), sc, 1, world, store);
        Assert.Equal(PlatformPhase.Done, r.State.Phase);
        Assert.Equal(clean.State.Co, r.State.Co);
        Assert.Equal(clean.State.Shaper, r.State.Shaper);
        Assert.Equal(clean.State.BoostLimitMHz, r.State.BoostLimitMHz);
        Assert.Equal(clean.State.TrialsRun, r.State.TrialsRun);
        Assert.Equal(seen.Count, r.State.SystemCrashes);
        Assert.Equal(0, r.State.IdleReliefs);
    }

    [Fact]
    public void Phasen_2_und_3_kommen_auch_bei_dauerndem_Absturz_beim_Setzen_zum_Ende()
    {
        var sc = Platform();
        var world = new SimWorld(sc, 1);
        var store = new InMemoryStateStore<PlatformState>();
        world.CrashOnWrite = (_, _) => store.Load() is { InFlight: { Kind: PlatformTrialKind.Shaper }, InFlightWritten: false };
        var r = PlatformDryRun.Execute(PlatformCfg(sc), sc, 1, world, store);
        Assert.Equal(PlatformPhase.Done, r.State.Phase);
        Assert.All(r.State.Shaper, v => Assert.Equal(0, v));
        Assert.Equal(0, r.State.SystemCrashes % 3);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    public void Schlusspruefung_nimmt_zuletzt_CO_zurueck_ohne_die_Werksspannung_zu_ueberschreiten(int lifted)
    {
        var cfg = new PlatformConfig { StartCo = [-20, -9, -15], NoFinalRelaxationLimit = true };
        var log = new JsonlEventLog(new Harness(1));
        var opt = new PlatformOptimizer(cfg, log);
        var s = new PlatformState
        {
            Phase = PlatformPhase.Final, Co = [-20, -9, -15], ShaperStart = [0, 0, 0, 0, 0], Shaper = [lifted, lifted, 0, -2, 0], BoostStartMHz = 5750, BoostLimitMHz = 5800,
            RegionResult = new string?[5], RelaxUsed = new int[3],
        };
        var steps = 0;
        while (s.Phase == PlatformPhase.Final)
        {
            Assert.True(++steps < 100);
            var trial = opt.Next(s)!;
            PlatformGuard.Check(trial.Co, trial.Settings, s, cfg);
            Assert.True(trial.Co.Max() + trial.Shaper.Max() <= 0);
            opt.Apply(s, trial, new Observation(OutcomeKind.ComputeError, 5));
        }
        Assert.Equal(PlatformPhase.Halted, s.Phase);
        Assert.Contains("Rückfallwert", s.HaltDetail);
        Assert.All(s.Co, v => Assert.Equal(0, v));
        Assert.Equal(2 + 2 + 20 + 1, steps); // Taktgrenze, Curve Shaper, CO, dann die Prüfung mit CO 0
    }

    [Theory]
    [InlineData(-9)]
    [InlineData(-2)]
    public void Eingangstest_nimmt_CO_zurueck_statt_anzuhalten_und_haelt_erst_beim_Rueckfallwert(int weakest)
    {
        var cfg = new PlatformConfig { StartCo = [-20, weakest, -15, -12], NoCrashLimit = true, NoFinalRelaxationLimit = true, Lift = new PlatformLift([0], [-21, weakest, -15, -12]) };
        Assert.Empty(cfg.Validate());
        (PlatformOptimizer, PlatformState) New() => (new PlatformOptimizer(cfg, new JsonlEventLog(new Harness(1))), new PlatformState
        {
            Co = (int[])cfg.StartCo.Clone(), ShaperStart = new int[5], Shaper = new int[5], BoostStartMHz = 5750, BoostLimitMHz = 5750, RegionResult = new string?[5], RelaxUsed = new int[4], NextTrialId = 1,
        });
        PlatformTrial Step(PlatformOptimizer opt, PlatformState s, Observation o)
        {
            var t = opt.Next(s)!;
            PlatformGuard.Check(t.Co, t.Settings, s, cfg);
            Assert.True(t.Co.Max() + t.Shaper.Max() <= 0); // nie mehr Spannung als ab Werk
            opt.Apply(s, t, o);
            return t;
        }

        var (opt, s) = New();
        // Eindeutiger Kern: nur dieser. Gruppe: nur sie. Einfrieren oder Volllast: alle. Hänger: erst beim zweiten Mal.
        Step(opt, s, new Observation(OutcomeKind.ComputeError, 5) { SuspectCores = [2] });
        Assert.Equal([-20, weakest, -14, -12], s.Co);
        Step(opt, s, new Observation(OutcomeKind.ComputeError, 5) { SuspectCores = [0, 3] });
        Assert.Equal([-19, weakest, -14, -11], s.Co);
        Step(opt, s, new Observation(OutcomeKind.SystemCrash, 5) { Part = "Lastwechsel" });
        Assert.Equal([-18, weakest + 1, -13, -10], s.Co);
        Step(opt, s, new Observation(OutcomeKind.Hang, 5));
        Assert.Equal([-18, weakest + 1, -13, -10], s.Co);
        Step(opt, s, new Observation(OutcomeKind.Hang, 5));
        Assert.Equal([-17, weakest + 2, -12, -9], s.Co);
        Assert.Contains("wiederholt", s.History[^1].Decision);
        Step(opt, s, new Observation(OutcomeKind.Pass, 12));
        // Kein tieferer Versuch mit Werten, die schon ohne ihn nicht bestanden haben.
        Assert.Equal(PlatformTrialKind.Shaper, Step(opt, s, new Observation(OutcomeKind.Pass, 12)).Kind);
        Assert.Contains(s.LiftNotes, n => n.Contains("entfällt"));

        // Unverändert bestanden: Der Anhebungsversuch findet statt wie bisher.
        (opt, s) = New();
        Step(opt, s, new Observation(OutcomeKind.Pass, 12));
        Assert.Equal(PlatformPhase.Lift, s.Phase);

        // Nie bestanden, auch im Leerlauf: Schluss erst bei CO 0.
        foreach (var part in new[] { "Lastwechsel", "Leerlauf" })
        {
            (opt, s) = New();
            var last = new PlatformTrial();
            for (var n = 0; s.Phase == PlatformPhase.Baseline; n++) { Assert.True(n < 100); last = Step(opt, s, new Observation(OutcomeKind.SystemCrash, 5) { Part = part }); }
            Assert.Equal(PlatformPhase.Halted, s.Phase);
            Assert.Contains("Rückfallwert", s.HaltDetail);
            Assert.All(last.Co, v => Assert.Equal(0, v));
            Assert.All(s.Shaper, v => Assert.Equal(0, v));
        }
    }

    [Fact]
    public void Lauf_kommt_nach_nicht_bestandenem_Eingangstest_von_selbst_zum_Ende()
    {
        var sc = Platform();
        var cfg = PlatformCfg(sc) with { StartCo = [.. sc.SingleThreshold.Select(v => v - 2)] };
        var r = PlatformDryRun.Execute(cfg, sc, 1);
        Assert.Equal(PlatformPhase.Done, r.State.Phase);
        Assert.Contains(r.State.History, h => h.Kind == PlatformTrialKind.Baseline && h.Outcome != OutcomeKind.Pass);
        Assert.All(Enumerable.Range(0, cfg.StartCo.Length), c => Assert.True(r.State.Co[c] > cfg.StartCo[c]));
    }
}
