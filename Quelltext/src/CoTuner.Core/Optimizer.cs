namespace CoTuner.Core;

/// <summary>
/// Reine Entscheidungslogik ohne Ein-/Ausgabe. <see cref="Next"/> liefert den nächsten Test,
/// <see cref="Apply"/> verarbeitet dessen Ergebnis. Der gesamte Zustand liegt in <see cref="TunerState"/>.
///
/// Grundsätze:
///  - In einem PerCore-Test weicht genau EIN Kern vom bestätigten Vektor ab. Ein Fehler in diesem Test
///    wird diesem Kern zugeschrieben (Basis SingleVariable), ohne dass das Testprogramm einen Kern nennen muss.
///  - Kombinationstests liefern ohne nachgewiesene WHEA-Zuordnung keinen Kern. Dann wird per
///    Gruppenhalbierung eingegrenzt; es wird nie eine Kernnummer geraten.
///  - Ein Wert gleich oder negativer als ein fehlgeschlagener Wert desselben Kerns wird nie wieder gesetzt.
/// </summary>
public sealed class Optimizer(TunerConfig cfg, IEventLog log)
{
    public TrialSpec? Next(TunerState s)
    {
        // Die Eingrenzung benennt den Auslöser erst hier, wenn nur noch ein Verdächtiger übrig ist: beim Fehler nachtragen.
        var failedBefore = s.Cores.Select(c => c.Failed.ToArray()).ToArray();
        var next = NextCore(s);
        var marked = s.Cores.Where(c => c.Failed.Count > failedBefore[c.Core].Length)
            .Select(c => $"Kern {c.Core}: {string.Join(" ", c.Failed.Except(failedBefore[c.Core]))} gilt als nicht stabil").ToList();
        if (marked.Count > 0) AppendConsequence(s, "; Ergebnis der Eingrenzung: " + string.Join("; ", marked));
        return next;
    }

    /// <summary>Ergänzt den letzten Fehler, der ein Ergebnis war; Einträge ohne Stabilitätsergebnis dazwischen bleiben unberührt.</summary>
    private static void AppendConsequence(TunerState s, string text)
    {
        var i = s.Failures.FindLastIndex(f => !f.NoResult);
        if (i >= 0) s.Failures[i] = s.Failures[i] with { Consequence = s.Failures[i].Consequence + text };
    }

