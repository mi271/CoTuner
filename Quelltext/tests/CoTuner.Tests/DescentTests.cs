using System.Text.Json;
using CoTuner.Core;

namespace CoTuner.Tests;

/// <summary>
/// Abstiegsverfahren (Entwurfsvorgabe): Startwert je CCD, alle offenen Kerne sinken gemeinsam,
/// ein Fehler nimmt nur den betroffenen Kern zurück, die anderen sinken weiter.
/// </summary>
public class DescentTests
{
    private static readonly int[] Limits = [-13, -15, -12, -20];

    private static TunerConfig Config(int[]? start = null, int floor = -20, int step = 1) => new()
    {
        CoreCount = 4, CoresPerCcd = 2, StartOffsetPerCcd = start ?? [-10, -11], FloorOffset = floor, CoarseStep = step,
        Mode = SearchMode.Descent, SafetyMargin = 0, ComboMinutes = 5, FinalValidationMinutes = 30,
        MaxFailuresPerCore = 8, MaxSystemCrashes = 20, MaxTrials = 400,
    };

    /// <summary>Instabil ist ein Kern, der tiefer steht als seine Grenze.</summary>
    private static List<int> Unstable(TrialSpec t, int[] limits) =>
        Enumerable.Range(0, limits.Length).Where(i => t.Vector[i] < limits[i]).ToList();

    private static void AssertNeverRestsUnstable(Harness h, int[] limits)
    {
        foreach (var e in h.Events("smu_write").Where(e => e.GetProperty("purpose").GetString() == "confirmed"))
        {
            var v = e.GetProperty("vector").EnumerateArray().Select(x => x.GetInt32()).ToArray();
            for (var i = 0; i < v.Length; i++) Assert.True(v[i] >= limits[i], $"Ruhewert Kern {i}: {v[i]} liegt unter der Grenze {limits[i]}");
        }
    }

    [Fact]
    public void Zuordenbare_Fehler_nehmen_nur_den_Kern_zurueck_und_die_anderen_sinken_weiter()
    {
        var h = new Harness(4);
        h.Decide = t => Unstable(t, Limits) is { Count: > 0 } bad
            ? new Observation(OutcomeKind.ComputeError, 1) { SuspectCores = [bad[0]] }
            : Harness.Pass(t);
        var s = h.RunToEnd(Config());

        Assert.Equal(Phase.Done, s.Phase);
        Assert.Equal(Limits, s.FinalOffsets);
        Assert.Equal([CoreStatus.Converged, CoreStatus.Converged, CoreStatus.Converged, CoreStatus.FloorReached], s.Cores.Select(c => c.Status));
        Assert.Equal([-14], s.Cores[0].Failed);
        Assert.Equal([-13], s.Cores[2].Failed);
        Assert.DoesNotContain(h.Trials, t => t.Kind is TrialKind.PerCore or TrialKind.Baseline);
        // Die erste Runde prüft die Startwerte je CCD, danach sinkt jeder offene Kern um genau einen Punkt.
        Assert.Equal([-10, -10, -11, -11], h.Trials[0].Vector);
        Assert.Equal([-11, -11, -12, -12], h.Trials[1].Vector);
        // Nach dem Fehler von Kern 2 bei -13 läuft Kern 3 weiter bis zur Untergrenze.
        Assert.Contains(h.Trials, t => t.Vector.SequenceEqual(new[] { -13, -15, -12, -20 }) && t.Kind == TrialKind.Combo);
        Assert.Equal(0, h.Offsets.Sum());
        AssertNeverRestsUnstable(h, Limits);
        Assert.All(h.Events("candidate_failed"), e => Assert.Equal("LoadGroup", e.GetProperty("basis").GetString()));
    }

    [Fact]
    public void In_2er_Schritten_wird_nach_einem_Fehler_der_Wert_dazwischen_geprueft_und_gilt_nur_wenn_er_besteht()
    {
        // Kern 0: -12 besteht, -14 scheitert, der Zwischenwert -13 besteht. Kern 2: -13 scheitert, -12 besteht.
        var h = new Harness(4);
        h.Decide = t => Unstable(t, Limits) is { Count: > 0 } bad
            ? new Observation(OutcomeKind.ComputeError, 1) { SuspectCores = [bad[0]] }
            : Harness.Pass(t);
        var s = h.RunToEnd(Config(step: 2));
        Assert.Equal(Phase.Done, s.Phase);
        Assert.Equal(Limits, s.FinalOffsets);
        Assert.Equal([-14], s.Cores[0].Failed);
        Assert.Contains(-13, s.Cores[0].Passed);
        Assert.Equal([-16], s.Cores[1].Failed);
        Assert.Equal([-13], s.Cores[2].Failed);
        Assert.Equal([-10, -10, -11, -11], h.Trials[0].Vector);
        Assert.Equal([-12, -12, -13, -13], h.Trials[1].Vector);
        // Kern 3 erreicht die Untergrenze -20 von -19 aus mit einem verkürzten letzten Schritt.
        Assert.Equal(CoreStatus.FloorReached, s.Cores[3].Status);
        AssertNeverRestsUnstable(h, Limits);

        // Scheitert auch der Zwischenwert, gilt der letzte bestandene Wert.
        int[] limits = [-12, -15, -12, -20];
        var h2 = new Harness(4);
        h2.Decide = t => Unstable(t, limits) is { Count: > 0 } bad
            ? new Observation(OutcomeKind.ComputeError, 1) { SuspectCores = [bad[0]] }
            : Harness.Pass(t);
        var s2 = h2.RunToEnd(Config(step: 2));
        Assert.Equal(limits, s2.FinalOffsets);
        Assert.Equal([-14, -13], s2.Cores[0].Failed);
        Assert.Equal(CoreStatus.Converged, s2.Cores[0].Status);
        // Kein Wert wird je in 1er-Schritten erreicht, solange kein Fehler vorliegt.
        Assert.True(h2.Trials.Count < h.Trials.Count + 3);
        AssertNeverRestsUnstable(h2, limits);
    }

