using CoTuner.Preflight;
using CoTuner.Core;
using CoTuner.Simulation;

namespace CoTuner.Tests;

/// <summary>Phasen 2 (Curve Shaper) und 3 (Taktgrenze mit CO-Nachtest) gegen die nachgebildete CPU.</summary>
public class PlatformSearchTests
{
    /// <summary>Vier Kerne, drei Bereiche. Fehler treten jenseits der Grenze sicher und sofort als Rechenfehler auf.</summary>
    private static Scenario Sharp(Func<PlatformModel, PlatformModel>? change = null)
    {
        var model = new PlatformModel
        {
            StockBoostLimitMHz = 5700,
            BootShaper = [0, 0, 0],
            RegionSlack = [[0, 3, 5], [2, 4, 0], [1, 0, 6], [4, 2, 0]],
            BoostHeadroomMHz = [60, 60, 60, 60],
            LightBaseMHz = [5600, 5600, 5600, 5600],
            FullMHzPerShaperPoint = [10, 10, 10],
        };
        return new Scenario
        {
            Name = "scharf", SingleThreshold = [-20, -18, -22, -19],
            HazardPerMinuteAtOneStep = 1000, HazardGrowth = 1,
            WeightComputeError = 1, WeightWhea = 0, WeightSystemCrash = 0, WeightHang = 0,
            Platform = change is null ? model : change(model),
        };
    }

    private static PlatformConfig Config(Scenario sc, Func<PlatformConfig, PlatformConfig>? change = null)
    {
        var cfg = new PlatformConfig { StartCo = Enumerable.Range(0, sc.CoreCount).Select(sc.EffectiveComboThreshold).ToArray() };
        return change is null ? cfg : change(cfg);
    }

    private static void AssertRestored(PlatformDryRunResult r, Scenario sc)
    {
        Assert.All(r.World.ReadOffsets(), v => Assert.Equal(0, v));
        Assert.Equal(sc.Platform!.StockBoostLimitMHz, r.World.Read().BoostLimitMHz);
        Assert.Equal(sc.Platform.BootShaper, r.World.Read().Shaper);
    }

    [Fact]
    public void Curve_Shaper_sinkt_je_Bereich_bis_zum_schwaechsten_Kern()
    {
        var sc = Sharp();
        var cfg = Config(sc, c => c with { BoostStepMHz = 0 });
        var r = PlatformDryRun.Execute(cfg, sc, 1);
        Assert.Equal(PlatformPhase.Done, r.State.Phase);
        // Je Bereich bestimmt die kleinste Reserve über alle Kerne: 0, 0 und 0 -> nichts geht.
        Assert.Equal(new[] { 0, 0, 0 }, r.State.Shaper);
        Assert.Equal(cfg.StartCo, r.State.Co);
        AssertRestored(r, sc);

        var sc2 = Sharp(m => m with { RegionSlack = [[0, 3, 5], [2, 4, 1], [1, 2, 6], [4, 2, 3]] });
        var r2 = PlatformDryRun.Execute(Config(sc2, c => c with { BoostStepMHz = 0 }), sc2, 1);
        Assert.Equal(PlatformPhase.Done, r2.State.Phase);
        Assert.Equal(new[] { 0, -2, -1 }, r2.State.Shaper);
        Assert.StartsWith("Fehler bei -1", r2.State.RegionResult[0]);
        Assert.StartsWith("Fehler bei -3", r2.State.RegionResult[1]);
        AssertRestored(r2, sc2);
    }

    [Fact]
    public void Taktregel_weitersuchen_senkt_einen_Bereich_ohne_Gewinn_bis_zum_Fehler_und_oeffnet_geschlossene_Bereiche_wieder()
    {
        var sc = Sharp(m => m with { RegionSlack = [[0, 8, 0], [0, 8, 0], [0, 8, 0], [0, 8, 0]], FullMHzPerShaperPoint = [10, 0, 10], LightRegion = 0 });
        var stop = Config(sc, c => c with { BoostStepMHz = 0 });
        var go = stop with { NoGainStop = true };
        Assert.Equal(stop.Hash(), go.Hash()); // die Wahl gehört nicht zum Prüfwert
        var r = PlatformDryRun.Execute(go, sc, 1);
        Assert.Equal(PlatformPhase.Done, r.State.Phase);
        Assert.Equal(-8, r.State.Shaper[1]);  // bis zur Fehlergrenze, bestandene Schritte bleiben
        Assert.DoesNotContain(r.State.RegionResult, x => x?.Contains(PlatformOptimizer.NoGainClosed) == true);

        // Stand eines Laufs mit "aufhören": Bereich 1 wegen fehlenden Gewinns geschlossen, Bereich 2 gerade in Arbeit.
        PlatformState Mid() => new()
        {
            Phase = PlatformPhase.Shaper, Region = 2, Co = [0, 0, 0, 0], Shaper = [0, 0, -1], ShaperStart = [0, 0, 0],
            RegionResult = ["Fehler bei -1 (ComputeError)", PlatformOptimizer.NoGainClosed + ", zurück auf 0", null], RelaxUsed = new int[4],
            RegionScores = [5000, 5010], RegionValues = [0, -1], LastNoGainStop = false,
        };
        var log = new NullEventLog();
        var s = Mid();
        Assert.True(new PlatformOptimizer(go, log).ApplyGainRule(s));
        Assert.Null(s.RegionResult[1]);                                  // wieder offen
        Assert.StartsWith("Fehler bei -1", s.RegionResult[0]);           // durch Fehler fertig: bleibt
        Assert.Equal(2, s.Region);                                       // der laufende Bereich wird zuerst beendet
        Assert.Equal(true, s.LastNoGainStop);
        // Der wieder geöffnete Bereich wird nachgeholt, bevor es zur nächsten Phase geht.
        s.RegionResult[2] = "Wertebereich ausgeschöpft"; s.Region = 3;
        var next = new PlatformOptimizer(go, log).Next(s);
        Assert.Equal((PlatformTrialKind.Shaper, 1), (next!.Kind, next.Region!.Value));
        // Nicht mehr in der Curve-Shaper-Phase: nichts wird geöffnet.
        var later = Mid(); later.Phase = PlatformPhase.Boost;
        new PlatformOptimizer(go, log).ApplyGainRule(later);
        Assert.NotNull(later.RegionResult[1]);
        // Wechsel zurück auf "aufhören": Die Gewinnmessung beginnt beim jetzigen Wert neu, der bestätigte Wert bleibt.
        var back = Mid(); back.LastNoGainStop = true;
        Assert.True(new PlatformOptimizer(stop, log).ApplyGainRule(back));
        Assert.Empty(back.RegionScores);
        Assert.Equal(-1, back.Shaper[2]);
        Assert.NotNull(back.RegionResult[1]);
    }

