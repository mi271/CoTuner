using CoTuner.Core;
using CoTuner.Simulation;

namespace CoTuner.Tests;

public class RunnerTests
{
    [Fact]
    public void Jeder_Lauf_endet_mit_Referenzwerten_und_bestaetigtem_Readback()
    {
        var h = new Harness { Decide = Harness.Thresholds([-7, -13, -22, -1]) };
        h.RunToEnd(Harness.Config());
        Assert.Equal([0, 0, 0, 0], h.Offsets);
        Assert.True(h.Events("safe_restore").Single().GetProperty("ok").GetBoolean());
    }

    [Fact]
    public void Abweichender_Ausgangszustand_stoppt_vor_dem_ersten_Schreibzugriff()
    {
        var h = new Harness(bootOffset: -10);
        var s = h.RunToEnd(Harness.Config());
        Assert.Equal(HaltReason.PreflightMismatch, s.HaltReason);
        Assert.Empty(h.Writes);
        Assert.Empty(h.Trials);
        Assert.Equal([-10, -10, -10, -10], h.Offsets);
    }

    [Fact]
    public void Readback_Abweichung_stoppt_sofort_und_der_Test_startet_nicht()
    {
        var h = new Harness { CorruptWriteNumber = 3 }; // 1: Baseline, 2: bestätigt, 3: erster Kandidat
        var s = h.RunToEnd(Harness.Config());
        Assert.Equal(HaltReason.ReadbackMismatch, s.HaltReason);
        Assert.Single(h.Trials); // nur die Baseline lief
        Assert.Null(s.InFlight);
        Assert.Equal([0, 0, 0, 0], h.Offsets); // sichere Rückkehr gelang
    }

    [Fact]
    public void Checkpoint_wird_vor_dem_Schreiben_des_Kandidaten_gesichert()
    {
        var h = new Harness();
        h.Decide = t =>
        {
            var saved = h.Store.Load()!;
            Assert.NotNull(saved.InFlight);
            Assert.Equal(t.Id, saved.InFlight!.Id);
            Assert.Equal(t.Vector, saved.InFlight.Vector);
            return Harness.Pass(t);
        };
        h.RunToEnd(Harness.Config());
    }

    [Fact]
    public void Nach_Absturz_gilt_der_laufende_Kandidat_als_fehlgeschlagen_und_wird_nicht_erneut_gesetzt()
    {
        var crashed = false;
        var h = new Harness();
        h.Decide = t =>
        {
            if (t is { Kind: TrialKind.PerCore, Core: 2, Candidate: -15 } && !crashed)
            {
                crashed = true;
                return Harness.Fail(OutcomeKind.SystemCrash);
            }
            return Harness.Pass(t);
        };
        var s = h.RunToEnd(Harness.Config());

        Assert.Equal(1, s.SystemCrashes);
        Assert.Contains(-15, s.Cores[2].Failed);
        Assert.Single(h.CandidatesOf(2), c => c == -15);
        var afterCrash = h.Trials.SkipWhile(t => !(t.Core == 2 && t.Candidate == -15)).Skip(1);
        Assert.All(afterCrash, t => Assert.True(t.Vector[2] > -15));
        Assert.Equal(-14, s.Cores[2].Current); // -14 besteht, damit ist die Grenze eingegrenzt
        Assert.Equal(Phase.Done, s.Phase);
        Assert.Single(h.Events("resumed"));
    }

    [Fact]
    public void Vorhandener_Checkpoint_wird_ohne_ausdrueckliches_Resume_nicht_fortgesetzt()
    {
        var h = new Harness { Decide = t => t.Kind == TrialKind.PerCore ? Harness.Fail(OutcomeKind.SystemCrash) : Harness.Pass(t) };
        var cfg = Harness.Config();
        Assert.Throws<SimulatedSystemCrashException>(() => new TunerRunner(cfg, h, h, h.Store, h.Log, h).Run(resume: false));
        var writesBefore = h.Writes.Count;

        Assert.Throws<TunerStartException>(() => new TunerRunner(cfg, h, h, h.Store, h.Log, h).Run(resume: false));
        Assert.Throws<TunerStartException>(() =>
            new TunerRunner(cfg with { FloorOffset = -40 }, h, h, h.Store, h.Log, h).Run(resume: true));
        Assert.Equal(writesBefore, h.Writes.Count); // abgelehnte Starts schreiben nichts
    }

    [Fact]
    public void Resume_ohne_Checkpoint_wird_abgelehnt()
    {
        var h = new Harness();
        Assert.Throws<TunerStartException>(() => new TunerRunner(Harness.Config(), h, h, h.Store, h.Log, h).Run(resume: true));
        Assert.Empty(h.Writes);
    }

    [Fact]
    public void Zu_viele_Systemabstuerze_beenden_den_Lauf()
    {
        var h = new Harness { Decide = t => t.Kind == TrialKind.PerCore ? Harness.Fail(OutcomeKind.SystemCrash) : Harness.Pass(t) };
        var s = h.RunToEnd(Harness.Config() with { MaxSystemCrashes = 3 });
        Assert.Equal(HaltReason.SystemCrashLimit, s.HaltReason);
        Assert.Equal(4, s.SystemCrashes);
        Assert.Equal([0, 0, 0, 0], h.Offsets);
    }

