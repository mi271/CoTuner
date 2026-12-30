using System.Text.Json;
using CoTuner.Core;
using CoTuner.Simulation;

namespace CoTuner.Tests;

/// <summary>Skriptbare Testumgebung: Das Testergebnis wird je Test von einer Funktion bestimmt.</summary>
public sealed class Harness : ISmuPort, IStressPort, IClock
{
    public Func<TrialSpec, Observation> Decide { get; set; } = t => new Observation(OutcomeKind.Pass, t.Minutes);
    public int[] Offsets { get; private set; }
    public int BootOffset { get; }
    private readonly int[]? _bootOffsets;
    public List<TrialSpec> Trials { get; } = [];
    public List<int[]> Writes { get; } = [];
    public int? CorruptWriteNumber { get; set; }
    /// <summary>Absturz beim Setzen, bevor es bestätigt ist.</summary>
    public Func<int[], bool>? CrashOnWrite { get; set; }
    public double NowMinutes { get; private set; }
    public InMemoryCheckpointStore Store { get; } = new();
    public JsonlEventLog Log { get; }

    public Harness(int cores = 4, int bootOffset = 0, int[]? bootOffsets = null)
    {
        BootOffset = bootOffset;
        _bootOffsets = bootOffsets;
        Offsets = Boot(cores);
        Log = new JsonlEventLog(this);
    }

    public int[] ReadOffsets() => (int[])Offsets.Clone();

    public void WriteOffsets(IReadOnlyList<int> offsets)
    {
        Writes.Add(offsets.ToArray());
        if (CrashOnWrite?.Invoke(offsets.ToArray()) == true) throw new SimulatedSystemCrashException(0);
        Offsets = offsets.ToArray();
        if (CorruptWriteNumber == Writes.Count) Offsets[0] -= 1;
    }

    public Observation Run(TrialSpec trial)
    {
        Assert.Equal(trial.Vector, Offsets); // der Test läuft nur mit bestätigtem Readback
        Trials.Add(trial);
        var o = Decide(trial);
        NowMinutes += o.ElapsedMinutes;
        if (o.Kind == OutcomeKind.SystemCrash) throw new SimulatedSystemCrashException(trial.Id);
        return o;
    }

    public void Reboot() => Offsets = Boot(Offsets.Length);

    private int[] Boot(int cores) => _bootOffsets is not null ? (int[])_bootOffsets.Clone() : Enumerable.Repeat(BootOffset, cores).ToArray();

    /// <summary>Läuft bis zum Ende; simulierte Abstürze werden wie ein Neustart mit Resume behandelt.</summary>
    public TunerState RunToEnd(TunerConfig cfg)
    {
        var resume = false;
        for (var i = 0; i < 100; i++)
        {
            try
            {
                return new TunerRunner(cfg, this, this, Store, Log, this).Run(resume);
            }
            catch (SimulatedSystemCrashException)
            {
                Reboot();
                resume = true;
            }
        }
        throw new InvalidOperationException("Zu viele simulierte Abstürze.");
    }

    public IEnumerable<int> CandidatesOf(int core) =>
        Trials.Where(t => t.Kind == TrialKind.PerCore && t.Core == core).Select(t => t.Candidate!.Value);

    public IEnumerable<JsonElement> Events(string type) =>
        Log.Lines.Select(l => JsonDocument.Parse(l).RootElement)
            .Where(e => e.GetProperty("type").GetString() == type)
            .Select(e => e.GetProperty("data"));

    public static Observation Pass(TrialSpec t) => new(OutcomeKind.Pass, t.Minutes);
    public static Observation Fail(OutcomeKind kind = OutcomeKind.ComputeError, int? apic = null) => new(kind, 1, apic);

    public static TunerConfig Config(int cores = 4) => new()
    {
        CoreCount = cores, BaselineMinutes = 10, PerCoreMinutes = 10, ComboMinutes = 10, FinalValidationMinutes = 20,
    };

    /// <summary>Harte Grenze je Kern: PerCore prüft nur den Testkern, alle anderen Tests jeden Kern.</summary>
    public static Func<TrialSpec, Observation> Thresholds(int[] single, int[]? combo = null) => t =>
    {
        if (t.Kind == TrialKind.PerCore)
            return t.Candidate < single[t.Core!.Value] ? Fail() : Pass(t);
        var limits = combo ?? single;
        return t.Vector.Where((v, i) => v < Math.Max(limits[i], single[i])).Any() ? Fail() : Pass(t);
    };
}