    [Fact]
    public void Bereich_ohne_Leistungsgewinn_wird_beendet_und_zurueckgenommen()
    {
        // Bereich 1 verträgt 8 Punkte, bringt aber keinen Takt: nach drei Schritten ohne Gewinn zurück auf den Ausgangswert.
        var sc = Sharp(m => m with { RegionSlack = [[0, 8, 0], [0, 8, 0], [0, 8, 0], [0, 8, 0]], FullMHzPerShaperPoint = [10, 0, 10], LightRegion = 0 });
        var r = PlatformDryRun.Execute(Config(sc, c => c with { BoostStepMHz = 0 }), sc, 1);
        Assert.Equal(PlatformPhase.Done, r.State.Phase);
        Assert.Equal(new[] { 0, 0, 0 }, r.State.Shaper);
        Assert.Contains("kein Leistungsgewinn", r.State.RegionResult[1]);
        Assert.Equal(3, r.State.History.Count(h => h.Kind == PlatformTrialKind.Shaper && h.Region == 1));

        // Mit abgeschalteter Regel sinkt derselbe Bereich bis zur Grenze.
        var r2 = PlatformDryRun.Execute(Config(sc, c => c with { BoostStepMHz = 0, MinGainMHz = 0 }), sc, 1);
        Assert.Equal(new[] { 0, -8, 0 }, r2.State.Shaper);
    }

    [Fact]
    public void Taktgrenze_steigt_bis_zum_ersten_Fehler_und_nimmt_CO_eines_zuordenbaren_Kerns_zurueck()
    {
        // Kern 1 verträgt nur +40 MHz, je zurückgenommenem CO-Punkt 15 MHz mehr. Alle anderen +60 MHz.
        var sc = Sharp(m => m with { BoostHeadroomMHz = [60, 40, 60, 60] });
        var cfg = Config(sc);
        var r = PlatformDryRun.Execute(cfg, sc, 1);
        Assert.Equal(PlatformPhase.Done, r.State.Phase);
        // +25 geht direkt. +50: Fehler an Kern 1, CO -18 -> -17 (Reserve 55), besteht. +75: Kern 1 zweimal zurück reicht (85),
        // danach scheitern die anderen Kerne (60) mit je zwei Rücknahmen (90)... also besteht +75 erst nach Rücknahmen an allen.
        Assert.True(r.State.BoostLimitMHz >= 5750);
        Assert.True(r.State.Co[1] > cfg.StartCo[1]);
        for (var i = 0; i < 4; i++) Assert.InRange(r.State.Co[i], cfg.StartCo[i], 0);
        Assert.Contains(r.State.History, h => h.Decision.Contains("Fehler an Kern 1: CO auf -17 zurückgenommen"));
        // CO wurde nie tiefer gesetzt als das Ergebnis der Phase 1.
        Assert.All(r.World.WriteHistory, v => { for (var i = 0; i < 4; i++) Assert.True(v[i] >= cfg.StartCo[i]); });
        Assert.All(r.World.PlatformHistory, s => Assert.InRange(s.BoostLimitMHz, 5700, 5900));
        AssertRestored(r, sc);
    }

    [Fact]
    public void Taktschritt_ohne_Rueckname_wird_bei_Fehler_verworfen()
    {
        var sc = Sharp();
        var r = PlatformDryRun.Execute(Config(sc, c => c with { MaxCoRelaxPerCore = 0 }), sc, 1);
        Assert.Equal(PlatformPhase.Done, r.State.Phase);
        Assert.Equal(5750, r.State.BoostLimitMHz); // +25 und +50 liegen innerhalb der 60 MHz, +75 nicht
        Assert.Equal(Config(sc).StartCo, r.State.Co);
        Assert.Contains("Fehler bei 5775 MHz", r.State.BoostResult);
    }

    [Fact]
    public void Hoehere_Taktgrenze_ohne_Taktgewinn_wird_nicht_uebernommen()
    {
        // Die Kerne erreichen bei geringer Last nur etwa 5350 MHz; die Grenze von 5700 MHz begrenzt sie gar nicht.
        var sc = Sharp(m => m with { LightBaseMHz = [5200, 5200, 5200, 5200] });
        var r = PlatformDryRun.Execute(Config(sc), sc, 1);
        Assert.Equal(PlatformPhase.Done, r.State.Phase);
        Assert.Equal(5700, r.State.BoostLimitMHz);
        Assert.Contains("kein Taktgewinn", r.State.BoostResult);
    }

    [Fact]
    public void Einfrieren_waehrend_eines_Tests_zaehlt_als_Fehler_und_der_Lauf_setzt_fort()
    {
        var sc = Sharp(m => m with { RegionSlack = [[0, 3, 5], [2, 4, 1], [1, 2, 6], [4, 2, 3]] });
        var world = new SimWorld(sc, 1);
        // Test 3 ist der erste Schritt in Bereich 1 (-1), der eigentlich bestehen würde.
        world.ForcedOutcomes[3] = new Observation(OutcomeKind.SystemCrash, 2);
        var r = PlatformDryRun.Execute(Config(sc, c => c with { BoostStepMHz = 0 }), sc, 1, world);
        Assert.Equal(PlatformPhase.Done, r.State.Phase);
        Assert.Equal(1, r.World.Reboots);
        Assert.Equal(1, r.State.SystemCrashes);
        Assert.Equal(new[] { 0, 0, -1 }, r.State.Shaper);
        Assert.Contains("SystemCrash", r.State.RegionResult[1]);
        // Der eingefrorene Test wurde nicht wiederholt: genau ein Versuch für Bereich 1.
        Assert.Single(r.State.History, h => h.Region == 1);
        AssertRestored(r, sc);
    }

