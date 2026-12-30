using CoTuner.Core;
using CoTuner.Preflight;
using CoTuner.Simulation;

namespace CoTuner.Tests;

/// <summary>Unklare Ergebnisse unterbrechen den Lauf fortsetzbar und ändern nie einen Wert.</summary>
public class PauseTests
{
    private static TunerConfig Config(bool pause = true) => new()
    {
        CoreCount = 4, Mode = SearchMode.Descent, StartOffsetPerCcd = [-4, -4], CoresPerCcd = 2, FloorOffset = -12, CoarseStep = 2, SafetyMargin = 0, MinGainMHz = 0,
        NoCrashLimit = true, NoFinalRelaxationLimit = true, PauseWhenUnclear = pause,
    };

    private static Observation Limits(TrialSpec t) => t.Vector.Any(v => v < -8) ? Harness.Fail() : Harness.Pass(t);
    private static TunerState Resume(Harness h) => new TunerRunner(Config(), h, h, h.Store, h.Log, h).Run(true);

    private static void AssertPaused(TunerState s, string contains)
    {
        Assert.Contains(contains, s.PausedDetail);
        Assert.Contains("Menüpunkt 3", s.PausedDetail);
        Assert.Contains("nichts zurückgenommen", s.PausedDetail);
        Assert.NotEqual(Phase.Halted, s.Phase);
        Assert.Null(s.InFlight);
    }

    [Fact]
    public void Zwei_Haenger_in_der_Endpruefung_unterbrechen_ohne_Ruecknahme_und_das_Fortsetzen_kommt_zum_Ende()
    {
        var clean = new Harness(4) { Decide = Limits };
        var expected = clean.RunToEnd(Config()).FinalOffsets!;

        var h = new Harness(4) { Decide = t => t.Kind == TrialKind.FinalValidation ? Harness.Fail(OutcomeKind.Hang) : Limits(t) };
        var s = h.RunToEnd(Config());
        AssertPaused(s, "nicht mehr reagiert");
        Assert.Equal(Phase.FinalValidation, s.Phase);
        Assert.Equal(expected, s.Validated);
        Assert.Equal(0, s.FinalRelaxations);
        Assert.Equal(2, h.Trials.Count(t => t.Kind == TrialKind.FinalValidation));
        Assert.All(h.Offsets, v => Assert.Equal(0, v)); // auf der CPU steht der Rückfallwert

        // Beim Fortsetzen gilt wieder: ein Hänger wird nur wiederholt.
        var first = true;
        h.Decide = t => { if (!first) return Limits(t); first = false; return Harness.Fail(OutcomeKind.Hang); };
        s = Resume(h);
        Assert.Equal(Phase.Done, s.Phase);
        Assert.Null(s.PausedDetail);
        Assert.Equal(expected, s.FinalOffsets);

        // Ohne den Schalter bleibt es beim früheren Verhalten; er gehört nicht zum Prüfwert.
        var old = new Harness(4) { Decide = t => t.Kind == TrialKind.FinalValidation ? Harness.Fail(OutcomeKind.Hang) : Limits(t) };
        Assert.Equal(HaltReason.FinalValidationFailed, old.RunToEnd(Config(pause: false)).HaltReason);
        Assert.Equal(Config(false).Hash(), Config().Hash());
        Assert.Equal(new PlatformConfig { StartCo = [-9] }.Hash(), new PlatformConfig { StartCo = [-9], PauseWhenUnclear = true }.Hash());
        var plan = SearchPlan.ForDescent(-20, -20, -50);
        Assert.True(plan.ToConfig().PauseWhenUnclear);
        Assert.True(plan.ToPlatformConfig([-9]).PauseWhenUnclear);
    }

