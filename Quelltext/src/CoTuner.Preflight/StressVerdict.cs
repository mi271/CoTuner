using System.Globalization;
using CoTuner.Core;

namespace CoTuner.Preflight;

/// <summary>
/// Gemeinsame Bewertung eines Lasttests für Probelauf und Suchlauf: "Bestanden" gibt es nur mit
/// verwertbarer Temperaturüberwachung und lesbarer WHEA-Auskunft. Ein bereits festgestellter Fehler
/// wird durch diese Prüfungen nie abgeschwächt.
/// </summary>
public static class StressVerdict
{
    public static int ExpectedSamples(int secondsTotal, TimeSpan interval) =>
        Math.Max(3, (int)(secondsTotal / interval.TotalSeconds / 2));

    public static Observation WithSensors(Observation o, SensorSummary? summary, int expectedSamples)
    {
        if (summary is null || !o.IsPass) return o;
        if (summary.ThermalTrip)
            return new Observation(OutcomeKind.ThermalAbort, o.ElapsedMinutes, Detail: "Temperaturgrenze während des Tests erreicht");
        if (!summary.Usable(expectedSamples))
            return new Observation(OutcomeKind.ToolError, o.ElapsedMinutes, Detail: "Programmfehler: Sensorüberwachung nicht verwertbar" +
                (summary.LastError is null ? "" : " (" + summary.LastError + ")"));
        return o;
    }

    public static (Observation Observation, string Line) WithWhea(Observation o, WheaReading reading)
    {
        if (!reading.Readable)
            // Ein Rechenfehler bleibt ein Rechenfehler; "bestanden" gibt es ohne WHEA-Auskunft nicht.
            return (o.IsPass ? new Observation(OutcomeKind.ToolError, o.ElapsedMinutes, Detail: "Programmfehler: WHEA-Ereignisse nicht lesbar") : o,
                "nicht lesbar (" + reading.Error + ")");
        if (reading.Events!.Count > 0)
            return (o.IsPass ? new Observation(OutcomeKind.WheaError, o.ElapsedMinutes, reading.Events[0].ApicId, "WHEA-Ereignis während des Tests") : o,
                $"{reading.Events.Count} Ereignis(se): " + string.Join("; ", reading.Events.Take(10).Select(e =>
                    $"ID {e.EventId} um {e.TimeUtc:HH:mm:ss} UTC, APIC-ID {e.ApicId?.ToString(CultureInfo.InvariantCulture) ?? "unbekannt"}")));
        return (o, "0 Ereignisse während des Schritts");
    }

    /// <summary>Ein bestandener Einzelkerntest zählt nur, wenn laut Sensoren auch dieser Kern gearbeitet hat.</summary>
    public static Observation WithBinding(Observation o, SensorSummary? summary, int? requestedCore)
    {
        if (!o.IsPass || summary is null || requestedCore is not { } core) return o;
        if (summary.BusiestCore is not { } busiest)
            return new Observation(OutcomeKind.ToolError, o.ElapsedMinutes, Detail: "Programmfehler: Kernbindung nicht an den Sensoren prüfbar (kein effektiver Takt)");
        return busiest == core ? o : new Observation(OutcomeKind.ToolError, o.ElapsedMinutes,
            Detail: $"Programmfehler: Laut Sensoren hat Kern {busiest} gearbeitet, angefordert war Kern {core}");
    }
}