    [Fact]
    public void Fehler_in_der_Schlusspruefung_nimmt_erst_die_Taktgrenze_und_dann_den_Curve_Shaper_zurueck()
    {
        var sc = Sharp(m => m with { RegionSlack = [[0, 3, 5], [2, 4, 1], [1, 2, 6], [4, 2, 3]] });
        var cfg = Config(sc, c => c with { MaxCoRelaxPerCore = 0 });
        var clean = PlatformDryRun.Execute(cfg, sc, 1);
        Assert.Equal(new[] { 0, -2, -1 }, clean.State.Shaper);
        Assert.Equal(5750, clean.State.BoostLimitMHz);
        var final = clean.State.History.Single(h => h.Kind == PlatformTrialKind.Final).Trial;

        var world = new SimWorld(sc, 1);
        world.ForcedOutcomes[final] = new Observation(OutcomeKind.Hang, 30);
        world.ForcedOutcomes[final + 1] = new Observation(OutcomeKind.ComputeError, 30);
        world.ForcedOutcomes[final + 2] = new Observation(OutcomeKind.ComputeError, 30);
        var r = PlatformDryRun.Execute(cfg, sc, 1, world);
        Assert.Equal(PlatformPhase.Done, r.State.Phase);
        Assert.Equal(5700, r.State.BoostLimitMHz);
        Assert.Equal(new[] { 0, -1, 0 }, r.State.Shaper);
        Assert.Equal(3, r.State.FinalRelaxations);
        AssertRestored(r, sc);
    }

    [Fact]
    public void Lauf_beginnt_nur_vom_Rueckfallwert_und_schreibt_sonst_nichts()
    {
        var sc = Sharp() with { BootOffset = -5 };
        var r = PlatformDryRun.Execute(Config(sc), sc, 1);
        Assert.Equal(PlatformPhase.Halted, r.State.Phase);
        Assert.Equal(0, r.World.Writes);
        Assert.Equal(0, r.World.PlatformWrites);
    }

    [Fact]
    public void Nicht_bestandener_Eingangstest_haelt_den_Lauf_an_und_stellt_den_Ausgangszustand_wieder_her()
    {
        var sc = Sharp();
        var cfg = new PlatformConfig { StartCo = [-21, -18, -22, -19] }; // Kern 0 einen Punkt jenseits seiner Grenze
        var r = PlatformDryRun.Execute(cfg, sc, 1);
        Assert.Equal(PlatformPhase.Halted, r.State.Phase);
        Assert.Contains("Phase 1 wiederholen", r.State.HaltDetail);
        Assert.Single(r.State.History);
        AssertRestored(r, sc);
    }

    [Fact]
    public void Abweichendes_Zuruecklesen_haelt_den_Lauf_an()
    {
        var sc = Sharp();
        var world = new SimWorld(sc, 1) { CorruptWriteNumber = 3 };
        var r = PlatformDryRun.Execute(Config(sc), sc, 1, world);
        Assert.Equal(PlatformPhase.Halted, r.State.Phase);
        Assert.Contains("weichen ab", r.State.HaltDetail);
    }

    [Fact]
    public void Zugang_des_Suchlaufs_laesst_nur_den_festen_Wertebereich_zu()
    {
        Assert.True(CoTuner.Zen.ZenPlatformPort.IsShaperAllowed(0, 0));
        Assert.True(CoTuner.Zen.ZenPlatformPort.IsShaperAllowed(4, -50));
        Assert.False(CoTuner.Zen.ZenPlatformPort.IsShaperAllowed(4, -51));
        Assert.False(CoTuner.Zen.ZenPlatformPort.IsShaperAllowed(2, 1));
        Assert.True(CoTuner.Zen.ZenPlatformPort.IsShaperAllowed(0, 15));
        Assert.True(CoTuner.Zen.ZenPlatformPort.IsShaperAllowed(1, 15));
        Assert.False(CoTuner.Zen.ZenPlatformPort.IsShaperAllowed(1, 16));
        Assert.False(CoTuner.Zen.ZenPlatformPort.IsShaperAllowed(5, 0));
        // Der Bereich Maximum darf für den Anhebungsversuch bis +3 gesetzt werden, kein anderer oberer Bereich über 0.
        Assert.True(CoTuner.Zen.ZenPlatformPort.IsShaperAllowed(4, 6)); // ab 0.30.0: Maximum bis +6
        Assert.False(CoTuner.Zen.ZenPlatformPort.IsShaperAllowed(4, 7));
        Assert.Equal(PlatformConfig.HardTopLiftCeiling, CoTuner.Zen.ZenPlatformPort.MaxTopLift);
        Assert.False(CoTuner.Zen.ZenPlatformPort.IsShaperAllowed(3, 1));
        Assert.True(CoTuner.Zen.ZenPlatformPort.IsBoostAllowed(5750, 5750));
        Assert.True(CoTuner.Zen.ZenPlatformPort.IsBoostAllowed(5950, 5750));
        Assert.False(CoTuner.Zen.ZenPlatformPort.IsBoostAllowed(5975, 5750));
        Assert.False(CoTuner.Zen.ZenPlatformPort.IsBoostAllowed(5725, 5750));
        Assert.False(CoTuner.Zen.ZenPlatformPort.IsBoostAllowed(5760, 5750));
        // Anderes Modell, anderer Ausgangswert: vom gelesenen Wert bis 200 MHz darüber, nie darunter, nie über 5950.
        Assert.True(CoTuner.Zen.ZenPlatformPort.IsBoostAllowed(5450, 5450));
        Assert.True(CoTuner.Zen.ZenPlatformPort.IsBoostAllowed(5650, 5450));
        Assert.False(CoTuner.Zen.ZenPlatformPort.IsBoostAllowed(5675, 5450));
        Assert.False(CoTuner.Zen.ZenPlatformPort.IsBoostAllowed(5425, 5450));
        Assert.True(CoTuner.Zen.ZenPlatformPort.IsBoostAllowed(5950, 5850));
        Assert.False(CoTuner.Zen.ZenPlatformPort.IsBoostAllowed(5975, 5850));
        Assert.False(CoTuner.Zen.ZenPlatformPort.IsBoostAllowed(4400, 4400));
        Assert.False(CoTuner.Zen.ZenPlatformPort.IsBoostAllowed(5460, 5460));
        // Derselbe Wert für alle drei Temperaturstufen: -3 in Taktbereich 4.
        Assert.Equal(0xFDFDFD84u, CoTuner.Zen.ZenPlatformPort.ShaperArgument(4, -3));
        Assert.Equal(0x00000081u, CoTuner.Zen.ZenPlatformPort.ShaperArgument(1, 0));
        // Zurücklesen: gleiche Werte je Stufe ergeben einen Wert je Taktbereich; ungleiche fasst der Lauf nicht an.
        var same = new ZenReadout("GraniteRidge", 0, 0x6E, 0, [5775, 0, 0, 0, 0, 0], 0x84, 0, [0, 1, 2, 3, 0xFDFDFD04, 0]);
        var settings = CoTuner.Zen.ZenPlatformPort.ToSettings(same);
        Assert.Equal(5775, settings.BoostLimitMHz);
        Assert.Equal(new[] { 0, 0, 0, 0, -3 }, settings.Shaper);
        Assert.Throws<ZenUnavailableException>(() => CoTuner.Zen.ZenPlatformPort.ToSettings(same with { CurveShaperArgs = [0, 1, 0x0000FF02, 3, 4, 0] }));
        Assert.Throws<ZenUnavailableException>(() => CoTuner.Zen.ZenPlatformPort.ToSettings(same with { CurveShaperArgs = [0, 0, 0, 0, 0, 0] }));
    }

