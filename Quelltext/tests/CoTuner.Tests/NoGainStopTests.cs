using CoTuner.Cli;
using CoTuner.Core;
using CoTuner.Preflight;

namespace CoTuner.Tests;

/// <summary>Die CO-Suche endet nicht mehr wegen fehlenden Taktgewinns; die Tafel bleibt bei jedem Ereignis einzeilig.</summary>
public class NoGainStopTests
{
    // Der gemessene Takt steigt nie: Mit dem alten Kriterium hört jeder Kern nach wenigen Runden auf.
    private static Observation Flat(TrialSpec t, int[] limits) =>
        t.Vector.Where((v, i) => v < limits[i]).Any()
            ? new Observation(OutcomeKind.SystemCrash, 5)
            : new Observation(OutcomeKind.Pass, t.Minutes) { PerformanceMHz = 4600, CoreLightMHz = [.. t.Vector.Select(_ => (double?)5100)] };

    private static readonly int[] Limits = [-33, -31, -30, -32];

    private static TunerConfig Config(bool noGainStop) => SearchPlan.ForDescent(-20, -20, -50).ToConfig() with
    {
        CoreCount = 4, CoresPerCcd = 2, TunedCores = [], MinGainMHz = 10, NoGainStop = noGainStop,
    };

    [Fact]
    public void Ohne_Taktgewinn_sucht_jeder_Kern_weiter_bis_zu_seiner_Fehlergrenze()
    {
        var old = new Harness(4) { Decide = t => Flat(t, Limits) };
        var (before, _) = PretestTests.RunToEnd(old, Config(noGainStop: false));
        Assert.Equal(Phase.Done, before.Phase);
        Assert.All(before.Cores, c => Assert.Equal(Optimizer.NoGainReason, c.StatusReason));
        Assert.All(before.FinalOffsets!, v => Assert.True(v > -28)); // früh beendet, weit über der Grenze

        var h = new Harness(4) { Decide = t => Flat(t, Limits) };
        var (after, _) = PretestTests.RunToEnd(h, Config(noGainStop: true));
        Assert.Equal(Phase.Done, after.Phase);
        Assert.Equal(Limits, after.FinalOffsets);
        Assert.DoesNotContain(after.Cores, c => c.StatusReason == Optimizer.NoGainReason);
        Assert.Empty(h.Events("descent_stopped_no_gain"));
        Assert.All(after.Cores, c => Assert.NotEmpty(c.LightClock)); // der Takt wird weiter gemessen und gespeichert
        // Der Schalter gehört nicht zum Prüfwert: Ein älterer Lauf bleibt fortsetzbar.
        Assert.Equal(Config(false).Hash(), Config(true).Hash());
        // Die Wahl des Benutzers steuert beide Phasen und ändert keinen der beiden Prüfwerte.
        var go = SearchPlan.ForDescent(-20, -20, -50);
        var stop = go with { StopAtNoGain = true };
        Assert.True(go.ToConfig().NoGainStop);
        Assert.False(stop.ToConfig().NoGainStop);
        Assert.True(go.ToPlatformConfig(new int[16]).NoGainStop);
        Assert.False(stop.ToPlatformConfig(new int[16]).NoGainStop);
        Assert.Equal(go.ToConfig().Hash(), stop.ToConfig().Hash());
        Assert.Equal(go.ToPlatformConfig(new int[16]).Hash(), stop.ToPlatformConfig(new int[16]).Hash());
        Assert.DoesNotContain("StopAtNoGain", System.Text.Json.JsonSerializer.Serialize(stop, Json.Options)); // steht nicht in lauf.json
    }

    private static TunerState Stopped(Phase phase)
    {
        var s = new TunerState { Phase = phase, Validated = [-28, -28, -25, -28] };
        for (var c = 0; c < 4; c++) s.Cores.Add(new CoreState { Core = c, Current = s.Validated[c], Status = CoreStatus.Active });
        s.Cores[1].Status = CoreStatus.Converged; s.Cores[1].StatusReason = Optimizer.NoGainReason;        // nur fehlender Taktgewinn
        s.Cores[2].Status = CoreStatus.Converged; s.Cores[2].StatusReason = "Grenze gefunden"; s.Cores[2].Failed.Add(-26); // durch Fehler fertig
        s.StoppedForNoGain = true;
        return s;
    }

