namespace CoTuner.Core;

/// <summary>
/// Ablaufsteuerung: Checkpoint schreiben, Vektor setzen, zurücklesen, testen, Ergebnis verarbeiten.
/// Reihenfolge je Test:
///   1. Test als "in Arbeit" im Checkpoint vermerken (atomar), ERST DANACH schreiben.
///   2. Vektor prüfen (OffsetGuard), setzen, zurücklesen; bei Abweichung sofort anhalten.
///   3. Test ausführen.
///   4. Ergebnis in den Zustand übernehmen, bestätigten Vektor setzen und zurücklesen, Checkpoint schreiben.
/// Stirbt der Prozess zwischen 1 und 4, steht der Test beim nächsten Start noch als "in Arbeit" im
/// Checkpoint und wird als fehlgeschlagen gewertet, nie erneut angewendet. Ausnahme: War das Setzen der Werte noch nicht
/// bestätigt, hat der Test nicht begonnen und wird wiederholt (<see cref="UnconfirmedStart"/>).
/// </summary>
public sealed class TunerRunner(
    TunerConfig cfg, ISmuPort smu, IStressPort stress, ICheckpointStore store, IEventLog log, IClock clock, Func<int, string?>? interruptedPart = null,
    Func<int, bool?>? writeConfirmed = null)
{
    private readonly Optimizer _optimizer = new(cfg, log);

    public TunerState Run(bool resume, bool finishEarly = false)
    {
        var errors = cfg.Validate();
        if (errors.Count > 0) throw new TunerStartException("Ungültige Konfiguration: " + string.Join(" ", errors));

        var state = store.Load();
        if (state is null)
        {
            if (resume) throw new TunerStartException("Resume angefordert, aber kein Checkpoint vorhanden.");
            state = Start();
        }
        else
        {
            if (!resume)
                throw new TunerStartException("Checkpoint vorhanden. Fortsetzen nur mit ausdrücklichem Resume.");
            if (state.ConfigHash != cfg.Hash())
                throw new TunerStartException("Konfiguration weicht vom Checkpoint ab; Resume abgelehnt.");
            Recover(state);
            // Vorzeitiges Abschliessen auf Wunsch: erst nachdem ein unterbrochener Test als nicht bestanden verbucht ist.
            if (finishEarly && _optimizer.FinishEarly(state)) store.Save(state);
            else if (_optimizer.ReopenNoGainCores(state)) store.Save(state);
        }

        while (state.PausedDetail is null && state.Phase is not (Phase.Done or Phase.Halted))
        {
            var trial = _optimizer.Next(state);
            if (trial is null) break;
            trial = trial with { StartedAtMinutes = clock.NowMinutes };

            state.InFlight = trial;
            state.InFlightWritten = false;
            state.NextTrialId = trial.Id + 1;
            store.Save(state);
            log.Write("trial_started", new
            {
                trial = trial.Id, kind = trial.Kind, core = trial.Core, candidate = trial.Candidate,
                vector = trial.Vector, minutes = trial.Minutes, subset = trial.Subset,
            });

            if (!WriteAndVerify(state, trial.Vector, "trial")) break;
            // Ab hier zählt ein Absturz für die Testwerte.
            state.InFlightWritten = true;
            state.UnconfirmedStart = null;
            store.Save(state);

            Observation observation;
            try
            {
                observation = stress.Run(trial);
            }
            catch (Exception ex) when (ex is not ProcessDeathSimulation)
            {
                // Ein Fehler im Tool oder Testadapter darf den Lauf nie unkontrolliert beenden und sagt
                // nichts über den Kandidaten aus: anhalten, bestätigten Stand sichern, Referenz wiederherstellen.
                state.InFlight = null;
                if (cfg.PauseWhenUnclear)
                {
                    state.PausedDetail = PauseText.Error(trial.Id, ex);
                    log.Write("paused", new { trial = trial.Id, detail = state.PausedDetail });
                    store.Save(state);
                    break;
                }
                state.Phase = Phase.Halted;
                state.HaltReason = HaltReason.InternalError;
                state.HaltDetail = $"{ex.GetType().Name}: {ex.Message}";
                state.Isolation = null;
                state.RoundQueue.Clear();
                log.Write("halted", new { reason = state.HaltReason, detail = state.HaltDetail, trial = trial.Id });
                store.Save(state);
                break;
            }

            if (observation.Kind == OutcomeKind.ThermalAbort)
            {
                // Temperaturgrenze oder Abbruch durch den Benutzer: kein Stabilitätsergebnis und kein Fehler des Kandidaten.
                // Der Stand der Suche bleibt unverändert; beim Fortsetzen wird derselbe Test neu angesetzt.
                state.InFlight = null;
                state.PausedDetail = $"Test {trial.Id}: {observation.Detail}";
                log.Write("paused", new { trial = trial.Id, detail = observation.Detail });
                store.Save(state);
                break;
            }
            _optimizer.Apply(state, trial, observation);
            state.InFlight = null;
            if (state.Phase is not Phase.Halted && !WriteAndVerify(state, _optimizer.RestVector(state), "confirmed")) break;
            store.Save(state);
        }

        Finish(state);
        return state;
    }

    private TunerState Start()
    {
        var state = TunerState.Create(cfg);
        log.Write("run_started", new { configHash = state.ConfigHash, config = cfg });
        var actual = smu.ReadOffsets();
        // Im Abstieg setzt das Programm die Startwerte selbst; erwartet wird deshalb der Rückfallwert.
        var expected = cfg.Mode == SearchMode.Descent ? cfg.ReferenceVector() : cfg.StartVector();
        log.Write("preflight", new { offsets = actual, expected });
        if (!actual.SequenceEqual(expected))
        {
            // Read-only Preflight: der Ist-Zustand wird nicht "korrigiert".
            state.Phase = Phase.Halted;
            state.HaltReason = HaltReason.PreflightMismatch;
            state.HaltDetail = cfg.Mode == SearchMode.Descent
                ? "Aktive CO-Werte entsprechen nicht dem Rückfallwert; ein Abstieg beginnt nur von dort."
                : "Aktive CO-Werte entsprechen nicht dem konfigurierten Startwert.";
            log.Write("halted", new { reason = state.HaltReason, detail = state.HaltDetail });
        }
        store.Save(state);
        return state;
    }

    private void Recover(TunerState state)
    {
        log.Write("resumed", new { phase = state.Phase, inFlight = state.InFlight?.Id, offsetsFound = smu.ReadOffsets() });
        state.PausedDetail = null;
        if (state.InFlight is not { } trial) return;
        var elapsed = Math.Max(0, clock.NowMinutes - trial.StartedAtMinutes);
        var part = interruptedPart?.Invoke(trial.Id);
        // Stände älterer Versionen kennen den Vermerk nicht: dann entscheidet das Ereignisprotokoll des Laufs.
        var written = part is not null || (state.InFlightWritten ?? writeConfirmed?.Invoke(trial.Id) ?? true);
        if (!written && _optimizer.ApplyUnconfirmedStart(state, trial))
        {
            state.InFlight = null;
            store.Save(state);
            return;
        }
        _optimizer.Apply(state, trial,
            new Observation(OutcomeKind.SystemCrash, elapsed, Detail: written ? (part is null ? "" : $"Testteil {part}: ") + "Test war beim Start noch als laufend vermerkt"
                : $"{UnconfirmedStart.Detail}, {UnconfirmedStart.CountsAsFailureAt} mal in Folge mit denselben Werten") { Part = part });
        state.InFlight = null;
        store.Save(state);
    }

    private bool WriteAndVerify(TunerState state, int[] vector, string purpose)
    {
        OffsetGuard.Check(vector, cfg);
        smu.WriteOffsets(vector);
        var readback = smu.ReadOffsets();
        var ok = readback.SequenceEqual(vector);
        log.Write("smu_write", new { purpose, vector, readback, ok });
        if (ok) return true;

        state.InFlight = null;
        state.Phase = Phase.Halted;
        state.HaltReason = HaltReason.ReadbackMismatch;
        state.HaltDetail = $"Readback weicht ab ({purpose}).";
        state.Isolation = null;
        state.RoundQueue.Clear();
        log.Write("halted", new { reason = state.HaltReason, detail = state.HaltDetail });
        store.Save(state);
        return false;
    }

    /// <summary>Rückkehr zum Referenzvektor mit Readback. Das Suchergebnis wird nur berichtet, nie aktiv gelassen.</summary>
    private void Finish(TunerState state)
    {
        if (state.HaltReason != HaltReason.PreflightMismatch)
        {
            var safe = cfg.ReferenceVector();
            smu.WriteOffsets(safe);
            var readback = smu.ReadOffsets();
            var ok = readback.SequenceEqual(safe);
            log.Write("safe_restore", new { vector = safe, readback, ok });
            if (!ok)
                log.Write("manual_recovery_required", new
                {
                    hint = "CO-Werte konnten nicht bestätigt zurückgesetzt werden. Laut Dokumentation verfallen per SMU gesetzte Werte beim Neustart; das ist im Einzelfall zu prüfen.",
                });
        }
        store.Save(state);
        log.Write("run_finished", new
        {
            phase = state.Phase, haltReason = state.HaltReason, trials = state.TrialsRun,
            elapsedMinutes = Math.Round(state.ElapsedMinutes, 3), systemCrashes = state.SystemCrashes,
        });
    }
}