    [Fact]
    public void Werkzeugfehler_wird_wiederholt_und_ein_fremder_Zustand_beim_Fortsetzen_haelt_an_ohne_zu_schreiben()
    {
        var sc = Sharp(m => m with { RegionSlack = [[0, 3, 5], [2, 4, 1], [1, 2, 6], [4, 2, 3]] });
        var cfg = Config(sc, c => c with { BoostStepMHz = 0 });
        var world = new SimWorld(sc, 1);
        world.ForcedOutcomes[3] = new Observation(OutcomeKind.ToolError, 1, Detail: "Protokoll nicht lesbar");
        var r = PlatformDryRun.Execute(cfg, sc, 1, world);
        Assert.Equal(PlatformPhase.Done, r.State.Phase);
        Assert.Equal(new[] { 0, -2, -1 }, r.State.Shaper); // gleiches Ergebnis wie ohne den Werkzeugfehler
        Assert.Contains(r.State.History, h => h.Decision.Contains("Test wird wiederholt"));

        // Fortsetzen, während auf der CPU ein Wert steht, den der Lauf nie gesetzt hat.
        var store = new InMemoryStateStore<PlatformState>();
        var w2 = new SimWorld(sc, 1);
        w2.ForcedOutcomes[3] = new Observation(OutcomeKind.SystemCrash, 1);
        using var log = new JsonlEventLog(w2);
        Assert.Throws<SimulatedSystemCrashException>(() => new PlatformRunner(cfg, w2, w2, w2, store, log, w2).Run(false));
        w2.Reboot();
        w2.Write(new PlatformSettings(5825, [0, 0, 0]));
        var (writes, coWrites) = (w2.PlatformWrites, w2.Writes);
        var state = new PlatformRunner(cfg, w2, w2, w2, store, log, w2).Run(true);
        Assert.Equal(PlatformPhase.Halted, state.Phase);
        Assert.Contains("UNERWARTET", state.HaltDetail);
        Assert.Equal(writes, w2.PlatformWrites);
        Assert.Equal(coWrites, w2.Writes);
        Assert.Equal(5825, w2.Read().BoostLimitMHz);
    }

    [Fact]
    public void Bericht_wertet_die_Taktgrenze_je_CCD_aus_und_nennt_ein_CCD_das_weit_unter_der_Grenze_liegt()
    {
        // Beispielwerte für einen X3D-Prozessor: CCD0 (3D-V-Cache) weit unter der Taktgrenze, CCD1 knapp darunter.
        var s = new PlatformState { BoostStartMHz = 5750, BoostLimitMHz = 5775, BoostBaseTopMHz = [5440, 5700], LastTopMHz = [5441, 5722] };
        var lines = PlatformReport.BoostPerCcd(s, new PlatformConfig { StartCo = [0, 0], BoostMinGainMHz = 8 });
        Assert.Contains(lines, l => l.Contains("CCD0: 5440 -> 5441 MHz") && l.Contains("310 MHz unter der Taktgrenze") && l.Contains("kann hier nichts bewirken") && l.Contains("kein Gewinn über der Messschwelle von 8 MHz"));
        Assert.Contains(lines, l => l.Contains("CCD1: 5700 -> 5722 MHz") && l.Contains("Abstand zur Taktgrenze vorher 50 MHz") && l.Contains("Gewinn +22 MHz"));
        // Messung zu unsicher: Der Bericht behauptet weder Gewinn noch "kein Gewinn".
        var unsure = PlatformReport.BoostPerCcd(s, new PlatformConfig { StartCo = [0, 0], BoostMinGainMHz = 0 });
        Assert.Contains(unsure, l => l.Contains("nicht bewertet"));
        Assert.Contains(unsure, l => l.Contains("ob sie Takt bringen, ist nicht belegt"));
        Assert.DoesNotContain(unsure, l => l.Contains("kein Gewinn über"));
        // Ohne Messung vor Phase 3 gibt es keine Zeilen.
        Assert.Empty(PlatformReport.BoostPerCcd(new PlatformState { BoostStartMHz = 5750, BoostLimitMHz = 5750 }, new PlatformConfig { StartCo = [0, 0] }));
    }

    private static (PlatformOptimizer Optimizer, PlatformState State) Manual(PlatformConfig cfg) => (new PlatformOptimizer(cfg, new NullEventLog()), new PlatformState
    {
        Co = (int[])cfg.StartCo.Clone(), Shaper = new int[5], ShaperStart = new int[5], BoostLimitMHz = 5750, BoostStartMHz = 5750,
        RegionResult = new string?[5], RelaxUsed = new int[cfg.StartCo.Length], NextTrialId = 1,
    });

    private static Observation IdleFreeze => new(OutcomeKind.SystemCrash, 3, Detail: "Testteil Leerlauf: eingefroren") { Part = "Leerlauf" };

