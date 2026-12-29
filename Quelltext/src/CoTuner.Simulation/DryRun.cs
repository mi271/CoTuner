using CoTuner.Core;

namespace CoTuner.Simulation;

public sealed record DryRunResult(TunerState State, string LogHash, IReadOnlyList<string> LogLines, SimWorld World);

/// <summary>
/// Vollständiger Dry-Run inklusive simulierter Abstürze. Nach jedem simulierten Absturz wird die Welt
/// "neu gestartet" und ein NEUER Runner aus dem Checkpoint fortgesetzt, so wie es real nach einem Neustart wäre.
/// Im realen Betrieb erfordert dieses Fortsetzen einen ausdrücklichen Start durch den Benutzer; hier geschieht es automatisch,
/// weil keine Hardware beteiligt ist.
/// </summary>
public static class DryRun
{
    public static DryRunResult Execute(TunerConfig cfg, Scenario scenario, ulong seed,
        ICheckpointStore? store = null, string? logPath = null, SimWorld? world = null)
    {
        if (scenario.CoreCount != cfg.CoreCount)
            throw new TunerStartException($"Szenario hat {scenario.CoreCount} Kerne, Konfiguration {cfg.CoreCount}.");
        world ??= new SimWorld(scenario, seed);
        store ??= new InMemoryCheckpointStore();
        using var log = new JsonlEventLog(world, logPath);
        var resume = false;
        for (var attempt = 0; attempt <= cfg.MaxSystemCrashes + 2; attempt++)
        {
            try
            {
                var state = new TunerRunner(cfg, world, world, store, log, world).Run(resume);
                return new DryRunResult(state, log.HashHex(), log.Lines, world);
            }
            catch (SimulatedSystemCrashException ex)
            {
                world.Reboot();
                log.Write("sim_system_crash", new { trial = ex.TrialId, note = "Simulation: Prozess beendet, Neustart, Resume" });
                resume = true;
            }
        }
        throw new InvalidOperationException("Absturzgrenze der Simulation überschritten; Logikfehler.");
    }
}
