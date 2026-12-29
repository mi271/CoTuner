using CoTuner.Core;

namespace CoTuner.Tests;

/// <summary>Timeout-Regel.</summary>
public class TimeoutRuleTests
{
    private static readonly Observation Hang = new(OutcomeKind.Hang, 12);

    private static bool IsCandidate(TrialSpec t, int core, int value) =>
        t.Kind == TrialKind.PerCore && t.Core == core && t.Candidate == value;

    [Fact]
    public void Erster_Timeout_ist_nicht_auswertbar_und_der_Test_wird_einmal_wiederholt()
    {
        var hangs = 1;
        var h = new Harness();
        h.Decide = t => IsCandidate(t, 3, -20) && hangs-- > 0 ? Hang : Harness.Pass(t);

        var s = h.RunToEnd(Harness.Config());

        Assert.Equal(Phase.Done, s.Phase);
        Assert.Empty(s.Cores[3].Failed);                 // keine CO-Korrektur
        Assert.Contains(-20, s.Cores[3].Passed);         // erst die Wiederholung zählt
        Assert.Equal(2, h.CandidatesOf(3).Count(c => c == -20));
        Assert.DoesNotContain(h.Trials, t => t.Kind == TrialKind.CounterTest);
        Assert.Null(s.TimeoutProbe);
    }

    [Fact]
    public void Zweiter_Timeout_loest_Gegentest_aus_und_bestandener_Gegentest_macht_den_Kandidaten_instabil()
    {
        var h = new Harness();
        h.Decide = t => IsCandidate(t, 3, -20) ? Hang : Harness.Pass(t);

        var s = h.RunToEnd(Harness.Config());

        var counter = Assert.Single(h.Trials, t => t.Kind == TrialKind.CounterTest);
        Assert.Equal(3, counter.Core);                    // gleiches Lastprofil
        Assert.Equal(-15, counter.Vector[3]);             // aber letzter bestätigter Wert
        Assert.Equal(2, h.CandidatesOf(3).Count(c => c == -20));
        Assert.Contains(-20, s.Cores[3].Failed);
        Assert.Equal([-20, -19], h.CandidatesOf(3).Skip(3).Distinct()); // danach ein Schritt Richtung 0
        Assert.Equal(-19, s.Cores[3].Current);
        Assert.Equal(Phase.Done, s.Phase);
        Assert.Single(h.Events("timeout_confirmed"));
    }

    [Fact]
    public void Haengt_auch_der_Gegentest_stoppt_der_Lauf_ohne_CO_Korrektur()
    {
        var h = new Harness();
        h.Decide = t => IsCandidate(t, 1, -10) || t.Kind == TrialKind.CounterTest ? Hang : Harness.Pass(t);

        var s = h.RunToEnd(Harness.Config());

        Assert.Equal(HaltReason.TimeoutNotAttributable, s.HaltReason);
        Assert.All(s.Cores, c => Assert.Empty(c.Failed));
        Assert.DoesNotContain(-10, s.Cores[1].Passed);
        Assert.Equal(-5, s.Cores[1].Current);
        Assert.Equal([0, 0, 0, 0], h.Offsets);
        Assert.Null(s.FinalOffsets);
    }

    [Fact]
    public void Schlaegt_der_Gegentest_anders_fehl_wird_kein_Kern_beschuldigt()
    {
        var h = new Harness();
        h.Decide = t => IsCandidate(t, 1, -10) ? Hang
            : t.Kind == TrialKind.CounterTest ? Harness.Fail()
            : Harness.Pass(t);

        var s = h.RunToEnd(Harness.Config());

        Assert.Equal(HaltReason.UnexplainedInstability, s.HaltReason);
        Assert.All(s.Cores, c => Assert.Empty(c.Failed));
    }

