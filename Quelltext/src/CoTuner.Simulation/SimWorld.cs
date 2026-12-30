using CoTuner.Core;

namespace CoTuner.Simulation;

/// <summary>Kleiner, vollständig spezifizierter Zufallsgenerator (SplitMix64), unabhängig von der .NET-Version.</summary>
public sealed class SplitMix64(ulong seed)
{
    private ulong _state = seed;

    public ulong NextUInt64()
    {
        var z = _state += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    /// <summary>Gleichverteilt in [0, 1).</summary>
    public double NextDouble() => (NextUInt64() >> 11) * (1.0 / (1UL << 53));
}

/// <summary>Verlässt den Runner so, wie ein echter Systemabsturz den Prozess beenden würde: ohne Aufräumen.</summary>
public sealed class SimulatedSystemCrashException(int trialId) : ProcessDeathSimulation($"Simulierter Systemabsturz in Test {trialId}")
{
    public int TrialId { get; } = trialId;
}

/// <summary>
/// Simulierte Welt: CO-Register, Uhr und Testausgang. Sie überlebt einen simulierten Absturz (der Runner
/// nicht) und ist damit die einzige Quelle von Zufall und Zeit im Dry-Run.
/// </summary>
public sealed class SimWorld : ISmuPort, IStressPort, IClock, IPlatformPort
{
    private readonly Scenario _sc;
    private readonly SplitMix64 _rng;
    private int[] _offsets;

    public SimWorld(Scenario scenario, ulong seed)
    {
        var errors = scenario.Validate();
        if (errors.Count > 0) throw new ArgumentException(string.Join(" ", errors));
        _sc = scenario;
        _rng = new SplitMix64(seed);
        _offsets = scenario.BootVector();
        ResetPlatform();
    }

    private int _boostLimit;
    private int[] _shaper = [];
    public int PlatformWrites { get; private set; }
    /// <summary>Jeder je gesetzte Stand von Taktgrenze und Curve Shaper, für Invariantenprüfungen.</summary>
    public List<PlatformSettings> PlatformHistory { get; } = [];

    private PlatformModel Model => _sc.Platform ?? throw new InvalidOperationException("Szenario bildet Curve Shaper und Taktgrenze nicht nach.");

    private void ResetPlatform()
    {
        if (_sc.Platform is not { } m) return;
        _boostLimit = m.StockBoostLimitMHz;
        _shaper = (int[])m.BootShaper.Clone();
    }

    public PlatformSettings Read() => new(Model.StockBoostLimitMHz > 0 ? _boostLimit : 0, (int[])_shaper.Clone());

    public void Write(PlatformSettings settings)
    {
        if (settings.Shaper.Length != Model.Regions) throw new ArgumentException("Falsche Anzahl Bereiche.");
        PlatformWrites++;
        PlatformHistory.Add(settings);
        _boostLimit = settings.BoostLimitMHz;
        _shaper = (int[])settings.Shaper.Clone();
    }

    /// <summary>Wie viele Schritte Kern i jenseits seiner Grenze steht, einschliesslich Curve Shaper und Taktgrenze.</summary>
    private int PlatformBeyond(int i, int threshold)
    {
        var m = Model;
        var beyond = int.MinValue;
        for (var r = 0; r < m.Regions; r++)
            beyond = Math.Max(beyond, threshold - m.RegionSlack[i][r] - (_offsets[i] + _shaper[r] - m.BootShaper[r]));
        var raise = _boostLimit - m.StockBoostLimitMHz;
        if (raise > 0)
        {
            var allowed = m.BoostHeadroomMHz[i] + (_offsets[i] - threshold) * m.HeadroomPerCoPointMHz;
            if (raise > allowed) beyond = Math.Max(beyond, (raise - allowed + 24) / 25);
        }
        return beyond;
    }

    private Observation WithPerformance(Observation o)
    {
        if (_sc.Platform is not { } m) return o;
        var lightRegion = m.LightRegion < 0 ? m.Regions - 1 : m.LightRegion;
        var light = new double?[_sc.CoreCount];
        for (var i = 0; i < light.Length; i++)
            light[i] = Math.Min(_boostLimit, m.LightBaseMHz[i] - (_offsets[i] + _shaper[lightRegion]) * m.LightMHzPerCoPoint);
        var full = m.FullBaseMHz;
        for (var r = 0; r < m.Regions; r++) full -= _shaper[r] * m.FullMHzPerShaperPoint[r];
        return o with { PerformanceMHz = full, CoreLightMHz = light, CoreTopMHz = light };
    }

    public double NowMinutes { get; private set; }
    public int Writes { get; private set; }
    public int Reboots { get; private set; }
    /// <summary>Jeder je gesetzte Vektor, für Invariantenprüfungen.</summary>
    public List<int[]> WriteHistory { get; } = [];
    /// <summary>Fehlerinjektion: Nummer des Schreibzugriffs (ab 1), dessen Wert für Kern 0 nicht übernommen wird.</summary>
    public int? CorruptWriteNumber { get; set; }
    /// <summary>Fehlerinjektion: Der Rechner stürzt beim Setzen ab, bevor es bestätigt ist, wenn diese Bedingung zutrifft (Nummer des Schreibzugriffs, Werte).</summary>
    public Func<int, int[], bool>? CrashOnWrite { get; set; }
    /// <summary>Fehlerinjektion: Ergebnis für eine bestimmte Testnummer erzwingen.</summary>
    public Dictionary<int, Observation> ForcedOutcomes { get; } = new();