    [Fact]
    public void Temperaturabbruch_stoppt_ohne_den_Kandidaten_zu_bewerten()
    {
        var h = new Harness { Decide = t => t.Kind == TrialKind.PerCore ? new Observation(OutcomeKind.ThermalAbort, 2) : Harness.Pass(t) };
        var s = h.RunToEnd(Harness.Config());
        // Kein Stabilitätsergebnis: Der Lauf ist nur unterbrochen, nicht angehalten, und der Stand der Suche bleibt.
        Assert.Equal(HaltReason.None, s.HaltReason);
        Assert.NotEqual(Phase.Halted, s.Phase);
        Assert.NotNull(s.PausedDetail);
        Assert.Null(s.InFlight);
        Assert.All(s.Cores, c => Assert.Empty(c.Failed));
        Assert.Equal([0, 0, 0, 0], h.Offsets);
        // Fortsetzen: derselbe Kandidat wird erneut geprüft und der Lauf geht regulär zu Ende.
        var interrupted = h.Trials[^1];
        h.Decide = Harness.Pass;
        var done = new TunerRunner(Harness.Config(), h, h, h.Store, h.Log, h).Run(resume: true);
        Assert.Equal(Phase.Done, done.Phase);
        Assert.Null(done.PausedDetail);
        Assert.Equal((interrupted.Kind, interrupted.Core, interrupted.Candidate), (h.Trials[h.Trials.IndexOf(interrupted) + 1].Kind, h.Trials[h.Trials.IndexOf(interrupted) + 1].Core, h.Trials[h.Trials.IndexOf(interrupted) + 1].Candidate));
    }

    [Fact]
    public void Werkzeugfehler_wird_wiederholt_und_zaehlt_nicht_als_Instabilitaet()
    {
        var remaining = 2;
        var h = new Harness { Decide = t => t.Kind == TrialKind.PerCore && remaining-- > 0 ? new Observation(OutcomeKind.ToolError, 1) : Harness.Pass(t) };
        var s = h.RunToEnd(Harness.Config());
        Assert.Equal(Phase.Done, s.Phase);
        Assert.All(s.Cores, c => Assert.Empty(c.Failed));
        Assert.Equal(3, h.CandidatesOf(0).Count(c => c == -5));
    }

    [Fact]
    public void Anhaltender_Werkzeugfehler_stoppt_den_Lauf()
    {
        var h = new Harness { Decide = t => t.Kind == TrialKind.PerCore ? new Observation(OutcomeKind.ToolError, 1) : Harness.Pass(t) };
        var s = h.RunToEnd(Harness.Config());
        Assert.Equal(HaltReason.ToolError, s.HaltReason);
        Assert.All(s.Cores, c => Assert.Empty(c.Failed));
    }

    [Fact]
    public void Waechter_lehnt_Werte_ausserhalb_des_freigegebenen_Bereichs_ab()
    {
        var cfg = Harness.Config();
        OffsetGuard.Check([0, -30, -15, 0], cfg);
        Assert.Throws<GuardViolationException>(() => OffsetGuard.Check([0, -31, 0, 0], cfg));
        Assert.Throws<GuardViolationException>(() => OffsetGuard.Check([1, 0, 0, 0], cfg));
        Assert.Throws<GuardViolationException>(() => OffsetGuard.Check([0, 0, 0], cfg));
    }

    [Fact]
    public void Ungueltige_Konfiguration_wird_vor_jedem_Zugriff_abgelehnt()
    {
        var h = new Harness();
        Assert.Throws<TunerStartException>(() =>
            new TunerRunner(Harness.Config() with { FloorOffset = -60 }, h, h, h.Store, h.Log, h).Run(false));
        Assert.Empty(h.Writes);
        Assert.NotEmpty((new TunerConfig { CoarseStep = 0 }).Validate());
        Assert.NotEmpty((new TunerConfig { WheaApicMappingVerified = true }).Validate());
        Assert.Empty(new TunerConfig().Validate());
    }

    [Fact]
    public void Konfigurations_Hash_ist_stabil_und_aendert_sich_mit_jedem_Wert()
    {
        Assert.Equal(new TunerConfig().Hash(), new TunerConfig().Hash());
        Assert.NotEqual(new TunerConfig().Hash(), (new TunerConfig { SafetyMargin = 2 }).Hash());
        Assert.NotEqual(new TunerConfig().Hash(), (new TunerConfig { PerCoreMinutes = 59 }).Hash());
    }

    [Fact]
    public void Dateibasierter_Checkpoint_uebersteht_Neuladen_und_meldet_defekte_Datei()
    {
        var dir = Directory.CreateTempSubdirectory("cotuner-test-").FullName;
        try
        {
            var path = Path.Combine(dir, "checkpoint.json");
            var store = new FileCheckpointStore(path);
            Assert.Null(store.Load());
            var state = TunerState.Create(Harness.Config());
            state.Cores[1].Failed.Add(-25);
            state.InFlight = new TrialSpec { Id = 7, Kind = TrialKind.PerCore, Core = 1, Candidate = -24, Vector = [0, -24, 0, 0] };
            store.Save(state);
            store.Save(state);
            var loaded = store.Load()!;
            Assert.Equal(-25, loaded.Cores[1].FailBound);
            Assert.Equal(7, loaded.InFlight!.Id);
            Assert.False(File.Exists(path + ".tmp"));

            File.WriteAllText(path, "{ \"SchemaVersion\": 1, \"Cores\": [");
            Assert.Throws<TunerStartException>(() => store.Load());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