    private TrialSpec? NextCore(TunerState s)
    {
        while (true)
        {
            if (s.Phase is not (Phase.Done or Phase.Halted) && s.TimeoutProbe is { CounterTestPending: true, Original: { } original })
            {
                // Gleiches Lastprofil wie der hängende Test, aber ausschliesslich bestätigte Werte.
                var confirmedVector = original.Kind switch
                {
                    TrialKind.PerCore => s.ConfirmedVector(),
                    TrialKind.Isolation => (int[])s.Isolation!.Base.Clone(),
                    _ => (int[])s.Validated.Clone(),
                };
                return NewTrial(s, TrialKind.CounterTest, confirmedVector, original.Minutes, original.Core);
            }

            switch (s.Phase)
            {
                case Phase.Done or Phase.Halted:
                    return null;

                case Phase.Baseline:
                    return NewTrial(s, TrialKind.Baseline, cfg.StartVector(), cfg.BaselineMinutes);

                case Phase.Search:
                {
                    if (!s.BudgetExhausted &&
                        (s.TrialsRun >= cfg.MaxTrials || s.ElapsedMinutes >= cfg.MaxRuntimeHours * 60))
                    {
                        // Budget erschöpft: nur das im Kombinationstest bestätigte Ergebnis wird weiterverwendet.
                        s.BudgetExhausted = true;
                        s.TimeoutProbe = null;
                        s.RoundQueue.Clear();
                        foreach (var c in s.Cores)
                        {
                            if (c.Current != s.Validated[c.Core])
                                log.Write("budget_revert", new { core = c.Core, from = c.Current, to = s.Validated[c.Core] });
                            c.Current = s.Validated[c.Core];
                            if (c.Status == CoreStatus.Active)
                            {
                                c.Status = CoreStatus.Parked;
                                c.StatusReason = "Budget erschöpft";
                            }
                        }
                        log.Write("budget_exhausted", new { trials = s.TrialsRun, elapsedMinutes = Math.Round(s.ElapsedMinutes, 3) });
                        s.Phase = Phase.FinalValidation;
                        continue;
                    }

                    if (cfg.Mode == SearchMode.Descent)
                    {
                        var pending = s.ConfirmedVector();
                        if (!pending.SequenceEqual(s.Validated))
                        {
                            // Vortest: jeden abgesenkten Kern einzeln kurz prüfen, alle anderen auf dem bestätigten Wert. Ein
                            // Fehler nennt so sofort den Kern. Bei nur einem abgesenkten Kern leistet das der Rundentest selbst.
                            var changed = cfg.OrderedCores().Where(i => pending[i] != s.Validated[i]).ToList();
                            if (cfg.SingleCorePretest && changed.Count > 1 && changed.Where(i => !s.PrePassed.Contains(i)).Cast<int?>().FirstOrDefault() is { } open)
                            {
                                var single = (int[])s.Validated.Clone();
                                single[open] = pending[open];
                                return NewTrial(s, TrialKind.PreTest, single, cfg.PretestMinutes, open, pending[open]);
                            }
                            return NewTrial(s, TrialKind.Combo, pending, cfg.ComboMinutes);
                        }

                        // Alles Bisherige ist bestätigt: jeder noch offene Kern sinkt um einen Schritt.
                        var movers = new List<int>();
                        foreach (var i in cfg.OrderedCores())
                        {
                            var c = s.Cores[i];
                            if (c.Status != CoreStatus.Active || NextCandidate(c) is not { } next) continue;
                            c.Current = next;
                            movers.Add(i);
                        }
                        if (movers.Count == 0)
                        {
                            s.Phase = Phase.FinalValidation;
                            continue;
                        }
                        s.Round++;
                        s.PrePassed.Clear();
                        log.Write("round_started", new { round = s.Round, cores = movers, vector = s.ConfirmedVector() });
                        continue;
                    }

                    if (s.RoundQueue.Count > 0)
                    {
                        var core = s.Cores[s.RoundQueue[0]];
                        var cand = core.Status == CoreStatus.Active ? NextCandidate(core) : null;
                        if (cand is null)
                        {
                            s.RoundQueue.RemoveAt(0);
                            continue;
                        }
                        var vector = s.ConfirmedVector();
                        vector[core.Core] = cand.Value;
                        return NewTrial(s, TrialKind.PerCore, vector, cfg.PerCoreMinutes, core.Core, cand);
                    }

                    var confirmed = s.ConfirmedVector();
                    if (!confirmed.SequenceEqual(s.Validated))
                        return NewTrial(s, TrialKind.Combo, confirmed, cfg.ComboMinutes);

                    // Status vor Rundenbeginn aktualisieren (setzt Converged/FloorReached).
                    foreach (var c in s.Cores.Where(c => c.Status == CoreStatus.Active)) NextCandidate(c);
                    var active = cfg.OrderedCores().Where(i => s.Cores[i].Status == CoreStatus.Active).ToList();
                    if (active.Count == 0)
                    {
                        s.Phase = Phase.FinalValidation;
                        continue;
                    }
                    s.Round++;
                    s.RoundQueue = active;
                    log.Write("round_started", new { round = s.Round, cores = active });
                    continue;
                }

                case Phase.Isolation:
                {
                    var iso = s.Isolation!;
                    if (iso.Suspects.Count == 1)
                    {
                        var culprit = iso.Suspects[0];
                        var failedValue = s.Cores[culprit].Current;
                        SetValidated(s, iso.Base);
                        s.Isolation = null;
                        s.Phase = Phase.Search;
                        RecordFailure(s, culprit, failedValue, iso.Basis, iso.Basis == AttributionBasis.LoadGroup ? "gebundene Lastgruppe" : "Gruppenhalbierung");
                        continue;
                    }
                    var subset = iso.Suspects.Take(iso.Suspects.Count / 2).ToArray();
                    var vector = (int[])iso.Base.Clone();
                    foreach (var i in subset) vector[i] = s.Cores[i].Current;
                    return NewTrial(s, TrialKind.Isolation, vector, cfg.ComboMinutes, subset: subset);
                }

                case Phase.FinalValidation:
                    if (cfg.SkipFinalValidation)
                    {
                        // Die Endprüfung dieses Stands folgt ausserhalb der CO-Suche, dort mit Leerlaufphase und Curve Shaper.
                        s.FinalOffsets = FinalVector(s);
                        s.Phase = Phase.Done;
                        log.Write("search_finished", new { offsets = s.FinalOffsets, finalValidation = "folgt mit Curve Shaper" });
                        continue;
                    }
                    return NewTrial(s, TrialKind.FinalValidation, FinalVector(s), cfg.FinalValidationMinutes);
            }
        }
    }