    [Fact]
    public void Einfrieren_im_Leerlauf_hebt_die_unteren_Bereiche_des_Curve_Shapers_an_und_wiederholt_denselben_Test()
    {
        var cfg = new PlatformConfig { StartCo = [-20, -22, -9, -21], MaxSystemCrashes = 20 }; // schwächster Kern -9: Obergrenze 9 - 2 = +7
        Assert.Equal(7, cfg.IdleCap);
        var (opt, s) = Manual(cfg);
        var t = opt.Next(s)!;
        Assert.Equal(PlatformTrialKind.Baseline, t.Kind);
        opt.Apply(s, t, IdleFreeze);
        Assert.Equal(new[] { 3, 3, 0, 0, 0 }, s.Shaper);
        Assert.Equal(PlatformPhase.Baseline, s.Phase);
        var again = opt.Next(s)!;
        Assert.Equal(PlatformTrialKind.Baseline, again.Kind);
        Assert.Equal(new[] { 3, 3, 0, 0, 0 }, again.Shaper);
        Assert.Equal(cfg.StartCo, again.Co);
        PlatformGuard.Check(again.Co, again.Settings, s, cfg);
        opt.Apply(s, again, IdleFreeze);
        opt.Apply(s, opt.Next(s)!, IdleFreeze);
        Assert.Equal(new[] { 7, 7, 0, 0, 0 }, s.Shaper); // 6, dann an der Obergrenze 7
        Assert.Equal(3, s.IdleReliefs);
        // Curve Shaper ausgeschöpft: Jetzt gehen alle CO-Werte einen Punkt zurück, höchstens dreimal, dann hält der Lauf an.
        opt.Apply(s, opt.Next(s)!, IdleFreeze);
        Assert.Equal(new[] { -19, -21, -8, -20 }, s.Co);
        opt.Apply(s, opt.Next(s)!, IdleFreeze);
        opt.Apply(s, opt.Next(s)!, IdleFreeze);
        Assert.Equal(3, s.IdleCoReliefs);
        Assert.Equal(PlatformPhase.Baseline, s.Phase);
        opt.Apply(s, opt.Next(s)!, IdleFreeze);
        Assert.Equal(PlatformPhase.Halted, s.Phase);
        Assert.Contains("Einfrieren im Leerlauf", s.HaltDetail);
    }

    [Fact]
    public void Suchlauf_senkt_nur_die_oberen_Bereiche_erst_um_1_dann_um_2_und_prueft_nach_einem_Fehler_den_Zwischenwert()
    {
        var cfg = new PlatformConfig { StartCo = [-20, -20], BoostStepMHz = 0, MinGainMHz = 0, ShaperStep = 2, ShaperFirstStep = 1, ShaperFirstRegion = PlatformConfig.IdleRegions };
        Assert.Empty(cfg.Validate());
        var (opt, s) = Manual(cfg);
        var pass = new Observation(OutcomeKind.Pass, 10);
        var fail = new Observation(OutcomeKind.ComputeError, 3);
        opt.Apply(s, opt.Next(s)!, pass); // Eingangstest

        // Bereich 2 (Mittel): -1, -3, -5 scheitert, Zwischenwert -4 besteht.
        var t = opt.Next(s)!;
        Assert.Equal(2, t.Region);
        Assert.Equal(new[] { 0, 0, -1, 0, 0 }, t.Shaper);
        Assert.StartsWith("nicht abgesenkt", s.RegionResult[0]);
        Assert.StartsWith("nicht abgesenkt", s.RegionResult[1]);
        opt.Apply(s, t, pass);
        t = opt.Next(s)!;
        Assert.Equal(-3, t.Shaper[2]);
        opt.Apply(s, t, pass);
        t = opt.Next(s)!;
        Assert.Equal(-5, t.Shaper[2]);
        opt.Apply(s, t, fail);
        Assert.Equal(-3, s.Shaper[2]); // zwischen den Tests steht der bestätigte Wert
        Assert.Null(s.RegionResult[2]);
        t = opt.Next(s)!;
        Assert.Equal((2, -4), (t.Region!.Value, t.Shaper[2]));
        opt.Apply(s, t, pass);
        Assert.Equal(-4, s.Shaper[2]);
        Assert.Equal("Fehler bei -5, Zwischenwert -4 bestätigt", s.RegionResult[2]);

        // Bereich 3 (Hoch): Der erste, kleine Schritt scheitert; der Bereich ist mit einem Test fertig.
        t = opt.Next(s)!;
        Assert.Equal((3, -1), (t.Region!.Value, t.Shaper[3]));
        opt.Apply(s, t, fail);
        Assert.StartsWith("Fehler bei -1", s.RegionResult[3]);

        // Bereich 4 (Maximum): -1 besteht, -3 scheitert, der Zwischenwert -2 scheitert auch: es bleibt bei -1.
        t = opt.Next(s)!;
        Assert.Equal((4, -1), (t.Region!.Value, t.Shaper[4]));
        opt.Apply(s, t, pass);
        t = opt.Next(s)!;
        Assert.Equal(-3, t.Shaper[4]);
        opt.Apply(s, t, fail);
        t = opt.Next(s)!;
        Assert.Equal(-2, t.Shaper[4]);
        opt.Apply(s, t, fail);
        Assert.StartsWith("Fehler bei -3 und -2", s.RegionResult[4]);
        Assert.Equal(new[] { 0, 0, -4, 0, -1 }, s.Shaper);
        Assert.Equal(PlatformTrialKind.Final, opt.Next(s)!.Kind);

        // Der Suchplan stellt genau das ein.
        var plan = SearchPlan.ForDescent(-20, -20, -50);
        var pc = plan.ToPlatformConfig(new int[16]);
        Assert.Equal((2, 1, 2, 2), (pc.ShaperStep, pc.ShaperFirstStep, pc.ShaperFirstRegion, pc.GainWindow));
        Assert.Equal((2, 2), (plan.ToConfig().CoarseStep, plan.ToConfig().GainWindow));
        Assert.Equal((5, 19, 86), plan.PlatformTests);
        Assert.Equal(6, plan.ExampleRounds);
    }