    [Fact]
    public void Nicht_zuordenbare_Fehler_werden_durch_Halbieren_eingegrenzt()
    {
        var h = new Harness(4);
        h.Decide = t => Unstable(t, Limits).Count > 0 ? Harness.Fail() : Harness.Pass(t);
        var s = h.RunToEnd(Config());

        Assert.Equal(Phase.Done, s.Phase);
        Assert.Equal(Limits, s.FinalOffsets);
        Assert.Contains(h.Trials, t => t.Kind == TrialKind.Isolation);
        Assert.All(h.Events("candidate_failed"), e => Assert.Equal("Isolation", e.GetProperty("basis").GetString()));
        AssertNeverRestsUnstable(h, Limits);
    }

    [Fact]
    public void Freeze_ohne_Zuordnung_wird_nach_dem_Neustart_eingegrenzt_und_der_Lauf_endet_mit_denselben_Werten()
    {
        var h = new Harness(4);
        h.Decide = t => Unstable(t, Limits).Count > 0 ? Harness.Fail(OutcomeKind.SystemCrash) : Harness.Pass(t);
        var s = h.RunToEnd(Config());

        Assert.Equal(Phase.Done, s.Phase);
        Assert.Equal(Limits, s.FinalOffsets);
        Assert.True(s.SystemCrashes >= 3);
        AssertNeverRestsUnstable(h, Limits);
    }

    [Fact]
    public void Zu_tiefer_Startwert_wird_Punkt_fuer_Punkt_zurueckgenommen()
    {
        var limits = new[] { -8, -30, -30, -30 };
        var h = new Harness(4);
        h.Decide = t => Unstable(t, limits) is { Count: > 0 } bad ? new Observation(OutcomeKind.ComputeError, 1) { SuspectCores = [bad[0]] } : Harness.Pass(t);
        var s = h.RunToEnd(Config(start: [-10, -10], floor: -12));

        Assert.Equal(Phase.Done, s.Phase);
        Assert.Equal(new[] { -8, -12, -12, -12 }, s.FinalOffsets);
        Assert.Equal([-10, -9], s.Cores[0].Failed);
        AssertNeverRestsUnstable(h, limits);
    }

    [Fact]
    public void Endpruefung_mit_zuordenbarem_Fehler_nimmt_nur_diesen_Kern_zurueck_und_wird_wiederholt()
    {
        // Kern 1 hält -15 im kurzen Rundentest, in der langen Endprüfung aber erst -14.
        var h = new Harness(4);
        h.Decide = t =>
        {
            if (Unstable(t, Limits) is { Count: > 0 } bad) return new Observation(OutcomeKind.ComputeError, 1) { SuspectCores = [bad[0]] };
            if (t.Kind == TrialKind.FinalValidation && t.Vector[1] < -14) return new Observation(OutcomeKind.ComputeError, 20) { SuspectCores = [1] };
            return Harness.Pass(t);
        };
        var s = h.RunToEnd(Config());

        Assert.Equal(Phase.Done, s.Phase);
        Assert.Equal(new[] { -13, -14, -12, -20 }, s.FinalOffsets);
        Assert.Equal(2, h.Trials.Count(t => t.Kind == TrialKind.FinalValidation));
        Assert.Equal(1, s.FinalRelaxations);
    }

    [Fact]
    public void Endpruefung_ohne_Zuordnung_nimmt_alle_abgesenkten_Kerne_einen_Punkt_zurueck()
    {
        var h = new Harness(4);
        var finals = 0;
        h.Decide = t =>
        {
            if (Unstable(t, Limits) is { Count: > 0 } bad) return new Observation(OutcomeKind.ComputeError, 1) { SuspectCores = [bad[0]] };
            if (t.Kind == TrialKind.FinalValidation && finals++ == 0) return Harness.Fail(OutcomeKind.SystemCrash);
            return Harness.Pass(t);
        };
        var s = h.RunToEnd(Config());

        Assert.Equal(Phase.Done, s.Phase);
        Assert.Equal(new[] { -12, -14, -11, -19 }, s.FinalOffsets);
        Assert.Single(h.Events("final_relaxed"));
    }

