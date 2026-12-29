using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace CoTuner.Core;

/// <summary>Ein Eintrag aus dem Windows-Ereignisprotokoll "System".</summary>
public sealed record SystemEvent(DateTime TimeUtc, int EventId, string Provider, int? ApicId);

/// <summary>
/// Abfragetext und Auswertung für das Windows-Ereignisprotokoll (Ausgabe von "wevtutil qe ... /f:xml").
///
/// WHEA-Hardwarefehler schreibt Windows unter dem Anbieter "Microsoft-Windows-WHEA-Logger" in das
/// Protokoll "System". Der Aufbau eines Ereignisses (Event/System/Provider, EventID, TimeCreated,
/// EventData/Data) ist das allgemeine Windows-Ereignisschema. NICHT an einem echten WHEA-Ereignis
/// belegt ist der Name des Datenfelds mit der APIC-ID; gesucht wird deshalb jedes Feld,
/// dessen Name "apic" enthält. Fehlt es, bleibt ApicId leer und das Ereignis zählt trotzdem.
/// </summary>
public static class SystemEventLog
{
    public const string WheaProvider = "Microsoft-Windows-WHEA-Logger";

    /// <summary>XPath-Abfrage. Der Anbieter ist entweder leer (alle) oder der feste WHEA-Anbieter.</summary>
    public static string BuildQuery(bool wheaOnly, DateTime sinceUtc)
    {
        if (sinceUtc.Kind != DateTimeKind.Utc) throw new ArgumentException("Zeit muss UTC sein.");
        var time = sinceUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        var provider = wheaOnly ? $"Provider[@Name='{WheaProvider}'] and " : "";
        return $"*[System[{provider}TimeCreated[@SystemTime>='{time}']]]";
    }

    /// <summary>Wertet die XML-Ausgabe aus. Leere Ausgabe = keine Ereignisse. Unlesbares XML wirft FormatException.</summary>
    public static IReadOnlyList<SystemEvent> Parse(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return [];
        XDocument doc;
        try
        {
            // Mehrere Event-Elemente ohne gemeinsame Wurzel werden ebenfalls akzeptiert.
            var text = xml.TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
            if (text.StartsWith("<?xml", StringComparison.Ordinal)) text = text[(text.IndexOf("?>", StringComparison.Ordinal) + 2)..];
            doc = XDocument.Parse("<CoTunerRoot>" + text + "</CoTunerRoot>");
        }
        catch (XmlException ex)
        {
            throw new FormatException("Ereignisprotokoll-Ausgabe ist kein lesbares XML: " + ex.Message);
        }
        // Nur Ereignisse (optional in einer Wurzel "Events") sind zulässig. Freier Text, etwa eine
        // Fehlermeldung, darf nie als "keine Ereignisse" durchgehen.
        var top = doc.Root!;
        var containers = new List<XElement> { top };
        containers.AddRange(top.Elements().Where(x => x.Name.LocalName == "Events"));
        foreach (var c in containers)
        {
            if (c.Nodes().OfType<XText>().Any(t => !string.IsNullOrWhiteSpace(t.Value)))
                throw new FormatException("Ereignisprotokoll-Ausgabe enthält unerwarteten Text.");
            if (c.Elements().Any(x => x.Name.LocalName != "Event" && !(c == top && x.Name.LocalName == "Events")))
                throw new FormatException("Ereignisprotokoll-Ausgabe enthält unerwartete Elemente.");
        }
        var result = new List<SystemEvent>();
        foreach (var e in containers.SelectMany(c => c.Elements()).Where(x => x.Name.LocalName == "Event"))
        {
            var sys = e.Elements().FirstOrDefault(x => x.Name.LocalName == "System")
                      ?? throw new FormatException("Ereignis ohne System-Abschnitt.");
            var provider = sys.Elements().FirstOrDefault(x => x.Name.LocalName == "Provider")?.Attribute("Name")?.Value ?? "";
            var idText = sys.Elements().FirstOrDefault(x => x.Name.LocalName == "EventID")?.Value;
            var timeText = sys.Elements().FirstOrDefault(x => x.Name.LocalName == "TimeCreated")?.Attribute("SystemTime")?.Value;
            if (!int.TryParse(idText, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
                !DateTime.TryParse(timeText, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time))
                throw new FormatException("Ereignis ohne lesbare EventID oder Zeit.");
            int? apic = null;
            foreach (var d in e.Descendants().Where(x => x.Name.LocalName == "Data"))
            {
                var name = d.Attribute("Name")?.Value ?? "";
                if (name.Contains("apic", StringComparison.OrdinalIgnoreCase) && TryNumber(d.Value, out var v)) { apic = v; break; }
            }
            result.Add(new SystemEvent(time, id, provider, apic));
        }
        return result;
    }

    private static bool TryNumber(string text, out int value)
    {
        text = text.Trim();
        return text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? int.TryParse(text[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value)
            : int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }
}
