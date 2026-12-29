namespace CoTuner.Core;

/// <summary>Bedeutung einer Ausgabezeile; bestimmt nur die Farbe im Konsolenfenster, nie den Text.</summary>
/// <remarks>Setting und Installed trennen in der Erklärung die nötigen Einstellungen von der nötigen Software.</remarks>
/// <remarks>Strong hebt Wichtiges hervor, Dim nimmt Nebensächliches zurück; beide tragen keine Wertung.</remarks>
public enum Tone { None, Good, Bad, Warn, Heading, ReadOnly, Writes, Setting, Installed, Strong, Dim }

/// <summary>
/// Ordnet Ausgabezeilen eine Bedeutung zu. Die Farbe ist nur Zusatz: Jede Zeile sagt dasselbe auch ohne Farbe,
/// und in Berichte und Protokolle gelangt ausschliesslich der Text.
/// </summary>
public static class LineTone
{
    private static readonly string[] Bad =
    [
        "NICHT BESTANDEN", "NICHT in Ordnung", "ACHTUNG", "FEHLGESCHLAGEN", "UNVOLLSTÄNDIG", "WEICHT AB", "WEDER Satz A", "NICHT regulär",
        "NICHT möglich", "NICHT AUSWERTBAR", "MITTEN IN EINEM TEST", "OHNE Abschluss", "VERÄNDERT gegenüber",
    ];
    private static readonly string[] Warn = ["HINWEIS", "Hinweis:", "ABGEBROCHEN", "Abgebrochen.", "Abbruch ohne Schreibzugriff", "ohne Stabilitätsergebnis unterbrochen", "Nichts gestartet"];
    private static readonly string[] Good = ["BESTANDEN", "bestanden:", "vollständig durchgelaufen", "Alle Kerne stehen auf 0.", "entspricht Satz", "entspricht dem Blatt", "-> unverändert", "stehen auf den Werten vom Start", "Kernzuordnung bestätigt"];

    public static Tone Classify(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return Tone.None;
        var text = line.TrimStart();
        if (text.StartsWith("Fehler", StringComparison.Ordinal) && !text.StartsWith("Fehlerübersicht", StringComparison.Ordinal) && !text.StartsWith("Fehler ohne Zuordnung", StringComparison.Ordinal)) return Tone.Bad;
        if (Bad.Any(k => line.Contains(k, StringComparison.Ordinal))) return Tone.Bad;
        if (Warn.Any(k => line.Contains(k, StringComparison.Ordinal))) return Tone.Warn;
        if (Good.Any(k => line.Contains(k, StringComparison.Ordinal))) return Tone.Good;
        if (text.Length >= 20 && text.All(c => c is '=' or '-')) return Tone.Heading;
        return Tone.None;
    }
}
