using CoTuner.Core;

namespace CoTuner.Tests;

public class OptimizerTests
{
    [Fact]
    public void Grobsuche_geht_in_Fuenferschritten_bis_zur_Untergrenze()
    {
        var h = new Harness();
        var s = h.RunToEnd(Harness.Config());

        Assert.Equal(Phase.Done, s.Phase);
        Assert.Equal([-5, -10, -15, -20, -25, -30], h.CandidatesOf(0));
        Assert.All(s.Cores, c => Assert.Equal(CoreStatus.FloorReached, c.Status));
        Assert.Equal([-27, -27, -27, -27], s.FinalOffsets!);
        Assert.Equal(TrialKind.Baseline, h.Trials[0].Kind);
        Assert.Equal(TrialKind.FinalValidation, h.Trials[^1].Kind);
    }

    [Fact]
    public void Untergrenze_wird_auch_bei_ungeradem_Schritt_nicht_unterschritten()
    {
        var h = new Harness();
        h.RunToEnd(Harness.Config() with { FloorOffset = -12 });
        Assert.Equal([-5, -10, -12], h.CandidatesOf(1));
        Assert.All(h.Writes, w => Assert.All(w, v => Assert.InRange(v, -12, 0)));
    }

    [Fact]
    public void Im_Einzelkerntest_weicht_genau_ein_Kern_vom_bestaetigten_Vektor_ab()
    {
        var h = new Harness();
        var confirmed = new int[4];
        h.Decide = t =>
        {
            if (t.Kind == TrialKind.PerCore)
            {
                var differing = Enumerable.Range(0, 4).Where(i => t.Vector[i] != confirmed[i]).ToArray();
                Assert.Equal([t.Core!.Value], differing);
                confirmed[t.Core.Value] = t.Candidate!.Value;
            }
            return Harness.Pass(t);
        };
        h.RunToEnd(Harness.Config());
        Assert.Contains(h.Trials, t => t.Kind == TrialKind.PerCore);
    }

    [Theory]
    [InlineData(FineStrategy.TowardZeroFromFailure, new[] { -5, -10, -15, -20, -25, -24, -23, -22 })]
    [InlineData(FineStrategy.FromLastPass, new[] { -5, -10, -15, -20, -25, -21, -22, -23 })]
    [InlineData(FineStrategy.Bisect, new[] { -5, -10, -15, -20, -25, -23, -22 })]
    public void Feinsuche_findet_die_Grenze_mit_jeder_Strategie(FineStrategy strategy, int[] expected)
    {
        var h = new Harness { Decide = Harness.Thresholds([-22, -100, -100, -100]) };
        var s = h.RunToEnd(Harness.Config() with { FineStrategy = strategy });

        Assert.Equal(expected, h.CandidatesOf(0));
        Assert.Equal(-22, s.Cores[0].Current);
        Assert.Equal(CoreStatus.Converged, s.Cores[0].Status);
        Assert.Equal(-19, s.FinalOffsets![0]);
    }

    [Fact]
    public void Fehlgeschlagene_und_negativere_Werte_werden_nie_erneut_gesetzt()
    {
        var h = new Harness { Decide = Harness.Thresholds([-7, -13, -22, -1]) };
        h.RunToEnd(Harness.Config() with { FineStrategy = FineStrategy.Bisect });

        for (var core = 0; core < 4; core++)
        {
            int? failBound = null;
            foreach (var t in h.Trials)
            {
                if (failBound is { } fb) Assert.True(t.Vector[core] > fb, $"Kern {core}: {t.Vector[core]} nach Fehler bei {fb}");
                if (t.Kind == TrialKind.PerCore && t.Core == core && t.Candidate < new[] { -7, -13, -22, -1 }[core])
                    failBound = Math.Max(failBound ?? int.MinValue, t.Candidate!.Value);
            }
        }
    }

    [Fact]
    public void Reserve_fuehrt_nie_ueber_den_Referenzwert_hinaus()
    {
        var h = new Harness { Decide = Harness.Thresholds([-2, -100, -100, -100]) };
        var s = h.RunToEnd(Harness.Config());
        Assert.Equal(-2, s.Cores[0].Current);
        Assert.Equal(0, s.FinalOffsets![0]);
    }