    [Theory]
    [InlineData(Phase.Search, true)]
    [InlineData(Phase.Isolation, true)]
    [InlineData(Phase.FinalValidation, true)]   // alle Kerne fertig, Endprüfung noch nicht bestanden: zurück in die Suche
    [InlineData(Phase.Done, false)]             // CO-Ergebnis steht fest und kann Grundlage der Phasen 2 und 3 sein
    [InlineData(Phase.Halted, false)]
    public void Beim_Fortsetzen_suchen_nur_die_wegen_Taktgewinn_beendeten_Kerne_wieder(Phase phase, bool reopens)
    {
        var h = new Harness(4);
        var s = Stopped(phase);
        Assert.Equal(reopens, new Optimizer(Config(true), h.Log).ReopenNoGainCores(s));
        Assert.Equal(reopens ? CoreStatus.Active : CoreStatus.Converged, s.Cores[1].Status);
        Assert.Equal(CoreStatus.Converged, s.Cores[2].Status);
        Assert.Equal("Grenze gefunden", s.Cores[2].StatusReason);
        if (reopens) Assert.NotEqual(Phase.FinalValidation, s.Phase);
        // Nicht mitten in einem Test, nicht nach vorzeitigem Abschluss, nicht ohne den Schalter.
        var mid = Stopped(Phase.Search); mid.InFlight = new TrialSpec { Id = 1, Vector = [0, 0, 0, 0] };
        Assert.False(new Optimizer(Config(true), h.Log).ReopenNoGainCores(mid));
        var early = Stopped(Phase.FinalValidation); early.EarlyFinishNote = "x";
        Assert.False(new Optimizer(Config(true), h.Log).ReopenNoGainCores(early));
        Assert.False(new Optimizer(Config(false), h.Log).ReopenNoGainCores(Stopped(Phase.Search)));
    }

