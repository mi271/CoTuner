using CoTuner.Core;

namespace CoTuner.Simulation;

public sealed record PlatformDryRunResult(PlatformState State, IReadOnlyList<string> LogLines, SimWorld World);

/// <summary>Phasen 2 und 3 vollständig gegen die nachgebildete CPU, einschliesslich Absturz, Neustart und Fortsetzen.</summary>
public static class PlatformDryRun
{
    public static PlatformDryRunResult Execute(PlatformConfig cfg, Scenario scenario, ulong seed, SimWorld? world = null,
        IStateStore<PlatformState>? store = null, string? logPath = null)
    {
        if (scenario.Platform is null) throw new TunerStartException("Das Szenario bildet Curve Shaper und Taktgrenze nicht nach.");
        if (scenario.CoreCount != cfg.StartCo.Length) throw new TunerStartException($"Szenario hat {scenario.CoreCount} Kerne, Vorgabe {cfg.StartCo.Length}.");
        world ??= new SimWorld(scenario, seed);
        store ??= new InMemoryStateStore<PlatformState>();
        using var log = new JsonlEventLog(world, logPath);
        var resume = false;
        for (var attempt = 0; attempt <= cfg.MaxSystemCrashes + 2; attempt++)
        {
            try
            {
                var state = new PlatformRunner(cfg, world, world, world, store, log, world).Run(resume);
                return new PlatformDryRunResult(state, log.Lines, world);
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

    /// <summary>Beispielszenario mit 16 Kernen und fünf Bereichen; alle Zahlen frei erfunden.</summary>
    public static Scenario Example()
    {
        int[] limit = [-27, -24, -30, -26, -25, -29, -24, -28, -22, -25, -23, -27, -21, -24, -26, -23];
        return new Scenario
        {
            Name = "beispiel-phasen-2-3",
            Description = "Frei erfundene CPU mit Curve Shaper und Taktgrenze. Keine Messwerte.",
            SingleThreshold = limit,
            HazardPerMinuteAtOneStep = 0.3, HazardGrowth = 4, WeightComputeError = 0.7, WeightWhea = 0, WeightSystemCrash = 0.2, WeightHang = 0.1,
            Platform = new PlatformModel
            {
                StockBoostLimitMHz = 5700,
                // Jeder Kern hat in genau einem Bereich keine Reserve; dort lag seine Grenze in Phase 1.
                RegionSlack = Enumerable.Range(0, 16).Select(i => new[] { i % 3 == 0 ? 0 : 3, 4 + i % 2, 6, i % 3 == 1 ? 0 : 2, i % 3 == 2 ? 0 : 1 }).ToArray(),
                BoostHeadroomMHz = Enumerable.Range(0, 16).Select(i => i == 5 ? 40 : 60 + 10 * (i % 4)).ToArray(),
                LightBaseMHz = Enumerable.Range(0, 16).Select(i => i < 8 ? 5540.0 + 5 * i : 5590.0 + 5 * (i - 8)).ToArray(),
                FullMHzPerShaperPoint = [0, 6, 9, 2, 0],
            },
        };
    }
}