    [Fact]
    public void Instabile_Referenz_fuehrt_zum_Abbruch_ohne_CO_Aenderung()
    {
        var h = new Harness { Decide = _ => Harness.Fail() };
        var s = h.RunToEnd(Harness.Config());

        Assert.Equal(Phase.Halted, s.Phase);
        Assert.Equal(HaltReason.BaselineUnstable, s.HaltReason);
        Assert.Single(h.Trials);
        Assert.All(h.Writes, w => Assert.Equal([0, 0, 0, 0], w));
        Assert.Null(s.FinalOffsets);
    }

    [Fact]
    public void Nicht_zuordenbarer_Fehler_wird_eingegrenzt_statt_einen_Kern_zu_raten()
    {
        // Kern 2 besteht jeden Einzelkerntest, ist im Kombinationstest aber ab -10 instabil.
        var h = new Harness(cores: 8) { Decide = Harness.Thresholds(
            Enumerable.Repeat(-100, 8).ToArray(), [-100, -100, -9, -100, -100, -100, -100, -100]) };
        var s = h.RunToEnd(Harness.Config(8));

        Assert.Equal(Phase.Done, s.Phase);
        Assert.Contains(h.Trials, t => t.Kind == TrialKind.Isolation);
        Assert.Equal(-9, s.Cores[2].Current);
        Assert.Contains(-10, s.Cores[2].Failed);
        // Kein anderer Kern hat je einen Fehler zugeschrieben bekommen.
        Assert.All(s.Cores.Where(c => c.Core != 2), c => Assert.Empty(c.Failed));
        Assert.All(s.Cores.Where(c => c.Core != 2), c => Assert.Equal(-30, c.Current));
        Assert.All(h.Events("candidate_failed"), e =>
        {
            Assert.Equal(2, e.GetProperty("core").GetInt32());
            Assert.Equal("Isolation", e.GetProperty("basis").GetString());
        });
    }

    [Fact]
    public void Eingrenzung_testet_Teilmengen_nur_mit_bereits_bestandenen_Werten()
    {
        var h = new Harness(cores: 8) { Decide = Harness.Thresholds(
            Enumerable.Repeat(-100, 8).ToArray(), [-100, -100, -100, -100, -100, -100, -7, -100]) };
        h.RunToEnd(Harness.Config(8));

        var iso = h.Trials.Where(t => t.Kind == TrialKind.Isolation).ToList();
        Assert.NotEmpty(iso);
        Assert.All(iso, t => Assert.True(t.Subset.Length is > 0 and < 8));
    }

    [Fact]
    public void Fehler_eines_bereits_bestaetigten_Vektors_ohne_Zuordnung_haelt_an()
    {
        var cfg = Harness.Config();
        var s = TunerState.Create(cfg);
        s.Phase = Phase.Search;
        var opt = new Optimizer(cfg, new NullEventLog());
        var combo = new TrialSpec { Id = 1, Kind = TrialKind.Combo, Vector = cfg.ReferenceVector(), Minutes = 10 };

        opt.Apply(s, combo, Harness.Fail());

        Assert.Equal(Phase.Halted, s.Phase);
        Assert.Equal(HaltReason.UnexplainedInstability, s.HaltReason);
        Assert.All(s.Cores, c => Assert.Empty(c.Failed));
    }

    [Fact]
    public void WHEA_auf_anderem_Kern_wird_nur_bei_nachgewiesener_Zuordnung_diesem_zugeschrieben()
    {
        Observation Script(TrialSpec t) =>
            // Beim ersten Test von Kern 1 auf -10 meldet WHEA die APIC-ID von Kern 0 (APIC 0).
            t is { Kind: TrialKind.PerCore, Core: 1, Candidate: -10 } && t.Vector[0] == -10
                ? Harness.Fail(OutcomeKind.WheaError, apic: 0)
                : Harness.Pass(t);

        var verified = new Harness { Decide = Script };
        var s1 = verified.RunToEnd(Harness.Config() with
        {
            WheaApicMappingVerified = true, ApicToCore = new() { [0] = 0, [2] = 1, [4] = 2, [6] = 3 },
        });
        Assert.Contains(-10, s1.Cores[0].Failed);     // Kern 0 verliert seinen bestätigten Wert
        Assert.DoesNotContain(-10, s1.Cores[1].Failed); // Kern 1 wird nicht beschuldigt
        Assert.Equal(2, verified.CandidatesOf(1).Count(c => c == -10)); // Test wird wiederholt

        var unverified = new Harness { Decide = Script };
        var s2 = unverified.RunToEnd(Harness.Config());
        Assert.Empty(s2.Cores[0].Failed);
        Assert.Contains(-10, s2.Cores[1].Failed);     // nur der veränderte Kern kommt in Frage
        Assert.Equal("SingleVariable", unverified.Events("candidate_failed").First().GetProperty("basis").GetString());
    }