    [Theory]
    [InlineData(OutcomeKind.Hang)]
    [InlineData(OutcomeKind.ComputeError)]
    [InlineData(OutcomeKind.SystemCrash)]
    public void Gescheiterter_Gegentest_unterbricht_und_schliesst_keinen_Wert_aus(OutcomeKind counter)
    {
        var h = new Harness(4) { Decide = t => t.Kind == TrialKind.CounterTest ? Harness.Fail(counter) : t.Vector.Any(v => v < -6) ? Harness.Fail(OutcomeKind.Hang) : Harness.Pass(t) };
        var s = h.RunToEnd(Config());
        AssertPaused(s, "Gegentest");
        Assert.All(s.Cores, c => Assert.Empty(c.Failed));
        Assert.Equal([-6, -6, -6, -6], s.Validated);
        h.Decide = Limits;
        s = Resume(h);
        Assert.Equal(Phase.Done, s.Phase);
        Assert.Equal([-8, -8, -8, -8], s.FinalOffsets!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Versagen_eines_Hilfsprogramms_unterbricht_fortsetzbar(bool exception)
    {
        var broken = true;
        var h = new Harness(4);
        h.Decide = t => broken && t.Vector.Min() < -6 ? exception ? throw new IOException("gesperrt") : new Observation(OutcomeKind.ToolError, 0, Detail: "Sensoren gesperrt") : Limits(t);
        var s = h.RunToEnd(Config());
        AssertPaused(s, "gesperrt");
        Assert.Equal(0, s.ToolErrorRetries);
        Assert.All(s.Cores, c => Assert.Empty(c.Failed));
        broken = false;
        s = Resume(h);
        Assert.Equal(Phase.Done, s.Phase);
        Assert.Equal([-8, -8, -8, -8], s.FinalOffsets!);
    }

    private static (PlatformOptimizer Opt, PlatformState S) Platform(PlatformPhase phase, params int[] co) => (new PlatformOptimizer(PlatformCfg(co), new JsonlEventLog(new Harness(1))), new PlatformState
    {
        Phase = phase, Co = co, ShaperStart = new int[5], Shaper = [0, 0, -2, 0, 0], BoostStartMHz = 5750, BoostLimitMHz = 5775, RegionResult = new string?[5], RelaxUsed = new int[co.Length], NextTrialId = 1,
    });

    private static PlatformConfig PlatformCfg(int[] co) => new() { StartCo = (int[])co.Clone(), NoCrashLimit = true, NoFinalRelaxationLimit = true, PauseWhenUnclear = true };

    [Theory]
    [InlineData(PlatformPhase.Baseline, OutcomeKind.Hang, 2)]
    [InlineData(PlatformPhase.Final, OutcomeKind.Hang, 2)]
    [InlineData(PlatformPhase.Shaper, OutcomeKind.ToolError, 3)]
    [InlineData(PlatformPhase.Final, OutcomeKind.ToolError, 3)]
    public void Phasen_2_und_3_unterbrechen_ebenso_ohne_einen_Wert_zu_aendern(PlatformPhase phase, OutcomeKind kind, int times)
    {
        var (opt, s) = Platform(phase, -20, -12);
        for (var round = 0; round < 2; round++) // auch nach dem Fortsetzen gilt wieder die volle Zahl der Versuche
        {
            for (var n = 1; n <= times; n++)
            {
                Assert.Null(s.PausedDetail);
                opt.Apply(s, opt.Next(s)!, new Observation(kind, 1, Detail: "x"));
            }
            Assert.Contains("Menüpunkt 3", s.PausedDetail);
            Assert.Equal(phase, s.Phase);
            Assert.Equal([-20, -12], s.Co);
            Assert.Equal([0, 0, -2, 0, 0], s.Shaper);
            Assert.Equal(5775, s.BoostLimitMHz);
            Assert.Equal(0, s.FinalRelaxations);
            s.PausedDetail = null;
        }
    }

    /// <summary>Curve Shaper, der keine positiven Werte annimmt.</summary>
    private sealed class NoRaise(SimWorld world, bool corruptUpper = false) : IPlatformPort
    {
        public PlatformSettings Read() => world.Read();
        public void Write(PlatformSettings s) => world.Write(s with { Shaper = [.. s.Shaper.Select((v, r) => corruptUpper && r == 4 && s.Shaper[0] > 0 ? v - 1 : Math.Min(0, v))] });
    }

    private sealed class Load(SimWorld world, Func<TrialSpec, Observation?> decide) : IStressPort
    {
        public Observation Run(TrialSpec t)
        {
            var o = decide(t) ?? new Observation(OutcomeKind.Pass, t.Minutes);
            if (o.Kind == OutcomeKind.SystemCrash) { world.Reboot(); throw new SimulatedSystemCrashException(t.Id); }
            return o;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Von_der_CPU_abgelehnte_Anhebung_wird_durch_eine_CO_Ruecknahme_ersetzt(bool corruptUpper)
    {
        var sc = PlatformDryRun.Example();
        int[] co = [.. sc.SingleThreshold.Select(v => v + 2)];
        var cfg = PlatformCfg(co) with { BoostStepMHz = 0, ShaperFirstRegion = 5 };
        var world = new SimWorld(sc, 1);
        var store = new InMemoryStateStore<PlatformState>();
        var log = new JsonlEventLog(new Harness(1));
        var freezes = 0;
        var load = new Load(world, _ => freezes++ < 1 ? new Observation(OutcomeKind.SystemCrash, 5) : null);
        PlatformState Run(bool resume) => new PlatformRunner(cfg, world, new NoRaise(world, corruptUpper), load, store, log, new Harness(1), _ => "Leerlauf").Run(resume);
        Assert.Throws<SimulatedSystemCrashException>(() => Run(false));
        var s = Run(true);
        if (corruptUpper)
        {
            // Weicht noch etwas anderes ab, hält der Lauf wie bisher an.
            Assert.Equal(PlatformPhase.Halted, s.Phase);
            Assert.Equal(co, s.Co);
            return;
        }
        Assert.Equal(PlatformPhase.Done, s.Phase);
        Assert.Equal(co.Select(v => v + 1), s.Co);
        Assert.All(s.Shaper, v => Assert.Equal(0, v));
        Assert.True(s.IdleRaiseRefused);
        Assert.Null(s.IdleRaiseFrom);
        Assert.Contains(s.History, x => x.Decision.Contains("nicht angenommen"));
    }

    [Fact]
    public void Ergebnisansicht_nennt_Grund_und_naechsten_Schritt_einer_Unterbrechung()
    {
        string[] reasons = [PauseText.Hang(101, "Eingangstest vor dem Curve Shaper"), PauseText.CounterTest(101, OutcomeKind.SystemCrash), PauseText.Tool(101, 3, "Programmfehler: WHEA-Ereignisse nicht lesbar"), PauseText.Error(101, new IOException("a\r\nb"))];
        foreach (var reason in reasons)
        {
            var lines = CoTuner.Cli.Ui.ResultLines(false, null, 8, 0, true, true, "runs/tune-x", "x.txt", [], null, new int[16], [], reason).Select(l => string.Concat(l.Select(x => x.Text))).ToList();
            Assert.True(lines.Count <= CoTuner.Cli.Ui.Rows - 4, lines.Count.ToString());
            Assert.All(lines, l => { Assert.True(l.Length <= CoTuner.Cli.Ui.Width, l); Assert.DoesNotContain('\n', l); });
            var text = string.Join(" ", lines);
            Assert.Contains("lässt sich fortsetzen", text);
            Assert.Contains("GRUND", text);
            Assert.DoesNotContain("NICHT regulär", text);
        }
    }
}