    public void Apply(TunerState s, TrialSpec t, Observation o)
    {
        var failedBefore = s.Cores.Select(c => c.Failed.ToArray()).ToArray();
        var validatedBefore = (int[])s.Validated.Clone();
        ApplyCore(s, t, o);
        // Für den Bericht festhalten, was dieser Fehler war und was daraus folgte.
        var marked = s.Cores.Where(c => c.Failed.Count > failedBefore[c.Core].Length)
            .Select(c => $"Kern {c.Core}: {string.Join(" ", c.Failed.Except(failedBefore[c.Core]))} gilt als nicht stabil").ToList();
        if (o.IsPass)
        {
            // Eine bestandene Eingrenzung kann den Auslöser eines früheren Fehlers benennen: dort nachtragen.
            if (marked.Count > 0) AppendConsequence(s, $"; nach bestandener Eingrenzung (Test {t.Id}): {string.Join("; ", marked)}");
            return;
        }
        var consequence = s.Phase == Phase.Halted ? $"Lauf angehalten ({s.HaltReason})"
            : marked.Count > 0 ? string.Join("; ", marked)
            : t.Kind == TrialKind.FinalValidation && !s.Validated.SequenceEqual(validatedBefore) ?
                $"kein Kern zuordenbar: Kern {string.Join(", ", s.Cores.Where(c => s.Validated[c.Core] != validatedBefore[c.Core]).Select(c => c.Core))} geht einen Punkt zurück, Endprüfung wird wiederholt"
            : s.Isolation is { } iso ? $"Auslöser wird eingegrenzt unter Kern {string.Join(", ", iso.Suspects)}"
            : o.IsInfrastructure ? "kein Stabilitätsergebnis, Test wird neu angesetzt"
            : "Test wird neu angesetzt oder gegengeprüft";
        s.Failures.Add(new FailureRecord("Phase 1 (CO)", t.Id, TestName(t), o.Kind, t.Vector, null, null, o.SuspectCores, o.Detail, consequence) { NoResult = o.IsInfrastructure });
    }

    /// <summary>
    /// Absturz, bevor das Setzen der Testwerte bestätigt war. Liefert true, wenn er ohne Ergebnis bleibt: Der Stand der Suche
    /// ist dann unverändert und derselbe Test wird neu angesetzt. False heisst, der Absturz zählt jetzt als nicht bestanden.
    /// </summary>
    public bool ApplyUnconfirmedStart(TunerState s, TrialSpec t)
    {
        var start = UnconfirmedStart.Next(s.UnconfirmedStart, $"{t.Kind}|{t.Core}|{t.Candidate}|{string.Join(',', t.Vector)}");
        if (start.Crashes >= UnconfirmedStart.CountsAsFailureAt) { s.UnconfirmedStart = null; return false; }
        s.UnconfirmedStart = start;
        s.SystemCrashes++;
        s.Failures.Add(new FailureRecord("Phase 1 (CO)", t.Id, TestName(t), OutcomeKind.SystemCrash, t.Vector, null, null, null, UnconfirmedStart.Detail, start.Consequence) { NoResult = true });
        log.Write("start_crash_inconclusive", new { trial = t.Id, kind = t.Kind, crashes = start.Crashes, vector = t.Vector });
        return true;
    }

    private static string TestName(TrialSpec t) => t.Kind switch
    {
        TrialKind.Combo => "Rundentest", TrialKind.Isolation => $"Eingrenzung (Kern {string.Join(", ", t.Subset)})",
            TrialKind.FinalValidation => "Endprüfung", TrialKind.PerCore => $"Einzelkern {t.Core}", TrialKind.CounterTest => "Gegentest",
            TrialKind.PreTest => $"Vortest Kern {t.Core}", _ => "Ausgangstest",
        };

