using CoTuner.Core;
using CoTuner.Preflight;

namespace CoTuner.Tests;

/// <summary>Verfahren ab 0.30.0: Endprüfung, Stabilisieren über den Curve Shaper, Folgeschritte. Schritt für Schritt am Suchverfahren.</summary>
public class StabilizeTests
{
    private static PlatformConfig Config(params int[] co) => new() { StartCo = co, Stabilize = true, NoCrashLimit = true };

    private static (PlatformOptimizer Optimizer, PlatformState State) Manual(PlatformConfig cfg) => (new PlatformOptimizer(cfg, new NullEventLog()), new PlatformState
    {
        Co = (int[])cfg.StartCo.Clone(), Shaper = new int[5], ShaperStart = new int[5], BoostLimitMHz = 5750, BoostStartMHz = 5750,
        RegionResult = new string?[5], RelaxUsed = new int[cfg.StartCo.Length], NextTrialId = 1, Procedure = 2, Phase = PlatformPhase.Stabilize,
    });

    private static Observation Crash(string part, int? woken = null) =>
        new(OutcomeKind.SystemCrash, 3, Detail: $"Testteil {part}: eingefroren") { Part = part, SuspectCores = woken is { } w ? [w] : null };

    private static readonly Observation Pass = new(OutcomeKind.Pass, 60);

    private static PlatformTrial Step(PlatformOptimizer opt, PlatformState s, PlatformConfig cfg, Observation o)
    {
        var t = opt.Next(s)!;
        PlatformGuard.Check(t.Co, t.Settings, s, cfg); // jeder Test liegt innerhalb der Schranke
        opt.Apply(s, t, o);
        return t;
    }

    [Fact]
    public void Besteht_die_Endpruefung_sofort_ist_der_Lauf_fertig_und_nichts_wurde_veraendert()
    {
        var cfg = Config(-20, -22, -19, -21);
        var (opt, s) = Manual(cfg);
        var t = Step(opt, s, cfg, Pass);
        Assert.Equal(PlatformTrialKind.Stabilize, t.Kind);
        Assert.Equal(cfg.FinalMinutes, t.Minutes);
        Assert.Equal(PlatformPhase.Done, s.Phase);
        Assert.Null(opt.Next(s));
        Assert.Equal(cfg.StartCo, s.Co);
        Assert.All(s.Shaper, v => Assert.Equal(0, v));
        Assert.Equal(5750, s.BoostLimitMHz);
    }

    [Fact]
    public void Absturz_im_Lastwechsel_hebt_Maximum_in_Zweierschritten_bis_plus_6_dann_geht_CO_zurueck_und_Maximum_bleibt()
    {
        var cfg = Config(-20, -22, -19, -21);
        var (opt, s) = Manual(cfg);
        Step(opt, s, cfg, Crash("Lastwechsel"));
        Assert.Equal(new[] { 0, 0, 0, 0, 2 }, s.Shaper);
        Assert.Equal(cfg.StartCo, s.Co);
        Step(opt, s, cfg, Crash("Aufwärmen")); // Absturz kurz nach Testbeginn zählt wie der Lastwechsel
        Step(opt, s, cfg, Crash("Lastwechsel"));
        Assert.Equal(new[] { 0, 0, 0, 0, 6 }, s.Shaper);
        Assert.Equal(cfg.StartCo, s.Co);
        var t = Step(opt, s, cfg, Crash("Lastwechsel"));
        Assert.Equal(new[] { 0, 0, 0, 0, 6 }, t.Shaper);
        Assert.Equal(new[] { -19, -21, -18, -20 }, s.Co);
        Assert.Equal(new[] { 0, 0, 0, 0, 6 }, s.Shaper);
        Assert.Equal(PlatformPhase.Stabilize, s.Phase);
        // Bestanden mit angehobenem Maximum: einmal ein Punkt weniger.
        Step(opt, s, cfg, Pass);
        Assert.Equal(PlatformPhase.Trim, s.Phase);
        var trim = Step(opt, s, cfg, Pass);
        Assert.Equal(PlatformTrialKind.Trim, trim.Kind);
        Assert.Equal(new[] { 0, 0, 0, 0, 5 }, trim.Shaper);
        Assert.Equal(PlatformPhase.Done, s.Phase);
        Assert.Equal(new[] { 0, 0, 0, 0, 5 }, s.Shaper);
        Assert.Equal(new[] { -19, -21, -18, -20 }, s.Co);
        Assert.Null(opt.Next(s));
        Assert.Contains(s.StepNotes, n => n.Contains("Maximum auf +2 angehoben"));
    }

