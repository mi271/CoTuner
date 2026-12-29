namespace CoTuner.Core;

/// <summary>
/// Einziger Weg zu den CO-Werten. In dieser Entwicklungsphase existiert ausschliesslich eine simulierte
/// Implementierung; es gibt im gesamten Quelltext keinen Prozessstart und keinen Hardwarezugriff.
/// </summary>
public interface ISmuPort
{
    int[] ReadOffsets();
    void WriteOffsets(IReadOnlyList<int> offsets);
}

public interface IStressPort
{
    /// <summary>Führt den Test aus und liefert das klassifizierte Ergebnis.</summary>
    Observation Run(TrialSpec trial);
}

public interface IClock
{
    /// <summary>Minuten seit Beginn des Laufs (im Dry-Run virtuelle Zeit).</summary>
    double NowMinutes { get; }
}

public interface IEventLog
{
    void Write(string type, object data);
}

public interface ICheckpointStore
{
    TunerState? Load();
    void Save(TunerState state);
}

public sealed class NullEventLog : IEventLog
{
    public void Write(string type, object data) { }
}

/// <summary>Letzte Prüfung vor jedem Schreibzugriff, unabhängig von der Entscheidungslogik.</summary>
public static class OffsetGuard
{
    public static void Check(IReadOnlyList<int> vector, TunerConfig cfg)
    {
        if (vector.Count != cfg.CoreCount)
            throw new GuardViolationException($"Vektor hat {vector.Count} statt {cfg.CoreCount} Werte.");
        for (var i = 0; i < vector.Count; i++)
        {
            var v = vector[i];
            if (v < cfg.FloorOffset || v < TunerConfig.AbsoluteMinOffset || v > cfg.ReferenceOffset)
                throw new GuardViolationException(
                    $"Kern {i}: Wert {v} liegt ausserhalb [{cfg.FloorOffset}, {cfg.ReferenceOffset}].");
        }
    }
}

public sealed class GuardViolationException(string message) : Exception(message);

public sealed class TunerStartException(string message) : Exception(message);

/// <summary>
/// Nur für Tests und Simulation: steht für das Ende des gesamten Prozesses (Systemabsturz, Stromverlust).
/// Der Runner fängt diese Ausnahme bewusst nicht, weil in der Realität an dieser Stelle nichts mehr läuft.
/// </summary>
public abstract class ProcessDeathSimulation(string message) : Exception(message);