    [Fact]
    public void Endpruefung_mit_Fehler_einer_gebundenen_Gruppe_nimmt_nur_diese_Gruppe_zurueck()
    {
        var h = new Harness(4);
        var finals = 0;
        h.Decide = t =>
        {
            if (Unstable(t, Limits) is { Count: > 0 } bad) return new Observation(OutcomeKind.ComputeError, 1) { SuspectCores = [bad[0]] };
            if (t.Kind == TrialKind.FinalValidation && finals++ == 0) return new Observation(OutcomeKind.ComputeError, 20) { SuspectCores = [0, 1] };
            return Harness.Pass(t);
        };
        var s = h.RunToEnd(Config());
        Assert.Equal(new[] { -12, -14, -12, -20 }, s.FinalOffsets);
    }

    [Fact]
    public void Endpruefung_die_immer_fehlschlaegt_endet_ohne_Empfehlung()
    {
        var h = new Harness(4);
        h.Decide = t => t.Kind == TrialKind.FinalValidation ? Harness.Fail() : Harness.Pass(t);
        var s = h.RunToEnd(Config(floor: -12) with { MaxFinalRelaxations = 2 });

        Assert.Equal(Phase.Halted, s.Phase);
        Assert.Equal(HaltReason.FinalValidationFailed, s.HaltReason);
        Assert.Null(s.FinalOffsets);
        Assert.Equal(0, h.Offsets.Sum());
    }

    [Fact]
    public void Abstieg_beginnt_nur_vom_Rueckfallwert_und_schreibt_sonst_nichts()
    {
        var h = new Harness(4, bootOffset: -5);
        var s = h.RunToEnd(Config());
        Assert.Equal(HaltReason.PreflightMismatch, s.HaltReason);
        Assert.Empty(h.Writes);
    }

    [Fact]
    public void Groessere_Schrittweite_sucht_nach_dem_Fehler_in_Einerschritten_weiter()
    {
        var h = new Harness(4);
        h.Decide = t => Unstable(t, Limits) is { Count: > 0 } bad ? new Observation(OutcomeKind.ComputeError, 1) { SuspectCores = [bad[0]] } : Harness.Pass(t);
        var s = h.RunToEnd(Config(start: [-10, -10], step: 5));
        Assert.Equal(Phase.Done, s.Phase);
        Assert.Equal(Limits, s.FinalOffsets);
    }

    [Fact]
    public void Ein_Kern_sinkt_nicht_weiter_wenn_sein_Takt_bei_geringer_Last_nicht_mehr_steigt_die_anderen_schon()
    {
        // Nachgebildet: 9 MHz je Punkt. Kern 0 gewinnt unter -13 nichts mehr, Kern 2 wird nicht gemessen.
        // Fehler gäbe es für alle erst unter -18.
        var limits = new[] { -18, -18, -18, -18 };
        static double?[] Light(int[] v) => [5000 + 9 * Math.Min(-v[0], 13), 5000 + 9 * -v[1], null, 5100 + 9 * -v[3] + (v[3] % 2 == 0 ? 3 : -3)];
        Func<TrialSpec, Observation> decide = t => Unstable(t, limits) is { Count: > 0 } bad
            ? new Observation(OutcomeKind.ComputeError, 1) { SuspectCores = [bad[0]] }
            : Harness.Pass(t) with { PerformanceMHz = 4500, CoreLightMHz = Light(t.Vector) };
        var h = new Harness(4) { Decide = decide };
        var s = h.RunToEnd(Config(start: [-10, -10]) with { MinGainMHz = 5 });

        Assert.Equal(Phase.Done, s.Phase);
        Assert.True(s.StoppedForNoGain);
        // Kern 0: letzter Gewinn bei -13, danach drei Runden ohne Gewinn, also Stopp bei -16. Die anderen bis zur Fehlergrenze.
        Assert.Equal(new[] { -16, -18, -18, -18 }, s.FinalOffsets);
        Assert.Equal("kein Taktgewinn mehr", s.Cores[0].StatusReason);
        Assert.Empty(s.Cores[0].Failed);
        Assert.Equal(new[] { -19 }, s.Cores[1].Failed);
        Assert.Empty(s.Cores[2].LightClock); // ohne Messwert kein Abbruch nach Leistung
        Assert.Single(h.Events("descent_stopped_no_gain"));
        var report = Report.Text(Config() with { MinGainMHz = 5 }, s, "");
        Assert.Contains("Abstieg beendet:", report);
        Assert.Contains("Takt Kern  0 bei geringer Last je Runde: 5090 5099 5108 5117 5117 5117 5117", report);

        // Ohne Kriterium läuft auch Kern 0 bis in den Fehler.
        h = new Harness(4) { Decide = decide };
        s = h.RunToEnd(Config(start: [-10, -10]));
        Assert.False(s.StoppedForNoGain);
        Assert.Equal(new[] { -18, -18, -18, -18 }, s.FinalOffsets);
    }

    [Fact]
    public void Abstiegskonfiguration_verlangt_Endpruefung_ohne_Reserve()
    {
        Assert.NotEmpty((Config() with { SafetyMargin = 2 }).Validate());
        Assert.Empty(Config().Validate());
    }
}