    [Fact]
    public void Scheitert_der_Versuch_mit_einem_Punkt_weniger_bleibt_der_bestandene_Stand()
    {
        var cfg = Config(-20, -22, -19, -21);
        var (opt, s) = Manual(cfg);
        Step(opt, s, cfg, Crash("Lastwechsel"));
        Step(opt, s, cfg, Pass);
        var trim = Step(opt, s, cfg, Crash("Lastwechsel"));
        Assert.Equal(new[] { 0, 0, 0, 0, 1 }, trim.Shaper);
        Assert.Equal(PlatformPhase.Done, s.Phase);
        Assert.Equal(new[] { 0, 0, 0, 0, 2 }, s.Shaper);
        Assert.Equal(cfg.StartCo, s.Co);
        Assert.Null(opt.Next(s));
    }

    [Fact]
    public void Anhebung_bleibt_unter_der_Werksspannung_des_schwaechsten_Kerns()
    {
        var cfg = Config(-20, -3, -19, -21); // Kern 1 auf -3: Maximum höchstens +3
        var (opt, s) = Manual(cfg);
        Step(opt, s, cfg, Crash("Lastwechsel"));
        Step(opt, s, cfg, Crash("Lastwechsel"));
        Assert.Equal(3, s.Shaper[4]);
        Assert.Equal(cfg.StartCo, s.Co);
        Step(opt, s, cfg, Crash("Lastwechsel"));
        Assert.Equal(new[] { -19, -2, -18, -20 }, s.Co);
        // Die Schranke lehnt mehr ab, auch wenn das Suchverfahren es verlangte.
        Assert.Throws<GuardViolationException>(() => PlatformGuard.Check(s.Co, new PlatformSettings(5750, [0, 0, 0, 0, 3]), s, cfg));
        Assert.Throws<GuardViolationException>(() => PlatformGuard.Check([-20, -20, -20, -20], new PlatformSettings(5750, [0, 0, 0, 0, 7]), s, cfg));
        Assert.Throws<GuardViolationException>(() => PlatformGuard.Check([-20, -20, -20, -20], new PlatformSettings(5750, [0, 0, 1, 0, 0]), s, cfg));
        Assert.Throws<GuardViolationException>(() => PlatformGuard.Check([-20, -20, -20, -20], new PlatformSettings(5750, [0, 0, 0, -1, 0]), s, cfg));
    }

