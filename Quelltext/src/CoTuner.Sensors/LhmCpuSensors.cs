using System.Runtime.Versioning;
using CoTuner.Core;
using LibreHardwareMonitor.Hardware;
using SensorValue = CoTuner.Core.SensorValue;

namespace CoTuner.Sensors;

/// <summary>
/// CPU-Sensoren über LibreHardwareMonitorLib 0.9.6 und den installierten Treiber PawnIO. Aktiviert ist
/// ausschliesslich die CPU; Mainboard, Grafikkarte, Speicher, Laufwerke, Netzwerk und Steuerungen bleiben aus.
///
/// Am Quelltext der Bibliothek geprüft (Commit 3d331e33): Der CPU-Pfad für Zen liest MSR und SMN-Register
/// und fragt beim Öffnen die SMU nach Version und Tabellenlage. Schreibende Aufrufe enthält er nicht.
/// Diese Klasse lässt sich nur unter Windows mit installiertem PawnIO ausführen; die Testsuite deckt sie nicht ab.
///
/// Die Bibliothek spricht wie ryzen-smu-cli die SMU an. Deshalb gilt: Während die SMU-CLI läuft, darf
/// Read() nicht aufgerufen werden. Der Aufrufer stellt das durch die Reihenfolge sicher.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class LhmCpuSensors : ISensorSource
{
    private readonly Computer _computer;
    private readonly List<IHardware> _cpus;

    public LhmCpuSensors()
    {
        if (!LibreHardwareMonitor.PawnIo.PawnIo.IsInstalled)
            throw new SensorUnavailableException("PawnIO ist nicht installiert (kein Eintrag in der Windows-Programmliste gefunden).");
        _computer = new Computer { IsCpuEnabled = true };
        try
        {
            _computer.Open();
            _cpus = _computer.Hardware.Where(h => h.HardwareType == HardwareType.Cpu).ToList();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Close();
            throw new SensorUnavailableException("Sensorbibliothek liess sich nicht öffnen: " + ex.GetType().Name + ": " + ex.Message);
        }
        if (_cpus.Count == 0)
        {
            Close();
            throw new SensorUnavailableException("Sensorbibliothek hat keine CPU gefunden.");
        }
        Description = $"{string.Join(", ", _cpus.Select(c => c.Name))} über LibreHardwareMonitorLib 0.9.6, PawnIO {LibreHardwareMonitor.PawnIo.PawnIo.Version}";
    }

    public string Description { get; } = "";

    public IReadOnlyList<SensorValue> Read()
    {
        var values = new List<SensorValue>();
        foreach (var cpu in _cpus)
        {
            cpu.Update();
            foreach (var s in cpu.Sensors)
                if (s.Value is { } v)
                    values.Add(new SensorValue(s.SensorType.ToString(), s.Name, v));
        }
        return values;
    }

    public void Dispose() => Close();

    private void Close()
    {
        try
        {
            _computer.Close();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Beim Schliessen ist nichts mehr zu retten; der Prozess endet ohnehin.
        }
    }
}