    private void ApplyCore(TunerState s, TrialSpec t, Observation o)
    {
        s.TrialsRun++;
        s.ElapsedMinutes += o.ElapsedMinutes;
        log.Write("trial_result", new
        {
            trial = t.Id, kind = t.Kind, core = t.Core, candidate = t.Candidate, outcome = o.Kind,
            elapsedMinutes = Math.Round(o.ElapsedMinutes, 3), wheaApicId = o.WheaApicId, detail = o.Detail,
        });

        if (o.Kind == OutcomeKind.ThermalAbort)
        {
            Halt(s, HaltReason.ThermalLimit, o.Detail);
            return;
        }
        if (o.Kind == OutcomeKind.ToolError)
        {
            if (++s.ToolErrorRetries > cfg.MaxToolErrorRetries && !Pause(s, t, PauseText.Tool(t.Id, s.ToolErrorRetries, o.Detail))) Halt(s, HaltReason.ToolError, o.Detail);
            return; // Test wird unverändert neu angesetzt; kein Stabilitätsergebnis.
        }
        s.ToolErrorRetries = 0;
        if (o.Kind == OutcomeKind.SystemCrash) s.SystemCrashes++;

        if (t.Kind == TrialKind.CounterTest)
        {
            var original = s.TimeoutProbe!.Original!;
            s.TimeoutProbe = null;
            if (o.IsPass)
            {
                // Bestätigte Werte laufen durch, der Kandidat hing zweimal: starkes Indiz gegen den Kandidaten.
                log.Write("timeout_confirmed", new { trial = original.Id, kind = original.Kind, core = original.Core, candidate = original.Candidate });
                ApplyResult(s, original, new Observation(OutcomeKind.Hang, 0, Detail: "Timeout zweimal, Gegentest bestanden"));
            }
            else if (Pause(s, t, PauseText.CounterTest(t.Id, o.Kind))) { }
            else if (o.Kind == OutcomeKind.Hang)
                Halt(s, HaltReason.TimeoutNotAttributable,
                    "Auch der Gegentest mit bestätigten Werten überschreitet das Zeitlimit; Ursache vermutlich nicht der CO-Wert.");
            else
                Halt(s, HaltReason.UnexplainedInstability,
                    $"Gegentest mit bestätigten Werten fehlgeschlagen ({o.Kind}); keine Kernzuordnung möglich.");
        }
        else if (o.Kind == OutcomeKind.Hang)
            ApplyTimeout(s, t);
        else
        {
            s.TimeoutProbe = null;
            ApplyResult(s, t, o);
        }

        if (!cfg.NoCrashLimit && s.Phase is not (Phase.Halted or Phase.Done) && s.SystemCrashes > cfg.MaxSystemCrashes)
            Halt(s, HaltReason.SystemCrashLimit, $"{s.SystemCrashes} Systemabstürze.");
    }

    /// <summary>
    /// Timeout-Regel: Ein Timeout ist mehrdeutig (CO-Wert, Testprogramm oder Betriebssystem).
    /// 1. Timeout: nicht auswertbar, derselbe Test wird einmal wiederholt.
    /// 2. Timeout desselben Tests: Gegentest mit bestätigten Werten. Besteht er, gilt der Kandidat als
    ///    instabil; hängt auch er, stoppt der Lauf. Ein Systemabsturz ist davon nicht betroffen.
    /// </summary>
    private void ApplyTimeout(TunerState s, TrialSpec t)
    {
        var signature = $"{t.Kind}|{t.Core}|{t.Candidate}|{string.Join(',', t.Vector)}";
        if (s.TimeoutProbe?.Signature != signature)
        {
            s.TimeoutProbe = new TimeoutProbe { Signature = signature, Hangs = 1, Original = t };
            log.Write("timeout_inconclusive", new { trial = t.Id, action = "Wiederholung" });
            return;
        }
        s.TimeoutProbe.Hangs++;
        if (t.Kind is TrialKind.Baseline or TrialKind.FinalValidation)
        {
            // Hier gibt es keinen "bestätigteren" Vektor für einen Gegentest.
            s.TimeoutProbe = null;
            if (t.Kind == TrialKind.Baseline)
                Halt(s, HaltReason.TimeoutNotAttributable, "Startvektor überschreitet das Zeitlimit zweimal; er gilt nicht als bestätigt.");
            else if (!Pause(s, t, PauseText.Hang(t.Id, "Endprüfung")))
                Halt(s, HaltReason.FinalValidationFailed, "Endvalidierung überschreitet das Zeitlimit zweimal; keine Empfehlung.");
            return;
        }
        s.TimeoutProbe.CounterTestPending = true;
        log.Write("timeout_inconclusive", new { trial = t.Id, action = "Gegentest mit bestätigten Werten" });
    }