    [Fact]
    public void Leerlauf_Volllast_und_Rechenfehler_haben_je_ihre_eigene_Folge()
    {
        var cfg = Config(-20, -22, -19, -21);
        var (opt, s) = Manual(cfg);
        // Eingefroren beim Aufwecken von Kern 1: nur dieser Kern geht zurück.
        Step(opt, s, cfg, Crash("Leerlauf", woken: 1));
        Assert.Equal(new[] { -20, -21, -19, -21 }, s.Co);
        Assert.All(s.Shaper, v => Assert.Equal(0, v));
        // Leerlauf ohne erkennbaren Kern: Minimum und Niedrig +3, CO bleibt.
        Step(opt, s, cfg, Crash("Leerlauf"));
        Assert.Equal(new[] { 3, 3, 0, 0, 0 }, s.Shaper);
        Assert.Equal(new[] { -20, -21, -19, -21 }, s.Co);
        // Absturz unter anhaltender Volllast: alle Kerne einen Punkt zurück, Curve Shaper bleibt.
        Step(opt, s, cfg, Crash("Volllast"));
        Assert.Equal(new[] { -19, -20, -18, -20 }, s.Co);
        Assert.Equal(new[] { 3, 3, 0, 0, 0 }, s.Shaper);
        // Rechenfehler mit eindeutigem Kern: nur dieser Kern.
        Step(opt, s, cfg, new Observation(OutcomeKind.ComputeError, 9) { Part = "Lastwechsel", SuspectCores = [2] });
        Assert.Equal(new[] { -19, -20, -17, -20 }, s.Co);
        Assert.Equal(new[] { 3, 3, 0, 0, 0 }, s.Shaper);
        // Absturz, bevor das Setzen bestätigt war: kein Ergebnis, nichts ändert sich.
        Assert.True(opt.ApplyUnconfirmedStart(s, opt.Next(s)!));
        Assert.Equal(new[] { -19, -20, -17, -20 }, s.Co);
        Assert.Equal(new[] { 3, 3, 0, 0, 0 }, s.Shaper);
        Assert.Equal(PlatformPhase.Stabilize, s.Phase);
        Step(opt, s, cfg, Pass);
        Assert.Equal(PlatformPhase.Done, s.Phase); // Maximum war nie angehoben: kein Versuch mit einem Punkt weniger
    }

    [Fact]
    public void Nimmt_die_CPU_die_Anhebung_von_Maximum_nicht_an_geht_CO_zurueck_statt_anzuhalten()
    {
        var cfg = Config(-20, -22, -19, -21);
        var (opt, s) = Manual(cfg);
        Step(opt, s, cfg, Crash("Lastwechsel"));
        var t = opt.Next(s)!;
        Assert.True(opt.ReplaceRefusedIdleRaise(s, t, new PlatformSettings(5750, [0, 0, 0, 0, 0])));
        Assert.Equal(new[] { 0, 0, 0, 0, 0 }, s.Shaper);
        Assert.Equal(new[] { -19, -21, -18, -20 }, s.Co);
        Assert.NotEqual(PlatformPhase.Halted, s.Phase);
        // Danach wird nicht erneut angehoben.
        Step(opt, s, cfg, Crash("Lastwechsel"));
        Assert.Equal(new[] { 0, 0, 0, 0, 0 }, s.Shaper);
        Assert.Equal(new[] { -18, -20, -17, -19 }, s.Co);
    }

    [Fact]
    public void Folgeschritt_tiefer_hebt_Maximum_an_und_senkt_CO_bis_eine_Pruefung_scheitert_der_letzte_bestandene_Stand_bleibt()
    {
        var cfg = Config(-20, -22, -19, -21);
        var (opt, s) = Manual(cfg);
        Assert.False(opt.Begin(s, PlatformRequest.Deepen)); // nur an einem abgeschlossenen Lauf
        Step(opt, s, cfg, Pass);
        Assert.True(opt.Begin(s, PlatformRequest.Deepen));
        var t = Step(opt, s, cfg, Pass);
        Assert.Equal(PlatformTrialKind.Deepen, t.Kind);
        Assert.Equal(new[] { -21, -23, -20, -22 }, t.Co);
        Assert.Equal(new[] { 0, 0, 0, 0, 2 }, t.Shaper);
        // Zweiter Punkt: Absturz im Lastwechsel hebt Maximum weiter an und prüft dieselben CO-Werte erneut.
        t = Step(opt, s, cfg, Crash("Lastwechsel"));
        Assert.Equal(new[] { -22, -24, -21, -23 }, t.Co);
        Assert.Equal(new[] { -21, -23, -20, -22 }, s.Co);
        t = Step(opt, s, cfg, Pass);
        Assert.Equal(new[] { -22, -24, -21, -23 }, t.Co);
        Assert.Equal(new[] { 0, 0, 0, 0, 4 }, t.Shaper);
        // Dritter Punkt: Einfrieren beim Aufwecken von Kern 0 hält nur ihn fest.
        Step(opt, s, cfg, Crash("Leerlauf", woken: 0));
        t = Step(opt, s, cfg, Pass);
        Assert.Equal(new[] { -22, -25, -22, -24 }, t.Co);
        // Vierter Punkt scheitert unter Volllast: Ende, der bestandene Stand bleibt.
        Step(opt, s, cfg, Crash("Volllast"));
        Assert.Equal(PlatformPhase.Done, s.Phase);
        Assert.Equal(new[] { -22, -25, -22, -24 }, s.Co);
        Assert.Equal(new[] { 0, 0, 0, 0, 4 }, s.Shaper);
        Assert.Null(opt.Next(s));
    }