    [Fact]
    public void Nach_einer_Leerlauf_Anhebung_werden_die_unteren_Bereiche_nicht_mehr_abgesenkt_und_ein_Lastfehler_bleibt_ein_Lastfehler()
    {
        var cfg = new PlatformConfig { StartCo = [-20, -20], BoostStepMHz = 0, MinGainMHz = 0 };
        var (opt, s) = Manual(cfg);
        opt.Apply(s, opt.Next(s)!, IdleFreeze);
        opt.Apply(s, opt.Next(s)!, new Observation(OutcomeKind.Pass, 10));
        Assert.Equal(PlatformPhase.Shaper, s.Phase);
        var t = opt.Next(s)!;
        Assert.Equal(2, t.Region); // Minimum und Niedrig werden übersprungen
        Assert.Equal(new[] { 3, 3, -1, 0, 0 }, t.Shaper);
        // Einfrieren im Leerlauf während eines anderen Schritts: erst der Leerlauf, dann derselbe Schritt erneut.
        opt.Apply(s, t, IdleFreeze);
        var retry = opt.Next(s)!;
        Assert.Equal(new[] { 6, 6, -1, 0, 0 }, retry.Shaper);
        Assert.Equal(2, retry.Region);
        // Ein Einfrieren unter Last gehört dagegen zum geprüften Schritt.
        opt.Apply(s, retry, new Observation(OutcomeKind.SystemCrash, 3, Detail: "Testteil Volllast: eingefroren") { Part = "Volllast" });
        Assert.StartsWith("Fehler bei -1", s.RegionResult[2]);
        Assert.Equal(new[] { 6, 6, 0, 0, 0 }, s.Shaper);

        // Wird gerade ein unterer Bereich abgesenkt und der Rechner friert im Leerlauf ein, ist das der Fehler dieses Schritts.
        var (opt2, s2) = Manual(cfg);
        opt2.Apply(s2, opt2.Next(s2)!, new Observation(OutcomeKind.Pass, 10));
        var low = opt2.Next(s2)!;
        Assert.Equal(0, low.Region);
        opt2.Apply(s2, low, IdleFreeze);
        Assert.Equal(new[] { 0, 0, 0, 0, 0 }, s2.Shaper);
        Assert.StartsWith("Fehler bei -1", s2.RegionResult[0]);
        Assert.Equal(0, s2.IdleReliefs);
    }

    [Fact]
    public void Taktgrenze_wird_am_Takt_unter_leichter_Last_je_CCD_gemessen()
    {
        var cfg = new PlatformConfig { StartCo = [-20, -20, -20, -20], ShaperFloor = 0 };
        Observation Pass(double ccd0, double ccd1) => new(OutcomeKind.Pass, 10) { PerformanceMHz = 4400, CoreLightMHz = [4940, 4940, 4940, 4940], CoreTopMHz = [ccd0, ccd0, ccd1, ccd1] };
        var (opt, s) = Manual(cfg);
        opt.Apply(s, opt.Next(s)!, Pass(5540, 5740));
        Assert.Equal(new double?[] { 5540, 5740 }, s.LastTopMHz);
        // Schwere Last unverändert, CCD0 an seiner eigenen Grenze, CCD1 gewinnt 24 MHz: Der Schritt zählt.
        var step = opt.Next(s)!;
        Assert.Equal(PlatformTrialKind.Boost, step.Kind);
        opt.Apply(s, step, Pass(5541, 5764));
        Assert.Equal(5775, s.BoostLimitMHz);
        // Kein CCD gewinnt: nicht übernommen.
        opt.Apply(s, opt.Next(s)!, Pass(5541, 5766));
        Assert.Equal(5775, s.BoostLimitMHz);
        Assert.Contains("kein Taktgewinn", s.BoostResult);
    }

    [Fact]
    public void Schranke_lehnt_Werte_ausserhalb_des_erlaubten_Bereichs_ab()
    {
        var cfg = new PlatformConfig { StartCo = [-20, -20] };
        var state = new PlatformState { ShaperStart = [0, 0], BoostStartMHz = 5700 };
        PlatformGuard.Check([-20, -19], new PlatformSettings(5900, [-50, 0]), state, cfg);
        Assert.Throws<GuardViolationException>(() => PlatformGuard.Check([-21, -20], new PlatformSettings(5700, [0, 0]), state, cfg));
        Assert.Throws<GuardViolationException>(() => PlatformGuard.Check([-20, 1], new PlatformSettings(5700, [0, 0]), state, cfg));
        Assert.Throws<GuardViolationException>(() => PlatformGuard.Check([-20, -20], new PlatformSettings(5901, [0, 0]), state, cfg));
        Assert.Throws<GuardViolationException>(() => PlatformGuard.Check([-20, -20], new PlatformSettings(5699, [0, 0]), state, cfg));
        // Positive Werte nur in den beiden unteren Taktbereichen und nur bis zur Leerlauf-Obergrenze (hier +15).
        Assert.Equal(15, cfg.IdleCap);
        PlatformGuard.Check([-20, -20], new PlatformSettings(5700, [15, 15]), state, cfg);
        Assert.Throws<GuardViolationException>(() => PlatformGuard.Check([-20, -20], new PlatformSettings(5700, [16, 0]), state, cfg));
        var five = new PlatformState { ShaperStart = [0, 0, 0, 0, 0], BoostStartMHz = 5700 };
        Assert.Throws<GuardViolationException>(() => PlatformGuard.Check([-20, -20], new PlatformSettings(5700, [0, 0, 1, 0, 0]), five, cfg));
        // Kein Kern darf durch den Curve Shaper über die Werksspannung kommen: CO -4 erlaubt höchstens +2 (4 minus 2 Punkte CO-Rücknahme).
        Assert.Equal(2, new PlatformConfig { StartCo = [-20, -4] }.IdleCap);
        Assert.Equal(0, new PlatformConfig { StartCo = [-20, 0] }.IdleCap);
        Assert.Throws<GuardViolationException>(() => PlatformGuard.Check([-20, -20], new PlatformSettings(5700, [0, -51]), state, cfg));
        Assert.NotEmpty(new PlatformConfig { StartCo = [-20], MaxBoostRaiseMHz = 225 }.Validate());
        Assert.NotEmpty(new PlatformConfig { StartCo = [-51] }.Validate());
        Assert.NotEmpty(new PlatformConfig { StartCo = [-20], ShaperFloor = -51 }.Validate());
    }