    private void ApplyResult(TunerState s, TrialSpec t, Observation o)
    {
        switch (t.Kind)
        {
            case TrialKind.Baseline:
                if (o.IsPass)
                {
                    foreach (var c in s.Cores)
                    {
                        c.Passed.Add(cfg.StartOffsetFor(c.Core));
                        // Der Rückfallwert gilt per Definition als sicher (nicht in diesem Lauf getestet).
                        // Fällt der Startwert später aus, geht die Suche von dort aus weiter.
                        c.Passed.Add(cfg.ReferenceOffset);
                    }
                    s.Phase = Phase.Search;
                }
                else Halt(s, HaltReason.BaselineUnstable, cfg.StartsAtReference
                    ? "Referenzvektor instabil; Ursache liegt nicht im Curve Optimizer."
                    : $"Startwert {cfg.DescribeStart()} hat den Baseline-Test nicht bestanden und gilt nicht als bestätigt.");
                break;

            case TrialKind.PerCore:
                ApplyPerCore(s, t, o);
                break;

            case TrialKind.PreTest:
            {
                var core = t.Core!.Value;
                if (o.IsPass)
                {
                    if (!s.PrePassed.Contains(core)) s.PrePassed.Add(core);
                    log.Write("pretest_passed", new { core, value = t.Candidate });
                }
                else RecordFailure(s, core, t.Candidate!.Value, AttributionBasis.SingleVariable, "Vortest");
                break;
            }

            case TrialKind.Combo:
                if (o.IsPass)
                {
                    SetValidated(s, (int[])t.Vector.Clone());
                    log.Write("combo_validated", new { vector = t.Vector, performanceMHz = o.PerformanceMHz });
                    if (cfg.Mode == SearchMode.Descent) TrackPerformance(s, o);
                }
                else if (DirectWheaCore(o) is { } direct)
                    RecordFailure(s, direct, t.Vector[direct], AttributionBasis.WheaApic, "Kombinationstest");
                else
                {
                    var suspects = cfg.OrderedCores().Where(i => t.Vector[i] != s.Validated[i]).ToList();
                    if (suspects.Count == 0)
                    {
                        Halt(s, HaltReason.UnexplainedInstability,
                            "Bereits bestätigter Vektor schlägt fehl; keine Kernzuordnung möglich.");
                        break;
                    }
                    var narrowed = Narrow(suspects, o);
                    s.Isolation = new IsolationState
                    {
                        Base = (int[])s.Validated.Clone(), Suspects = narrowed,
                        Basis = narrowed.Count == 1 && suspects.Count > 1 ? AttributionBasis.LoadGroup : AttributionBasis.Isolation,
                    };
                    s.Phase = Phase.Isolation;
                    log.Write("isolation_started", new { suspects = narrowed, changed = suspects, loadGroup = o.SuspectCores });
                }
                break;

            case TrialKind.Isolation:
            {
                var iso = s.Isolation!;
                if (o.IsPass)
                {
                    iso.Base = (int[])t.Vector.Clone();
                    iso.Suspects = iso.Suspects.Except(t.Subset).ToList();
                }
                else if (DirectWheaCore(o) is { } direct)
                {
                    SetValidated(s, iso.Base);
                    s.Isolation = null;
                    s.Phase = Phase.Search;
                    RecordFailure(s, direct, t.Vector[direct], AttributionBasis.WheaApic, "Eingrenzung");
                }
                else iso.Suspects = Narrow(t.Subset.ToList(), o);
                if (s.Isolation is not null) log.Write("isolation_step", new { suspects = iso.Suspects });
                break;
            }

            case TrialKind.FinalValidation:
                if (o.IsPass)
                {
                    s.FinalOffsets = (int[])t.Vector.Clone();
                    s.Phase = Phase.Done;
                    log.Write("done", new { finalOffsets = s.FinalOffsets });
                }
                else if (cfg.Mode == SearchMode.Descent) RelaxAfterFinal(s, t, o);
                else Halt(s, HaltReason.FinalValidationFailed,
                    "Endvektor inklusive Reserve hat die Validierung nicht bestanden; keine Empfehlung.");
                break;
        }
    }

    private void ApplyPerCore(TunerState s, TrialSpec t, Observation o)
    {
        var core = s.Cores[t.Core!.Value];
        var cand = t.Candidate!.Value;
        if (o.IsPass)
        {
            core.Passed.Add(cand);
            core.Current = cand;
            core.InconclusiveRetries = 0;
            s.RoundQueue.Remove(core.Core);
            log.Write("candidate_passed", new { core = core.Core, value = cand });
            return;
        }

        var direct = DirectWheaCore(o);
        if (direct is { } other && other != core.Core)
        {
            // Nachgewiesene Zuordnung zeigt auf einen anderen Kern: dessen bestätigter Wert ist widerlegt.
            // Über den Kandidaten sagt dieser Test nichts aus.
            RecordFailure(s, other, t.Vector[other], AttributionBasis.WheaApic, $"während Test von Kern {core.Core}");
            if (++core.InconclusiveRetries > cfg.MaxInconclusiveRetriesPerCore && core.Status == CoreStatus.Active)
            {
                core.Status = CoreStatus.Parked;
                core.StatusReason = "Wiederholt widersprüchliche Fehlerzuordnung";
                s.RoundQueue.Remove(core.Core);
                log.Write("core_parked", new { core = core.Core, reason = core.StatusReason });
            }
            return;
        }

        s.RoundQueue.Remove(core.Core);
        RecordFailure(s, core.Core, cand,
            direct == core.Core ? AttributionBasis.WheaApic : AttributionBasis.SingleVariable, o.Kind.ToString());
    }

