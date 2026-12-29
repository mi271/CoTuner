using CoTuner.Core;

namespace CoTuner.Preflight;

/// <param name="Events">null = Ereignisprotokoll nicht lesbar; dann gilt nichts als nachgewiesen.</param>
public sealed record WheaReading(IReadOnlyList<SystemEvent>? Events, string? Error)
{
    public bool Readable => Events is not null;
}

/// <summary>Liest WHEA-Ereignisse aus dem Windows-Ereignisprotokoll. Nur lesend.</summary>
public sealed class WheaMonitor(IEventLogQuery query)
{
    public const int MaxEvents = 200;

    public WheaReading WheaSince(DateTime sinceUtc) => Read(true, sinceUtc, MaxEvents);

    /// <summary>
    /// Funktionsprobe: Liefert das Protokoll "System" überhaupt Ereignisse? Ohne diese Probe wäre
    /// "0 WHEA-Ereignisse" nicht von "Abfrage funktioniert nicht" zu unterscheiden.
    /// </summary>
    public WheaReading AnySince(DateTime sinceUtc) => Read(false, sinceUtc, 5);

    private WheaReading Read(bool wheaOnly, DateTime sinceUtc, int max)
    {
        var r = query.Query(wheaOnly, sinceUtc, max);
        if (r.StartError is not null) return new WheaReading(null, "Start gescheitert: " + r.StartError);
        if (r.TimedOut) return new WheaReading(null, "Zeitüberschreitung");
        if (r.ExitCode != 0) return new WheaReading(null, $"Exit-Code {r.ExitCode}: {r.StdErr.Trim()}");
        try
        {
            var events = SystemEventLog.Parse(r.StdOut);
            if (wheaOnly && events.Any(e => e.Provider != SystemEventLog.WheaProvider))
                return new WheaReading(null, "Abfrage lieferte Ereignisse fremder Anbieter.");
            return new WheaReading(events, null);
        }
        catch (FormatException ex)
        {
            return new WheaReading(null, ex.Message);
        }
    }
}
