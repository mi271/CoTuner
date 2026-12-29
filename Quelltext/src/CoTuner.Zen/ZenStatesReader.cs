using CoTuner.Core;
using ZenStates.Core.Hardware;
using ZenStates.Core.Hardware.Smu.Settings;
using ZenStates.Core.PawnIo;

namespace CoTuner.Zen;

/// <summary>
/// Liest Taktgrenze und Curve Shaper über ZenStates-Core, und nur das. Von der Bibliothek wird ausschliesslich
/// die Klasse RyzenSmu benutzt (ein PawnIO-Modul, dasselbe Verfahren wie bei der Sensorabfrage), nicht die
/// Klasse Cpu, die beim Start weit mehr anfasst (weitere Treiber, SMBus, Speicher-SPD, WMI).
/// Gesendet werden genau zwei lesende RSMU-Befehle, deren Nummern die Bibliothek für Granite Ridge führt.
/// Auf einer anderen CPU-Generation wird nichts gesendet. In dieser Datei gibt es keinen schreibenden Aufruf.
/// </summary>
public sealed class ZenStatesReader : IZenReader
{
    public ZenReadout Read()
    {
        using var smu = Open();
        return ReadWith(smu);
    }

    /// <summary>Lädt das PawnIO-Modul und prüft die CPU-Generation. Bis hierher wurde kein Befehl an die Taktgrenze oder den Curve Shaper gesendet.</summary>
    internal static RyzenSmu Open()
    {
        if (!OperatingSystem.IsWindows()) throw new ZenUnavailableException("Nur unter Windows verfügbar.");
        if (!PawnIo.IsInstalled) throw new ZenUnavailableException("PawnIO ist nicht installiert.");
        Mutexes.Open();
        var smu = new RyzenSmu();
        try
        {
            if (!smu.IsLoaded) throw new ZenUnavailableException("Das PawnIO-Modul RyzenSMU konnte nicht geladen werden (Administrator-Sitzung nötig).");
            if (smu.CpuCodeName != CpuCodeName.GraniteRidge)
                throw new ZenUnavailableException($"CPU-Generation laut Treiber: {smu.CpuCodeName}. Die Befehlsnummern sind nur für Granite Ridge geprüft; es wurde nichts gesendet.");
            return smu;
        }
        catch
        {
            smu.Dispose();
            throw;
        }
    }

    internal static ZenReadout ReadWith(RyzenSmu smu)
    {
        var ids = new Zen5Settings().Rsmu;
        var version = smu.GetSmuVersion();
        var limit = new uint[6];
        var limitStatus = smu.SendRsmuCommand(ids.SMU_MSG_GetBoostLimitFrequency, ref limit);
        var shaper = new uint[6];
        var shaperStatus = smu.SendRsmuCommand(ids.SMU_MSG_GetCurveShaperMargin, ref shaper);
        return new ZenReadout(smu.CpuCodeName.ToString(), version, ids.SMU_MSG_GetBoostLimitFrequency, limitStatus, limit, ids.SMU_MSG_GetCurveShaperMargin, shaperStatus, shaper);
    }
}