    public int[] ReadOffsets() => (int[])_offsets.Clone();

    public void WriteOffsets(IReadOnlyList<int> offsets)
    {
        if (offsets.Count != _offsets.Length) throw new ArgumentException("Falsche Anzahl Offsets.");
        Writes++;
        WriteHistory.Add(offsets.ToArray());
        if (CrashOnWrite?.Invoke(Writes, offsets.ToArray()) == true) throw new SimulatedSystemCrashException(0);
        var next = offsets.ToArray();
        if (CorruptWriteNumber == Writes) next[0] = _offsets[0] == next[0] ? next[0] - 1 : _offsets[0];
        _offsets = next;
    }

    /// <summary>Neustart nach Absturz: per SMU gesetzte Werte sind weg.</summary>
    public void Reboot()
    {
        Reboots++;
        _offsets = _sc.BootVector();
        ResetPlatform();
        NowMinutes += _sc.RebootMinutes;
    }

    public Observation Run(TrialSpec trial)
    {
        if (ForcedOutcomes.Remove(trial.Id, out var forced))
        {
            NowMinutes += forced.ElapsedMinutes;
            if (forced.Kind == OutcomeKind.SystemCrash) throw new SimulatedSystemCrashException(trial.Id);
            return forced;
        }

        // Massgeblich sind die tatsächlich gesetzten Register, nicht der Vektor aus der Testbeschreibung.
        var singleCoreLoad = trial.Core is not null && trial.Kind is TrialKind.PerCore or TrialKind.CounterTest;
        var hazards = new double[_sc.CoreCount];
        double total = 0;
        for (var i = 0; i < hazards.Length; i++)
        {
            if (singleCoreLoad && i != trial.Core) continue; // unbelastete Kerne: kein Fehlermodell
            var threshold = singleCoreLoad ? _sc.SingleThreshold[i] : _sc.EffectiveComboThreshold(i);
            var beyond = _sc.Platform is null || singleCoreLoad ? threshold - _offsets[i] : PlatformBeyond(i, threshold);
            hazards[i] = beyond <= 0
                ? _sc.NoiseHazardPerMinute
                : _sc.HazardPerMinuteAtOneStep * Math.Pow(_sc.HazardGrowth, beyond - 1);
            total += hazards[i];
        }

        var u = _rng.NextDouble();
        var timeToFailure = total > 0 ? -Math.Log(1 - u) / total : double.PositiveInfinity;
        if (timeToFailure >= trial.Minutes)
        {
            NowMinutes += trial.Minutes;
            return WithPerformance(new Observation(OutcomeKind.Pass, trial.Minutes));
        }

        var culprit = Pick(hazards, total);
        var kind = Pick(
            [_sc.WeightComputeError, _sc.WeightWhea, _sc.WeightSystemCrash, _sc.WeightHang],
            _sc.WeightComputeError + _sc.WeightWhea + _sc.WeightSystemCrash + _sc.WeightHang);
        NowMinutes += timeToFailure;
        switch (kind)
        {
            case 0:
                return new Observation(OutcomeKind.ComputeError, timeToFailure, Detail: "simulierter Rechenfehler")
                {
                    // Nur im Modell mit Taktgrenze: Der Fehler tritt bei geringer Last auf, der Lastprozess lief auf einem Kern.
                    SuspectCores = _sc.Platform is not null && _boostLimit > _sc.Platform.StockBoostLimitMHz ? [culprit] : null,
                };
            case 1:
                return new Observation(OutcomeKind.WheaError, timeToFailure, WheaApicId: ApicIdOf(culprit),
                    Detail: "simuliertes WHEA-Ereignis");
            case 2:
                throw new SimulatedSystemCrashException(trial.Id);
            default:
                NowMinutes += _sc.HangDetectionMinutes;
                return new Observation(OutcomeKind.Hang, timeToFailure + _sc.HangDetectionMinutes, Detail: "simulierter Hänger");
        }
    }

    /// <summary>Frei gewählte Zuordnung der Simulation (APIC-ID = 2 x Kern). Keine Aussage über eine echte CPU.</summary>
    public static int ApicIdOf(int core) => core * 2;

    public static Dictionary<int, int> SimulatedApicMap(int coreCount) =>
        Enumerable.Range(0, coreCount).ToDictionary(ApicIdOf, c => c);

    private int Pick(double[] weights, double total)
    {
        var x = _rng.NextDouble() * total;
        for (var i = 0; i < weights.Length; i++)
        {
            if (x < weights[i]) return i;
            x -= weights[i];
        }
        for (var i = weights.Length - 1; i >= 0; i--)
            if (weights[i] > 0) return i;
        return 0;
    }
}
