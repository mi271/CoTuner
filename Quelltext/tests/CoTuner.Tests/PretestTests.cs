using CoTuner.Core;
using CoTuner.Preflight;
using CoTuner.Simulation;

namespace CoTuner.Tests;

/// <summary>
/// Kerne einzeln vortesten, keine Absturzgrenze, vorzeitiges Abschliessen. Die Nachbildung friert ein, sobald ein Kern
/// tiefer steht als seine Grenze; sie meldet nie einen Rechenfehler (wie im schwierigsten Fall auf echter Hardware).
/// </summary>
public class PretestTests
{
    internal static readonly int[] Limits = [-30, -32, -29, -31, -30, -33, -29, -30, -27, -29, -30, -29, -25, -30, -25, -29];

    internal static TunerConfig Config(bool pretest, bool noLimit = true) => SearchPlan.ForDescent(-20, -20, -50).ToConfig() with
    {
        MinGainMHz = 0, SingleCorePretest = pretest, NoCrashLimit = noLimit,
    };

    /// <summary>Einfrieren, sobald ein Kern unter seiner Grenze steht. Ein Vortest friert nach 1 min ein, ein voller Test nach 8 min.</summary>
    internal static Func<TrialSpec, Observation> Freezing(int[] limits, bool pretestCatches = true) => t =>
        t.Vector.Where((v, i) => v < limits[i]).Any() && (pretestCatches || t.Kind != TrialKind.PreTest)
            ? new Observation(OutcomeKind.SystemCrash, t.Kind == TrialKind.PreTest ? 1 : 8)
            : Harness.Pass(t);

    internal static (TunerState State, int Reboots) RunToEnd(Harness h, TunerConfig cfg, bool resume = false, bool finishEarly = false)
    {
        for (var reboots = 0; reboots < 1000; reboots++)
        {
            try { return (new TunerRunner(cfg, h, h, h.Store, h.Log, h).Run(resume, finishEarly), reboots); }
            catch (SimulatedSystemCrashException) { h.Reboot(); resume = true; finishEarly = false; }
        }
        throw new InvalidOperationException("Zu viele simulierte Abstürze.");
    }

    [Fact]
    public void Vortest_ordnet_jedes_Einfrieren_sofort_einem_Kern_zu_und_braucht_weniger_Abstuerze_als_das_Halbieren()
    {
        var old = new Harness(16) { Decide = Freezing(Limits) };
        var (before, rebootsOld) = RunToEnd(old, Config(pretest: false));
        var neu = new Harness(16) { Decide = Freezing(Limits) };
        var (after, rebootsNew) = RunToEnd(neu, Config(pretest: true));

        Assert.Equal(Phase.Done, before.Phase);
        Assert.Equal(Phase.Done, after.Phase);
        Assert.Equal(Limits, before.FinalOffsets);
        Assert.Equal(Limits, after.FinalOffsets); // gleiches Ergebnis, jeder Kern an seiner Grenze
        // Mit Vortest gibt es keine Eingrenzung mehr, und jedes Einfrieren geschah in einem Vortest mit genau einem veränderten Kern.
        Assert.DoesNotContain(neu.Trials, t => t.Kind == TrialKind.Isolation);
        Assert.Contains(old.Trials, t => t.Kind == TrialKind.Isolation);
        Assert.All(neu.Events("candidate_failed"), e => Assert.Equal("SingleVariable", e.GetProperty("basis").GetString()));
        Assert.True(rebootsNew < rebootsOld, $"neu {rebootsNew}, alt {rebootsOld}");
        // Höchstens zwei Abstürze je Kern: der 2er-Schritt und der Wert dazwischen.
        Assert.True(rebootsNew <= 2 * 16);
        // Ein bestandener Vortest bestätigt nichts: Jeder bestätigte Stand hat einen vollen Rundentest bestanden.
        foreach (var e in neu.Events("combo_validated"))
        {
            var v = e.GetProperty("vector").EnumerateArray().Select(x => x.GetInt32()).ToArray();
            Assert.Contains(neu.Trials, t => t.Kind == TrialKind.Combo && t.Vector.SequenceEqual(v));
        }
        // Im Vortest weicht genau ein Kern vom bestätigten Stand ab, und nie stand ein Kern in Ruhe unter seiner Grenze.
        Assert.All(neu.Trials.Where(t => t.Kind == TrialKind.PreTest), t => Assert.Equal(t.Candidate, t.Vector[t.Core!.Value]));
        File.WriteAllText(Path.Combine(Path.GetTempPath(), "cotuner-vergleich-vortest.txt"),
            $"alt: Tests {before.TrialsRun}, Abstürze {before.SystemCrashes}, Testzeit {before.ElapsedMinutes:F0} min\n" +
            $"neu: Tests {after.TrialsRun} (davon Vortests {neu.Trials.Count(t => t.Kind == TrialKind.PreTest)}), Abstürze {after.SystemCrashes}, Testzeit {after.ElapsedMinutes:F0} min\n");
    }