    [Fact]
    public void Beispielszenario_haelt_ueber_viele_Seeds_alle_Grenzen_ein_und_endet_im_Ausgangszustand()
    {
        var sc = PlatformDryRun.Example();
        var cfg = Config(sc);
        var done = 0;
        for (ulong seed = 1; seed <= 60; seed++)
        {
            var r = PlatformDryRun.Execute(cfg, sc, seed);
            Assert.Contains(r.State.Phase, new[] { PlatformPhase.Done, PlatformPhase.Halted });
            if (r.State.Phase == PlatformPhase.Done) done++;
            Assert.All(r.World.WriteHistory, v => { for (var i = 0; i < v.Length; i++) Assert.InRange(v[i], cfg.StartCo[i], 0); });
            Assert.All(r.World.PlatformHistory, s =>
            {
                Assert.InRange(s.BoostLimitMHz, 5700, 5900);
                Assert.All(s.Shaper, v => Assert.InRange(v, -50, 0));
            });
            AssertRestored(r, sc);
            Assert.Null(r.State.InFlight);
        }
        Assert.True(done >= 50, $"nur {done} von 60 Läufen abgeschlossen");
    }

    [Fact]
    public void Gleicher_Seed_liefert_denselben_Verlauf()
    {
        var sc = PlatformDryRun.Example();
        var a = PlatformDryRun.Execute(Config(sc), sc, 7);
        var b = PlatformDryRun.Execute(Config(sc), sc, 7);
        Assert.Equal(a.LogLines, b.LogLines);
    }

    [Fact]
    public void Auslesen_zeigt_Rohwerte_und_deutet_nur_Plausibles()
    {
        // Beispielausgabe (Curve Shaper im Standard).
        var real = new ZenReadout("GraniteRidge", 0x00625700, 0x6E, 0, [0x1676, 0, 0, 0, 0, 0], 0x84, 0, [0, 1, 2, 3, 4, 0]);
        Assert.Equal(5750u, real.BoostLimitMHz);
        Assert.True(real.ShaperFormatRecognised);
        Assert.True(real.CurveShaperAllZero);
        var text = string.Join("\n", real.Describe());
        Assert.Contains("Gelesene Taktgrenze: 5750 MHz", text);
        Assert.Contains("SMU-Version 98.87.0", text);
        Assert.Contains("alle 15 Werte sind 0", text);

        // hoch -5, mittel +3, niedrig -12 im Bereich 2, wie der Schreibbefehl der Bibliothek sie anordnet.
        var set = new ZenReadout("GraniteRidge", 0, 0x6E, 0, [5750, 0, 0, 0, 0, 0], 0x84, 0, [0, 1, 0xFB03F402, 3, 4, 0]);
        Assert.Equal(new ShaperTier(2, 2, -12, 3, -5, 0xFB03F402), set.ShaperTiers[2]);
        Assert.True(set.ShaperFormatRecognised);
        Assert.False(set.CurveShaperAllZero);
        Assert.Contains("nicht gegengeprüft", string.Join("\n", set.Describe()));

        // Antwort ohne Bereichsnummern (laut RyzenPboStudio bei älterem BIOS): nicht als "Curve Shaper unbenutzt" deuten.
        var old = new ZenReadout("GraniteRidge", 0, 0x6E, 0, [5750, 0, 0, 0, 0, 0], 0x84, 0, [0, 0, 0, 0, 0, 0]);
        Assert.False(old.ShaperFormatRecognised);
        Assert.Contains("NICHT das erwartete Format", string.Join("\n", old.Describe()));

        var failed = new ZenReadout("GraniteRidge", 0, 0x6E, unchecked((int)0x80004005), [0, 0, 0, 0, 0, 0], 0x84, unchecked((int)0x80004005), [0, 0, 0, 0, 0, 0]);
        Assert.Null(failed.BoostLimitMHz);
        Assert.Empty(failed.ShaperTiers);
        var failedText = string.Join("\n", failed.Describe());
        Assert.Contains("Keine plausible Taktgrenze", failedText);
        Assert.Contains("Nicht gelesen", failedText);
        // Ein Wert, der keine Frequenz sein kann, wird nicht als Taktgrenze ausgegeben.
        Assert.Null((real with { BoostLimitArgs = [57, 0, 0, 0, 0, 0] }).BoostLimitMHz);
    }