    [Fact]
    public void Zwei_Timeouts_verschiedener_Tests_gelten_nicht_als_zweiter_Timeout()
    {
        var seen = new HashSet<(int?, int?)>();
        var h = new Harness();
        h.Decide = t => t.Kind == TrialKind.PerCore && t.Candidate == -5 && seen.Add((t.Core, t.Candidate)) ? Hang : Harness.Pass(t);

        var s = h.RunToEnd(Harness.Config());

        Assert.Equal(Phase.Done, s.Phase);
        Assert.DoesNotContain(h.Trials, t => t.Kind == TrialKind.CounterTest);
        Assert.All(s.Cores, c => Assert.Empty(c.Failed));
    }

    [Fact]
    public void Timeout_im_Kombinationstest_fuehrt_nach_Gegentest_zur_Eingrenzung()
    {
        // Kombinationstests hängen, sobald Kern 2 auf -5 oder tiefer steht.
        var h = new Harness();
        h.Decide = t => (t.Kind is TrialKind.Combo or TrialKind.Isolation) && t.Vector[2] <= -5 ? Hang : Harness.Pass(t);

        var s = h.RunToEnd(Harness.Config() with { MaxFailuresPerCore = 1 });

        Assert.Equal(Phase.Done, s.Phase);
        Assert.Equal([-5], s.Cores[2].Failed);
        Assert.Equal(0, s.Cores[2].Current);
        Assert.All(s.Cores.Where(c => c.Core != 2), c => Assert.Empty(c.Failed));
        Assert.All(h.Trials.Where(t => t.Kind == TrialKind.CounterTest), t => Assert.Equal(0, t.Vector[2]));
        Assert.Contains(h.Trials, t => t.Kind == TrialKind.CounterTest);
    }

    [Fact]
    public void Zweimaliger_Timeout_der_Referenz_stoppt_den_Lauf()
    {
        var h = new Harness { Decide = _ => Hang };
        var s = h.RunToEnd(Harness.Config());
        Assert.Equal(HaltReason.TimeoutNotAttributable, s.HaltReason);
        Assert.Equal(2, h.Trials.Count);
        Assert.All(h.Writes, w => Assert.Equal([0, 0, 0, 0], w));
    }

    [Fact]
    public void Systemabsturz_zaehlt_weiterhin_sofort_als_Fehler_des_Kandidaten()
    {
        var crashed = false;
        var h = new Harness();
        h.Decide = t =>
        {
            if (!IsCandidate(t, 0, -10) || crashed) return Harness.Pass(t);
            crashed = true;
            return Harness.Fail(OutcomeKind.SystemCrash);
        };
        var s = h.RunToEnd(Harness.Config());
        Assert.Contains(-10, s.Cores[0].Failed);
        Assert.DoesNotContain(h.Trials, t => t.Kind == TrialKind.CounterTest);
        Assert.Single(h.CandidatesOf(0), c => c == -10);
    }

    [Fact]
    public void Absturz_waehrend_ausstehendem_Gegentest_verliert_den_Merker_nicht()
    {
        // Nach zwei Timeouts steht der Gegentest an; der Zustand wird über den Checkpoint neu geladen.
        var h = new Harness();
        h.Decide = t => IsCandidate(t, 0, -5) ? Hang : Harness.Pass(t);
        var cfg = Harness.Config();
        var opt = new Optimizer(cfg, new NullEventLog());
        var s = TunerState.Create(cfg);
        s.Phase = Phase.Search;
        foreach (var c in s.Cores) c.Passed.Add(0);
        s.RoundQueue = [0, 1, 2, 3];
        var t1 = opt.Next(s)!;
        opt.Apply(s, t1, Hang);
        opt.Apply(s, opt.Next(s)!, Hang);
        var store = new InMemoryCheckpointStore();
        store.Save(s);

        var reloaded = store.Load()!;
        var next = opt.Next(reloaded)!;
        Assert.Equal(TrialKind.CounterTest, next.Kind);
        Assert.Equal([0, 0, 0, 0], next.Vector);
    }
}