    [Fact]
    public void Folgeschritt_Taktgrenze_endet_mit_einer_Endpruefung_und_faellt_bei_Fehler_auf_das_bestandene_Ergebnis_zurueck()
    {
        var cfg = Config(-20, -22, -19, -21) with { MinGainMHz = 0 };
        var (opt, s) = Manual(cfg);
        Step(opt, s, cfg, Pass);
        Assert.True(opt.Begin(s, PlatformRequest.Boost));
        var t = Step(opt, s, cfg, new Observation(OutcomeKind.ComputeError, 3));
        Assert.Equal(PlatformTrialKind.Boost, t.Kind);
        Assert.Equal(5775, t.BoostLimitMHz);
        // Kein Schritt übernommen: Der Stand ist der schon bestandene, eine weitere Endprüfung entfällt.
        while (opt.Next(s) is { } next)
        {
            Assert.NotEqual(PlatformTrialKind.Final, next.Kind);
            opt.Apply(s, next, new Observation(OutcomeKind.ComputeError, 3));
        }
        Assert.Equal(PlatformPhase.Done, s.Phase);
        Assert.Equal(5750, s.BoostLimitMHz);
        Assert.Equal(cfg.StartCo, s.Co);
    }

    [Fact]
    public void Voller_Test_laeuft_in_der_Reihenfolge_Aufwaermen_Lastwechsel_Volllast_und_der_Vortest_weckt_den_Kern()
    {
        Assert.Equal((120, 480, 120), HardwareStressPort.Split(720));
        Assert.Equal((180, 1800, 720), HardwareStressPort.Split(2700)); // Endprüfung 60 min: 45 min Last, dazu 15 min Leerlauf
        var stages = LoadChangeProfile.PretestStages(16, 8, wakeCore: 11);
        var wakes = stages.Skip(stages.Count - LoadChangeProfile.PretestWakes).ToList();
        Assert.All(wakes, x => { Assert.Equal(new[] { 11 }, Assert.Single(x.Layers).Cores); Assert.True(x.Layers[0].Light); Assert.Equal(LoadChangeProfile.WakeRestSeconds, x.PauseSeconds); });
        Assert.Equal(LoadChangeProfile.PretestStages(16, 8).Count + LoadChangeProfile.PretestWakes, stages.Count);
    }

    [Fact]
    public void Vermerk_des_Testteils_nennt_im_Leerlauf_den_geweckten_Kern()
    {
        var dir = Directory.CreateTempSubdirectory("cotuner-marker-").FullName;
        try
        {
            var path = Path.Combine(dir, "testteil.txt");
            File.WriteAllText(path, "103;Leerlauf;11");
            Assert.Equal("Leerlauf", HardwareStressPort.ReadMarker(path, 103));
            Assert.Equal(11, HardwareStressPort.ReadMarkerCore(path, 103));
            Assert.Null(HardwareStressPort.ReadMarkerCore(path, 104));
            File.WriteAllText(path, "103;Leerlauf");
            Assert.Equal("Leerlauf", HardwareStressPort.ReadMarker(path, 103));
            Assert.Null(HardwareStressPort.ReadMarkerCore(path, 103));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