    [Fact]
    public void Zeigt_der_Vortest_den_Fehler_nicht_grenzt_der_Rundentest_wie_bisher_ein_und_das_Ergebnis_bleibt_gleich()
    {
        var h = new Harness(16) { Decide = Freezing(Limits, pretestCatches: false) };
        var (state, _) = RunToEnd(h, Config(pretest: true));
        Assert.Equal(Phase.Done, state.Phase);
        Assert.Equal(Limits, state.FinalOffsets);
        Assert.Contains(h.Trials, t => t.Kind == TrialKind.Isolation);
    }

    [Fact]
    public void Ohne_Absturzgrenze_endet_der_Lauf_auch_nach_mehr_als_20_Abstuerzen_und_die_Konfiguration_bleibt_dieselbe()
    {
        var limited = new Harness(16) { Decide = Freezing(Limits) };
        var (halted, _) = RunToEnd(limited, Config(pretest: false, noLimit: false));
        Assert.Equal(Phase.Halted, halted.Phase);
        Assert.Equal(HaltReason.SystemCrashLimit, halted.HaltReason);

        var free = new Harness(16) { Decide = Freezing(Limits) };
        var (done, reboots) = RunToEnd(free, Config(pretest: false));
        Assert.Equal(Phase.Done, done.Phase);
        Assert.True(reboots > 20);
        // Die neuen Schalter gehören nicht zur gespeicherten Konfiguration: Ein älterer Lauf lässt sich damit fortsetzen.
        var plain = SearchPlan.ForDescent(-20, -20, -50).ToConfig() with { MinGainMHz = 0 };
        Assert.Equal((plain with { NoCrashLimit = false, SingleCorePretest = false }).Hash(), Config(pretest: true).Hash());
        // Ein Stand, der bereits bestätigt war und nun selbst einfriert, hält den Lauf weiterhin an.
        var broken = new Harness(16);
        var calls = 0;
        broken.Decide = t => t.Kind == TrialKind.FinalValidation || ++calls > 3 ? new Observation(OutcomeKind.SystemCrash, 5) : Harness.Pass(t);
        var (stopped, _) = RunToEnd(broken, Config(pretest: true));
        Assert.Equal(Phase.Halted, stopped.Phase);
    }

    [Fact]
    public void Vorzeitiges_Abschliessen_uebernimmt_den_besten_bestandenen_Stand_auch_mitten_in_einer_Eingrenzung()
    {
        // Lauf ohne Vortest bis mitten in eine Eingrenzung: Die erste Hälfte hat mit dem tieferen Wert bestanden.
        int[] limits = [-30, -30, -30, -30, -30, -30, -30, -30, -27, -30, -30, -30, -30, -30, -30, -30];
        var h = new Harness(16) { Decide = Freezing(limits) };
        var cfg = Config(pretest: false);
        var resume = false;
        TunerState? state = null;
        for (var i = 0; i < 10; i++)
        {
            try { state = new TunerRunner(cfg, h, h, h.Store, h.Log, h).Run(resume); break; }
            catch (SimulatedSystemCrashException)
            {
                h.Reboot();
                resume = true;
                var open = h.Store.Load()!;
                // Anhalten, sobald ein Eingrenzungstest eingefroren ist, nachdem einer bestanden hat.
                if (open.Isolation is { } iso && !iso.Base.SequenceEqual(open.Validated)) break;
            }
        }
        Assert.Null(state);
        var mid = h.Store.Load()!;
        Assert.Equal(Phase.Isolation, mid.Phase);
        Assert.NotNull(mid.InFlight);
        var keep = Optimizer.BestPassedVector(mid);
        Assert.Equal(-28, keep[0]);                    // Kern 0 bis 7: in der Eingrenzung bestanden
        Assert.Equal(-26, mid.Validated[0]);           // bestätigt ist noch der Stand davor
        Assert.Equal(-26, keep[8]);
        var trialsBefore = h.Trials.Count;

        var (done, _) = RunToEnd(h, cfg, resume: true, finishEarly: true);
        Assert.Equal(Phase.Done, done.Phase);
        Assert.Equal(keep, done.FinalOffsets);
        Assert.Contains("vorzeitig abgeschlossen", done.EarlyFinishNote);
        Assert.Contains("ungeprüft verworfen", done.EarlyFinishNote);
        // Danach lief genau ein Test: die Endprüfung mit den übernommenen Werten. Kein weiterer Suchschritt.
        var later = h.Trials.Skip(trialsBefore).ToList();
        Assert.Equal(TrialKind.FinalValidation, Assert.Single(later).Kind);
        Assert.Equal(keep, later[0].Vector);
        Assert.All(done.Cores, c => Assert.NotEqual(CoreStatus.Active, c.Status));
        Assert.Contains(h.Events("finished_early"), _ => true);
        // Ausserhalb der Suche ändert der Wunsch nichts.
        Assert.False(new Optimizer(cfg, new NullEventLog()).FinishEarly(done));
    }
}