    /// <summary>
    /// Bestätigten Vektor übernehmen. Im Abstieg ist ein bestandener Kombinationstest der einzige Nachweis
    /// für einen Wert, deshalb werden die Werte hier als bestanden vermerkt.
    /// </summary>
    private void SetValidated(TunerState s, int[] vector)
    {
        s.Validated = vector;
        if (cfg.Mode != SearchMode.Descent) return;
        foreach (var c in s.Cores)
            if (c.FailBound is not { } fb || vector[c.Core] > fb) c.Passed.Add(vector[c.Core]);
    }

    /// <summary>
    /// Leistung der Runde festhalten und je Kern prüfen, ob weiteres Absenken noch etwas bringt. Massgeblich ist
    /// der Takt des Kerns bei geringer Last; der Volllastwert steht nur im Bericht, weil er an der Leistungsgrenze
    /// kaum auf einzelne CO-Werte reagiert. Verglichen wird die beste der letzten Runden mit der besten davor,
    /// damit eine einzelne schwächere Messung den Abstieg nicht beendet. Ein Kern ohne Messwert sinkt weiter.
    /// </summary>
    private void TrackPerformance(TunerState s, Observation o)
    {
        if (o.PerformanceMHz is { } mhz) s.RoundPerformance.Add(Math.Round(mhz, 1));
        if (o.CoreLightMHz is not { } light) return;
        var stopped = new List<object>();
        foreach (var c in s.Cores)
        {
            if (c.Core >= light.Length || light[c.Core] is not { } clock) continue;
            c.LightClock.Add(Math.Round(clock, 1));
            var n = c.LightClock.Count;
            if (cfg.NoGainStop || cfg.MinGainMHz <= 0 || n <= cfg.GainWindow || c.Status != CoreStatus.Active || c.Current != s.Validated[c.Core]) continue;
            var recent = c.LightClock.Skip(n - cfg.GainWindow).Max();
            var before = c.LightClock.Take(n - cfg.GainWindow).Max();
            if (recent - before >= cfg.MinGainMHz) continue;
            c.Status = CoreStatus.Converged;
            c.StatusReason = NoGainReason;
            stopped.Add(new { core = c.Core, value = c.Current, recentBestMHz = recent, earlierBestMHz = before });
        }
        if (stopped.Count == 0) return;
        s.StoppedForNoGain = true;
        log.Write("descent_stopped_no_gain", new { cores = stopped, minGainMHz = cfg.MinGainMHz, window = cfg.GainWindow });
    }

    /// <summary>
    /// Verdächtige eingrenzen: War der fehlgeschlagene Lastprozess an Kerne gebunden und meldet er einen
    /// Rechenfehler, kommen nur diese Kerne in Frage. Enthält die Gruppe keinen veränderten Kern, bleibt es bei allen.
    /// </summary>
    private static List<int> Narrow(List<int> suspects, Observation o)
    {
        if (o.Kind != OutcomeKind.ComputeError || o.SuspectCores is not { Length: > 0 } group) return suspects;
        var narrowed = suspects.Where(group.Contains).ToList();
        return narrowed.Count > 0 ? narrowed : suspects;
    }

    /// <summary>
    /// Abstieg, Endprüfung nicht bestanden: Ist der Fehler einem Kern zuzuordnen, geht nur dieser einen Punkt
    /// zurück. Sonst gehen alle in Frage kommenden Kerne einen Punkt zurück (die gebundene Lastgruppe, ohne Eingrenzung alle abgesenkten). Danach wird die Endprüfung wiederholt.
    /// </summary>
    private void RelaxAfterFinal(TunerState s, TrialSpec t, Observation o)
    {
        if (++s.FinalRelaxations > cfg.MaxFinalRelaxations && !cfg.NoFinalRelaxationLimit)
        {
            Halt(s, HaltReason.FinalValidationFailed, $"Endprüfung auch nach {cfg.MaxFinalRelaxations} Rücknahmen nicht bestanden; keine Empfehlung.");
            return;
        }
        var lowered = cfg.OrderedCores().Where(i => t.Vector[i] < cfg.ReferenceOffset).ToList();
        if (lowered.Count == 0)
        {
            Halt(s, HaltReason.ReferenceUnstable, "Endprüfung mit dem Rückfallwert auf allen Kernen nicht bestanden; Ursache liegt nicht im Curve Optimizer.");
            return;
        }
        var group = DirectWheaCore(o) is { } direct ? [direct] : Narrow(lowered, o);
        var basis = group.Count == 1 && DirectWheaCore(o) is not null ? AttributionBasis.WheaApic : AttributionBasis.LoadGroup;
        if (group.Count == 1 && lowered.Contains(group[0]))
        {
            RecordFailure(s, group[0], t.Vector[group[0]], basis, "Endprüfung");
            // Liegt zwischen Fehlerwert und Rückfallstand noch Ungetestetes, geht die Suche für diesen Kern weiter.
            if (s.Phase != Phase.Halted && NextCandidate(s.Cores[group[0]]) is not null) s.Phase = Phase.Search;
            return;
        }
        // Ohne eindeutigen Kern: alle in Frage kommenden Kerne (die gebundene Gruppe, sonst alle abgesenkten).
        var relaxed = group.Where(lowered.Contains).ToList();
        if (relaxed.Count == 0) relaxed = lowered;
        foreach (var i in relaxed)
        {
            var c = s.Cores[i];
            c.Current = Math.Min(c.Current + 1, cfg.ReferenceOffset);
            s.Validated[i] = c.Current;
        }
        log.Write("final_relaxed", new { cores = relaxed, vector = s.ConfirmedVector(), reason = o.Kind });
    }