    /// <summary>
    /// Die Suchlogik der Phasen 2 und 3 hat keinen Weg zur echten CPU. Das Auslesen sendet genau zwei Lesebefehle.
    /// Schreiben kann nur der Schreibtest, und nur die dort fest eingebauten Werte.
    /// </summary>
    [Fact]
    public void Taktgrenze_und_Curve_Shaper_Zugriff_auf_die_echte_CPU_ist_eng_begrenzt()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "CoTuner.slnx"))) root = root.Parent;
        Assert.NotNull(root);
        var sep = Path.DirectorySeparatorChar;
        var files = Directory.GetFiles(Path.Combine(root!.FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{sep}obj{sep}") && !f.Contains($"{sep}bin{sep}")).ToArray();
        string[] Names(Func<string, bool> match) => files.Where(f => match(File.ReadAllText(f))).Select(f => Path.GetFileName(f)!).OrderBy(n => n, StringComparer.Ordinal).ToArray();

        // Taktgrenze und Curve Shaper: Simulation, der Zugang zur echten CPU mit fester Schranke, und eine Hülle, die nur ankündigt.
        Assert.Equal(new[] { "SearchRun.cs", "SimWorld.cs", "ZenPlatformPort.cs" }, Names(t => System.Text.RegularExpressions.Regex.IsMatch(t, @"class \w+[^{]*:[^{]*\bIPlatformPort\b")));
        Assert.Equal(new[] { "PlatformDryRun.cs", "SearchRun.cs" }, Names(t => t.Contains("new PlatformRunner(", StringComparison.Ordinal)));
        Assert.Equal(new[] { "Program.cs" }, Names(t => t.Contains("new ZenPlatformPort(", StringComparison.Ordinal)));
        Assert.Equal(new[] { "ZenPlatformPort.cs", "ZenStatesReader.cs", "ZenStatesTestPort.cs" }, Names(t => t.Contains("ZenStates.Core", StringComparison.Ordinal)));
        Assert.Equal(new[] { "ZenStatesTestPort.cs" }, Names(t => System.Text.RegularExpressions.Regex.IsMatch(t, @"class \w+[^{(]*:[^{]*\bIZenTestPort\b")));
        Assert.Equal(new[] { "Program.cs" }, Names(t => t.Contains("new ZenStatesTestPort(", StringComparison.Ordinal)));
        Assert.Equal(new[] { "ZenPlatformPort.cs", "ZenStatesReader.cs", "ZenStatesTestPort.cs" }, Names(t => t.Contains("SendRsmuCommand(", StringComparison.Ordinal)));

        string[] never = ["new Cpu(", "Cpu.", "SendMp1Command", "SendHsmpCommand", "WriteMsr", "WriteDword", "SmuWriteReg", "SetFMax", "SetPsmMargin", "SMU_MSG_SetDldo", "SMU_MSG_SetPBO", "SMU_MSG_SetOverclock"];
        var reader = File.ReadAllText(files.Single(f => Path.GetFileName(f) == "ZenStatesReader.cs"));
        Assert.Equal(2, Count(reader, "SendRsmuCommand("));
        Assert.Contains("SendRsmuCommand(ids.SMU_MSG_GetBoostLimitFrequency, ref limit)", reader);
        Assert.Contains("SendRsmuCommand(ids.SMU_MSG_GetCurveShaperMargin, ref shaper)", reader);
        Assert.Contains("smu.CpuCodeName != CpuCodeName.GraniteRidge", reader);
        foreach (var forbidden in never.Append("SMU_MSG_Set").Append("0x")) Assert.DoesNotContain(forbidden, reader);

        var port = File.ReadAllText(files.Single(f => Path.GetFileName(f) == "ZenStatesTestPort.cs"));
        Assert.Equal(2, Count(port, "SendRsmuCommand("));
        Assert.Equal(2, Count(port, "SMU_MSG_Set"));
        Assert.Contains("SendRsmuCommand(new Zen5Settings().Rsmu.SMU_MSG_SetCurveShaperMargin, ref args)", port);
        Assert.Contains("SendRsmuCommand(new Zen5Settings().Rsmu.SMU_MSG_SetBoostLimitFrequencyAllCores, ref args)", port);
        // Wortlaut der Schranke = fester Umfang.
        Assert.Contains("public static bool IsShaperAllowed(int tier, int low) => tier == ZenWriteTest.TestTier && low is 0 or -1;", port);
        Assert.Contains("PlatformConfig.IsBoostStartPlausible(startMHz) && (mhz == startMHz || mhz == startMHz + ZenWriteTest.BoostTestStepMHz) && PlatformConfig.IsBoostAllowed(mhz, startMHz);", port);
        Assert.Contains("if (!IsShaperAllowed(tier, low)) throw", port);
        Assert.Contains("if (_boostStartMHz is not { } start || !IsBoostAllowed(mhz, start)) throw", port);
        Assert.Contains("private readonly RyzenSmu _smu = ZenStatesReader.Open();", port);
        foreach (var forbidden in never) Assert.DoesNotContain(forbidden, port);

        // Suchlauf: dieselben zwei Schreibbefehle, Schranke im Wortlaut, Prüfung vor dem ersten Schreiben.
        var search = File.ReadAllText(files.Single(f => Path.GetFileName(f) == "ZenPlatformPort.cs"));
        Assert.Equal(2, Count(search, "SendRsmuCommand("));
        Assert.Equal(2, Count(search, "SMU_MSG_Set"));
        Assert.Contains("SendRsmuCommand(ids.SMU_MSG_SetCurveShaperMargin, ref args)", search);
        Assert.Contains("SendRsmuCommand(ids.SMU_MSG_SetBoostLimitFrequencyAllCores, ref args)", search);
        Assert.Contains("public static bool IsShaperAllowed(int tier, int value) => tier is >= 0 and <= 4 && value >= -50 && value <= (tier <= 1 ? 15 : tier == 4 ? MaxTopLift : 0);", search);
        Assert.Contains("public const int MaxTopLift = 6;", search);
        Assert.Contains("public static bool IsBoostAllowed(int mhz, int startMHz) => PlatformConfig.IsBoostAllowed(mhz, startMHz);", search);
        Assert.Contains("if (_boostStartMHz is not { } boostStart) throw", search);
        var core = File.ReadAllText(files.Single(f => Path.GetFileName(f) == "PlatformSearch.cs"));
        Assert.Contains("public const int HardBoostCeilingMHz = 5950;", core);
        Assert.Contains("IsBoostStartPlausible(startMHz) && mhz >= startMHz && mhz <= Math.Min(startMHz + HardMaxBoostRaiseMHz, HardBoostCeilingMHz) && mhz % BoostGridMHz == 0;", core);
        Assert.True(search.IndexOf("if (!IsBoostAllowed(settings.BoostLimitMHz, boostStart)) throw", StringComparison.Ordinal) is var a and > 0 && a < search.IndexOf("ZenStatesReader.Open()", search.IndexOf("public void Write", StringComparison.Ordinal), StringComparison.Ordinal));
        Assert.Contains("if (!IsShaperAllowed(tier, settings.Shaper[tier]))", search);
        foreach (var forbidden in never) Assert.DoesNotContain(forbidden, search);

        // Die Befehlsnummern stammen aus der mitgelieferten Bibliothek; hier wird festgehalten, welche es sind.
        var settings = File.ReadAllText(Path.Combine(root.FullName, "third_party", "ZenStates-Core", "Hardware", "Smu", "Settings", "Zen4Settings.cs"));
        Assert.Contains("Rsmu.SMU_MSG_GetBoostLimitFrequency = 0x6E;", settings);
        Assert.Contains("Rsmu.SMU_MSG_GetCurveShaperMargin = 0x84;", settings);
        Assert.Contains("Rsmu.SMU_MSG_SetBoostLimitFrequencyAllCores = 0x70;", settings);
        Assert.Contains("Rsmu.SMU_MSG_SetCurveShaperMargin = 0xA6;", settings);
        Assert.False(Directory.Exists(Path.Combine(root.FullName, "third_party", "ZenStates-Core", "External")));
    }

    private static int Count(string text, string token)
    {
        var n = 0;
        for (var i = text.IndexOf(token, StringComparison.Ordinal); i >= 0; i = text.IndexOf(token, i + 1, StringComparison.Ordinal)) n++;
        return n;
    }
}