    [Fact]
    public void WHEA_mit_nachgewiesener_Zuordnung_im_Kombinationstest_erspart_die_Eingrenzung()
    {
        var failed = false;
        var h = new Harness
        {
            Decide = t =>
            {
                if (t.Kind != TrialKind.Combo || failed) return Harness.Pass(t);
                failed = true;
                return Harness.Fail(OutcomeKind.WheaError, apic: 6);
            },
        };
        var s = h.RunToEnd(Harness.Config() with
        {
            WheaApicMappingVerified = true, ApicToCore = new() { [0] = 0, [2] = 1, [4] = 2, [6] = 3 },
        });
        Assert.DoesNotContain(h.Trials, t => t.Kind == TrialKind.Isolation);
        Assert.Contains(-5, s.Cores[3].Failed);
        Assert.Equal("WheaApic", h.Events("candidate_failed").First().GetProperty("basis").GetString());
    }

    [Fact]
    public void Kern_wird_nach_zu_vielen_Fehlern_geparkt_und_bleibt_auf_bestaetigtem_Wert()
    {
        var h = new Harness { Decide = Harness.Thresholds([-21, -100, -100, -100]) };
        var s = h.RunToEnd(Harness.Config() with { MaxFailuresPerCore = 2 });
        Assert.Equal(CoreStatus.Parked, s.Cores[0].Status);
        Assert.Equal(-20, s.Cores[0].Current);
        Assert.Equal([-25, -24], s.Cores[0].Failed);
        Assert.Equal(Phase.Done, s.Phase);
    }

    [Fact]
    public void Erschoepftes_Budget_verwendet_nur_den_im_Kombinationstest_bestaetigten_Stand()
    {
        var h = new Harness();
        // 1 Baseline + 4 Einzelkern + 1 Kombi (Runde 1) + 2 Einzelkerntests aus Runde 2.
        var s = h.RunToEnd(Harness.Config() with { MaxTrials = 8 });

        Assert.True(s.BudgetExhausted);
        Assert.Equal(Phase.Done, s.Phase);
        Assert.Equal([-5, -5, -5, -5], s.ConfirmedVector());   // Runde 2 war noch nicht kombiniert geprüft
        Assert.Equal([-2, -2, -2, -2], s.FinalOffsets!);
        Assert.Equal(TrialKind.FinalValidation, h.Trials[^1].Kind);
    }

    [Fact]
    public void Fehlgeschlagene_Endvalidierung_ergibt_keine_Empfehlung()
    {
        var h = new Harness { Decide = t => t.Kind == TrialKind.FinalValidation ? Harness.Fail() : Harness.Pass(t) };
        var s = h.RunToEnd(Harness.Config());
        Assert.Equal(HaltReason.FinalValidationFailed, s.HaltReason);
        Assert.Null(s.FinalOffsets);
        Assert.Contains("Kein Endvektor", Report.Text(Harness.Config(), s, "TEST"));
    }

    [Theory]
    [InlineData(FineStrategy.TowardZeroFromFailure)]
    [InlineData(FineStrategy.FromLastPass)]
    [InlineData(FineStrategy.Bisect)]
    public void Kandidatenwahl_liegt_immer_strikt_zwischen_Fehlergrenze_und_bestem_Wert(FineStrategy strategy)
    {
        var cfg = Harness.Config() with { FineStrategy = strategy };
        var opt = new Optimizer(cfg, new NullEventLog());
        for (var best = 0; best >= -30; best--)
        for (var fail = best - 1; fail >= -31; fail--)
        {
            var core = new CoreState { Current = best, Passed = [best], Failed = [fail] };
            var cand = opt.NextCandidate(core);
            if (fail == best - 1 || fail + 1 > best - 1) Assert.Null(cand);
            else Assert.InRange(cand!.Value, Math.Max(fail + 1, cfg.FloorOffset), best - 1);
        }
    }
}