    /// <summary>
    /// Werte, die zwischen zwei Tests aktiv sind. Im Abstieg ist das immer der bestätigte Stand, damit der
    /// Rechner nie mit ungeprüften Werten im Leerlauf steht, ohne dass ein Test als laufend vermerkt ist.
    /// </summary>
    public int[] RestVector(TunerState s) => cfg.Mode != SearchMode.Descent
        ? s.ConfirmedVector()
        : (int[])(s.Isolation?.Base ?? s.Validated).Clone();

    /// <summary>Kern aus einem WHEA-Ereignis, aber nur bei nachgewiesener APIC-Zuordnung.</summary>
    private int? DirectWheaCore(Observation o) =>
        o.Kind == OutcomeKind.WheaError && cfg.WheaApicMappingVerified && o.WheaApicId is { } apic &&
        cfg.ApicToCore.TryGetValue(apic, out var core) ? core : null;

    private void RecordFailure(TunerState s, int coreIndex, int value, AttributionBasis basis, string? detail)
    {
        var core = s.Cores[coreIndex];
        s.PrePassed.Remove(coreIndex);
        core.Failed.Add(value);
        core.Failures++;
        var best = core.BestValidPass;
        log.Write("candidate_failed", new { core = coreIndex, value, basis, detail, fallback = best });
        if (best is null)
        {
            core.Current = cfg.ReferenceOffset;
            Halt(s, HaltReason.ReferenceUnstable, $"Kern {coreIndex}: Referenzwert {value} ist fehlgeschlagen.");
            return;
        }
        core.Current = best.Value;
        // Annahme A1 (Monotonie): ein Schritt Richtung 0 verschlechtert die Stabilität nicht.
        if (s.Validated[coreIndex] < best.Value) s.Validated[coreIndex] = best.Value;

        if (core.Status == CoreStatus.Parked) return;
        if (core.Failures >= cfg.MaxFailuresPerCore)
        {
            core.Status = CoreStatus.Parked;
            core.StatusReason = "Maximale Fehleranzahl erreicht";
            s.RoundQueue.Remove(coreIndex);
            log.Write("core_parked", new { core = coreIndex, reason = core.StatusReason });
        }
        else core.Status = CoreStatus.Active; // Fehlergrenze hat sich verschoben; neu bewerten.
    }

    /// <summary>Nächster Kandidat oder null; setzt dabei Converged bzw. FloorReached.</summary>
    public int? NextCandidate(CoreState core)
    {
        var best = core.Current;
        if (core.FailBound is not { } fb)
        {
            if (best <= cfg.FloorOffset)
            {
                core.Status = CoreStatus.FloorReached;
                core.StatusReason = "Untergrenze ohne Fehler erreicht";
                return null;
            }
            return Math.Max(best - cfg.CoarseStep, cfg.FloorOffset);
        }

        int lo = Math.Max(fb + 1, cfg.FloorOffset), hi = best - 1; // lo ist der negativere Rand
        if (lo > hi || cfg.FineStrategy == FineStrategy.CoarseOnly)
        {
            core.Status = CoreStatus.Converged;
            core.StatusReason = null;
            return null;
        }
        return cfg.FineStrategy switch
        {
            FineStrategy.TowardZeroFromFailure => lo,
            FineStrategy.FromLastPass => hi,
            FineStrategy.Bisect => (int)Math.Floor((lo + hi) / 2.0),
            _ => throw new InvalidOperationException("Unbekannte FineStrategy"),
        };
    }

    /// <summary>Endvektor: bestätigter Wert plus Reserve Richtung 0, höchstens der Referenzwert.</summary>
    /// <summary>
    /// Der beste Stand, der als Ganzes einen Test bestanden hat: während einer Eingrenzung deren Ausgangsvektor (er enthält
    /// die schon entlasteten Kerne mit dem tieferen Wert und hat so einen Test bestanden), sonst der bestätigte Vektor.
    /// Liest nur.
    /// </summary>
    public const string NoGainReason = "kein Taktgewinn mehr";