    [Fact]
    public void Volllast_Takt_zaehlt_nur_Messpunkte_unter_voller_Last_und_haengt_nicht_von_An_und_Auslauf_ab()
    {
        var t0 = new DateTime(2000, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        SensorSample Sample(int i, double mhz, double load) => new(t0.AddSeconds(2 * i), 70, new SortedDictionary<int, double>(), 120, new SortedDictionary<int, double>(),
            new SortedDictionary<int, double> { [0] = mhz, [1] = mhz + 100 }, new SortedDictionary<int, double> { [0] = load, [1] = load }, new SortedDictionary<int, double>());
        var steady = Enumerable.Range(0, 30).Select(i => Sample(i, 4700, 100)).ToList();
        // Dieselbe Last, aber mit Anlauf, einer Pause zwischen zwei Rechenverfahren und einem Messpunkt nach dem Lastende.
        List<SensorSample> ragged = [Sample(-2, 150, 3), Sample(-1, 900, 40), .. steady.Take(15), Sample(40, 2400, 55), .. steady.Skip(15), Sample(41, 350, 8)];
        Assert.Equal(new[] { 4700.0, 4800.0 }, HardwareStressPort.FullLoadClocks(steady, 2));
        Assert.Equal(new[] { 4700.0, 4800.0 }, HardwareStressPort.FullLoadClocks(ragged, 2));
        // Das einfache Mittel über alle Messpunkte läge hier mehr als 400 MHz tiefer.
        Assert.True(ragged.Average(x => x.CoreEffectiveMHz[0]) < 4300);
        // Ein Kern ohne Messpunkt unter voller Last liefert keinen Wert, statt einen falschen.
        Assert.Single(HardwareStressPort.FullLoadClocks([Sample(0, 4700, 100) with { CoreLoadPct = new SortedDictionary<int, double> { [0] = 100, [1] = 20 } }], 2));
    }

    public static TheoryData<string, object> BoardEvents() => new()
    {
        { "candidate_failed", new { core = 13, value = -28, basis = "SingleVariable", detail = "Zeile 1\r\nZeile 2", fallback = -26 } },
        { "core_parked", new { core = 2, reason = "Maximale\nFehleranzahl" } },
        { "descent_stopped_no_gain", new { cores = new object[] { new { core = 1, value = -28, recentBestMHz = 5196.0, earlierBestMHz = 5199.5 }, new { core = 4, value = -28, recentBestMHz = 1.0, earlierBestMHz = 2.0 } }, minGainMHz = 12.0, window = 2 } },
        { "no_gain_reopened", new { cores = new[] { 1, 4 } } },
        { "finished_early", new { keep = new[] { -28, -26 } } },
        { "isolation_started", new { suspects = new[] { 8, 9 }, changed = new[] { 8, 9, 10, 11 }, loadGroup = (int[]?)null } },
        { "final_relaxed", new { cores = new[] { 3 }, vector = new[] { -1, -2 }, reason = OutcomeKind.ComputeError } },
        { "timeout_inconclusive", new { trial = 5, action = "Wiederholung" } },
        { "halted", new { reason = HaltReason.ReferenceUnstable, detail = "Kern 3:\r\n\tReferenzwert" } },
        { "platform_halted", new { detail = new { a = 1, b = "x\ny" } } },
        { "paused", new { trial = 3, detail = "Temperatur\n95" } },
        { "platform_paused", new { trial = 3, detail = (string?)null } },
        { "done", new { } },
        { "idle_relief", new { shaper = new[] { 3, 3, 0, 0, 0 }, count = 1 } },
        { "idle_co_relief", new { } },
        { "shaper_region_closed", new { region = 2, value = -4, reason = "Fehler bei -5,\nZwischenwert -4 bestätigt" } },
        { "boost_closed", new { limit = 5800, reason = "kein Taktgewinn" } },
        { "platform_phase", new { phase = PlatformPhase.Shaper, shaper = new[] { 0, 0, 0, 0, 0 } } },
        { "platform_trial_finished", new { trial = 4, decision = "bestanden,\nweiter" } },
    };

    [Theory]
    [MemberData(nameof(BoardEvents))]
    public void Jeder_Eintrag_der_Tafel_ist_lesbar_und_genau_eine_Zeile(string type, object data)
    {
        var message = ViewingEventLog.Describe(type, data);
        Assert.NotNull(message);
        var text = message!.Value.Text;
        Assert.DoesNotContain(text, char.IsControl);
        Assert.DoesNotContain('{', text);
        Assert.DoesNotContain('"', text);
        Assert.DoesNotContain("  ", text);
        if (type == "descent_stopped_no_gain") Assert.Equal("Kein Taktgewinn mehr: Kern 1, 4 sinkt nicht weiter", text);

        // In der Tafel: gleich viele Zeilen wie ohne den Eintrag plus höchstens die eine, keine passt nicht ins Fenster.
        var clock = new DateTime(2000, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        var view = new LiveRunView("Suchlauf", 8, 95, "runs/menue-ausgaben/x.txt", "rund 8 h", () => "", () => clock, _ => { });
        var before = view.Render().Count;
        view.Message(text, message.Value.Tone);
        var lines = view.Render();
        Assert.Equal(before, lines.Count); // "noch keine" wird durch den Eintrag ersetzt
        Assert.All(lines, l => Assert.True(l.Sum(x => x.Text.Length) <= Ui.Width));
    }

    [Fact]
    public void Zeilenumbrueche_erreichen_die_Tafel_nie_gleich_woher_der_Text_kommt()
    {
        var clock = new DateTime(2000, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        IReadOnlyList<Span[]> Board(string nl)
        {
            var view = new LiveRunView("Suchlauf", 8, 95, "runs/x.txt", "rund 8 h", () => $"letzte{nl}Zeile", () => clock, _ => { });
            view.Message($"{{{nl}  \"core\": 1,{nl}  \"value\": -28{nl}}}", Tone.Strong);
            view.Stage($"Phase 1:{nl}Curve Optimizer");
            view.TestStarted(new TrialSpec { Id = 7, Kind = TrialKind.Combo, Vector = [.. Enumerable.Repeat(-20, 16)], Minutes = 12 }, $"Runden{nl}test", 720);
            view.Part($"Last{nl}wechsel");
            return view.Render();
        }
        var lines = Board("\r\n");
        Assert.All(lines, l => Assert.All(l, x => Assert.DoesNotContain(x.Text, char.IsControl)));
        Assert.Contains(lines, l => string.Concat(l.Select(x => x.Text)).Contains("{ \"core\": 1, \"value\": -28 }"));
        // Mit Zeilenumbrüchen im Text hat die Tafel genau so viele Zeilen wie ohne.
        Assert.Equal(Board(" ").Count, lines.Count);
        Assert.Equal(Board(" ").Count, Board("\n").Count);
        Assert.Equal("a b c", ViewingEventLog.SingleLine(" a\r\n\tb \n c\n"));
    }
}