    /// <summary>
    /// Nimmt Kerne wieder in die Suche, die ein früherer Programmstand nur wegen fehlenden Taktgewinns als fertig vermerkt hat.
    /// Kerne, deren Grenze durch Fehler feststeht, bleiben fertig. Gilt nur, solange das CO-Ergebnis noch nicht feststeht
    /// (nicht nach bestandener Endprüfung, nicht nach vorzeitigem Abschluss, nicht mitten in einem Test).
    /// </summary>
    public bool ReopenNoGainCores(TunerState s)
    {
        if (!cfg.NoGainStop || s.InFlight is not null || s.EarlyFinishNote is not null || s.BudgetExhausted) return false;
        if (s.Phase is not (Phase.Search or Phase.Isolation or Phase.FinalValidation)) return false;
        var reopened = s.Cores.Where(c => c.Status == CoreStatus.Converged && c.StatusReason == NoGainReason).ToList();
        if (reopened.Count == 0) return false;
        foreach (var c in reopened) { c.Status = CoreStatus.Active; c.StatusReason = null; }
        s.StoppedForNoGain = false;
        if (s.Phase == Phase.FinalValidation) s.Phase = Phase.Search;
        log.Write("no_gain_reopened", new { cores = reopened.Select(c => c.Core).ToArray() });
        return true;
    }

    public static int[] BestPassedVector(TunerState s) => (int[])(s.Isolation?.Base ?? s.Validated).Clone();

    /// <summary>
    /// Schliesst die Suche auf Wunsch vorzeitig ab: Der beste bestandene Stand wird übernommen, offene Kandidaten und eine
    /// laufende Eingrenzung entfallen, danach folgt die Endprüfung wie im normalen Ablauf. Nur während der Suche möglich.
    /// </summary>
    public bool FinishEarly(TunerState s)
    {
        if (s.Phase is not (Phase.Search or Phase.Isolation) || s.InFlight is not null) return false;
        var keep = BestPassedVector(s);
        var dropped = s.Cores.Where(c => c.Current != keep[c.Core]).Select(c => $"Kern {c.Core}: {c.Current} ungeprüft verworfen").ToList();
        SetValidated(s, keep);
        foreach (var c in s.Cores)
        {
            c.Current = keep[c.Core];
            if (c.Status != CoreStatus.Active) continue;
            c.Status = CoreStatus.Parked;
            c.StatusReason = "Suche vorzeitig abgeschlossen";
        }
        s.Isolation = null;
        s.TimeoutProbe = null;
        s.RoundQueue.Clear();
        s.PrePassed.Clear();
        s.Phase = Phase.FinalValidation;
        s.EarlyFinishNote = $"Suche auf Wunsch vorzeitig abgeschlossen nach {s.TrialsRun} Tests. Übernommen wurde der beste Stand, der als Ganzes einen Test bestanden hat: [{string.Join(" ", keep)}]."
            + (dropped.Count > 0 ? " Nicht fertig geprüft: " + string.Join("; ", dropped) + "." : "");
        log.Write("finished_early", new { vector = keep, trials = s.TrialsRun, dropped });
        return true;
    }

    public int[] FinalVector(TunerState s) =>
        s.Cores.Select(c => Math.Min(c.Current + cfg.SafetyMargin, cfg.ReferenceOffset)).ToArray();

    /// <summary>Unterbricht den Lauf fortsetzbar, ohne einen Wert zu ändern; der Test wird beim Fortsetzen neu angesetzt. False = Regel nicht aktiv.</summary>
    private bool Pause(TunerState s, TrialSpec t, string detail)
    {
        if (!cfg.PauseWhenUnclear) return false;
        s.PausedDetail = detail;
        s.ToolErrorRetries = 0;
        log.Write("paused", new { trial = t.Id, detail });
        return true;
    }

    private void Halt(TunerState s, HaltReason reason, string? detail)
    {
        s.Phase = Phase.Halted;
        s.HaltReason = reason;
        s.HaltDetail = detail;
        s.Isolation = null;
        s.TimeoutProbe = null;
        s.RoundQueue.Clear();
        log.Write("halted", new { reason, detail });
    }

    private TrialSpec NewTrial(TunerState s, TrialKind kind, int[] vector, double minutes,
        int? core = null, int? candidate = null, int[]? subset = null) => new()
    {
        Id = s.NextTrialId, Kind = kind, Core = core, Candidate = candidate,
        Vector = vector, Minutes = minutes, Subset = subset ?? [],
    };
}
