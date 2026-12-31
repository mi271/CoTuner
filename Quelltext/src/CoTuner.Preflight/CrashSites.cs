using System.Globalization;
using System.Text.Json;

namespace CoTuner.Preflight;

/// <summary>
/// Stelle im Lastwechsel, an der ein Test durch Einfrieren oder Neustart endete.
/// <see cref="Index"/> ist die Nummer der Laststufe im Ablauf dieses Tests (ab 1), <see cref="Cores"/> sind die Kerne dieser Stufe.
/// <see cref="Phase"/>: "Last", wenn die Last der Stufe lief; "Pause", wenn sie schon beendet war (bis zum Beginn der nächsten Last).
/// </summary>
/// <param name="Other">
/// Nur wenn die Stelle nicht eindeutig ist: Der Vermerk stand schon auf dem Beginn der nächsten Stufe, im letzten Messpunkt lief
/// deren Last aber noch nicht. Dann sind <see cref="Cores"/> die Kerne der beendeten Stufe und <see cref="Other"/> die der beginnenden.
/// </param>
/// <param name="Next">Phase "Pause": Kerne der Stufe, die als nächste begonnen hätte (ab 0.33.0 vermerkt).</param>
/// <param name="Previous">Phase "Last": Kerne der Stufe, deren Last davor endete (ab 0.33.0 vermerkt).</param>
public sealed record CrashSite(int Trial, int Index, int[] Cores, string Phase, string MarkerUtc, int[]? Other = null, int[]? Next = null, int[]? Previous = null)
{
    /// <summary>Kerne der Stufe, deren Last zuletzt endete; null, wenn unbekannt (Absturz in der Last der ersten Stufe).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int[]? From => Phase == CrashSites.PhaseLoad ? (Previous is { Length: > 0 } ? Previous : null) : Cores;

    /// <summary>Kerne der Stufe, die gerade begann oder lief; null, wenn unbekannt (ältere Einträge, letzte Stufe).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int[]? To => Phase == CrashSites.PhaseLoad ? Cores : Other is { Length: > 0 } ? Other : Next is { Length: > 0 } ? Next : null;

    public string Describe() => string.Create(CultureInfo.InvariantCulture,
        $"Test {Trial}, Lastwechsel, {(Phase == CrashSites.PhaseLoad ? "während" : "nach")} Stufe {Index} (Last auf Kern {string.Join(" und ", Cores)})") +
        (Phase == CrashSites.PhaseLoad
            ? From is { } f ? $", davor Last auf Kern {string.Join(" und ", f)}" : ""
            : To is { } t ? $", vor oder beim Beginn der Last auf Kern {string.Join(" und ", t)}" : "");
}

/// <summary>
/// Häufung: <see cref="Count"/> der letzten <see cref="Of"/> Abstürze im Lastwechsel liegen am selben Übergang, also zwischen dem
/// Ende der Last auf <see cref="From"/> und der Last auf <see cref="To"/>.
/// </summary>
public sealed record CrashFocus(int[] From, int[] To, int Count, int Of);

/// <summary>
/// Absturzstellen eines Laufs (Datei <c>absturzstellen.jsonl</c> im Laufordner) und die Erkennung einer Häufung.
/// Die Regeln entstehen nur aus den Abstürzen des eigenen Laufs: keine festen Kernnummern, keine Taktwerte.
/// Übergang (welches Kernpaar endet, welches beginnt) und Stelle im Ablauf werden getrennt gezählt; weil die Reihenfolge der Paare je
/// Test wechselt, fallen beide nicht zusammen.
/// </summary>
public static class CrashSites
{
    public const string FileName = "absturzstellen.jsonl";
    public const string Loading = "L", Pausing = "P";
    public const string PhaseLoad = "Last", PhasePause = "Pause";

    /// <summary>So viele der jüngsten Absturzstellen zählen für die Häufung.</summary>
    public const int Window = 5;
    /// <summary>Ab so vielen Absturzstellen wird überhaupt eine Häufung gesucht.</summary>
    public const int MinSites = 3;

    /// <summary>
    /// Nötige Übereinstimmungen: 3 von 3, 4 von 4, 4 von 5. Bei acht gleich wahrscheinlichen Stellen entsteht das zufällig in
    /// höchstens rund 2 von 100 Fällen; 3 von 4 (rund 6 von 100) reicht nicht.
    /// </summary>
    public static int Required(int sites) => sites >= Window ? Window - 1 : sites;

    private static readonly JsonSerializerOptions Line = new() { WriteIndented = false };

    public static IReadOnlyList<CrashSite> Read(string directory)
    {
        var sites = new List<CrashSite>();
        try
        {
            var path = Path.Combine(directory, FileName);
            if (!File.Exists(path)) return sites;
            foreach (var line in File.ReadAllLines(path))
            {
                // Eine beim Einfrieren abgeschnittene Zeile wird übergangen.
                try { if (JsonSerializer.Deserialize<CrashSite>(line, Line) is { Cores.Length: > 0, Index: > 0 } site) sites.Add(site); }
                catch (JsonException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return sites;
    }

    /// <summary>
    /// Liest den Vermerk des abgebrochenen Tests und hängt die Stelle an die Liste an. Ein Vermerk wird nur einmal aufgenommen.
    /// Steht der Vermerk auf "Last" einer Stufe, zeigt der letzte Messpunkt aber noch keine Last auf ihren Kernen, dann endete der
    /// Test vor Lastbeginn: Die Stelle zählt zur Pause nach der Stufe davor.
    /// </summary>
    public static CrashSite? Record(string markerPath, int trialId)
    {
        try
        {
            if (!File.Exists(markerPath)) return null;
            var parts = File.ReadAllText(markerPath).Trim().Split(';');
            if (parts.Length < 6 || parts[0] != trialId.ToString(CultureInfo.InvariantCulture) || parts[1] != HardwareStressPort.PartChange) return null;
            if (!int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index < 1) return null;
            var cores = ParseCores(parts[4]);
            var previous = parts.Length > 6 ? ParseCores(parts[6]) : [];
            var next = parts.Length > 7 ? ParseCores(parts[7]) : [];
            if (cores.Length == 0) return null;
            var directory = Path.GetDirectoryName(markerPath)!;
            var stamp = File.GetLastWriteTimeUtc(markerPath).ToString("O", CultureInfo.InvariantCulture);
            var known = Read(directory);
            if (known.FirstOrDefault(s => s.Trial == trialId && s.MarkerUtc == stamp) is { } seen) return seen;
            var phase = parts[5] == Loading ? PhaseLoad : PhasePause;
            int[]? other = null;
            if (phase == PhaseLoad && previous.Length > 0
                && BusyAtEnd(Path.Combine(directory, string.Create(CultureInfo.InvariantCulture, $"sensoren_test-{trialId:D4}-stufen.csv"))) is { } busy && !cores.Any(busy.Contains))
            {
                index--;
                other = cores;
                cores = previous;
                phase = PhasePause;
            }
            var site = new CrashSite(trialId, index, cores, phase, stamp, other,
                Next: phase == PhasePause && other is null && next.Length > 0 ? next : null,
                Previous: phase == PhaseLoad && previous.Length > 0 ? previous : null);
            using var fs = new FileStream(Path.Combine(directory, FileName), FileMode.Append, FileAccess.Write, FileShare.Read);
            fs.Write(System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(site, Line) + "\n"));
            fs.Flush(flushToDisk: true);
            return site;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static int[] ParseCores(string text) =>
        [.. text.Split('+', StringSplitOptions.RemoveEmptyEntries).Select(t => int.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var c) ? c : -1).Where(c => c >= 0)];

    /// <summary>Kerne mit Last ab 50 % im letzten vollständigen Messpunkt; null, wenn es keinen gibt.</summary>
    public static HashSet<int>? BusyAtEnd(string csvPath)
    {
        try
        {
            if (!File.Exists(csvPath)) return null;
            var lines = File.ReadAllLines(csvPath);
            if (lines.Length < 2) return null;
            var width = lines[0].Split(';').Length;
            var columns = lines.Skip(1).Select(l => l.Split(';')).LastOrDefault(c => c.Length == width);
            if (columns is null || columns.Length < 7) return null;
            var busy = new HashSet<int>();
            foreach (var entry in columns[6].Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var pair = entry.Split('=');
                if (pair.Length == 2 && int.TryParse(pair[0], NumberStyles.None, CultureInfo.InvariantCulture, out var core)
                    && double.TryParse(pair[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var load) && load >= 50) busy.Add(core);
            }
            return busy;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string Key(int[] cores) => string.Join('+', cores.OrderBy(c => c));

    /// <summary>
    /// Häufung nach Übergang: Ende der Last auf einem Kernpaar und Beginn der Last auf dem folgenden. Der Absturz kann in der Pause
    /// dazwischen, beim Start der nächsten Last oder in ihr liegen; alle drei zählen zum selben Übergang. Einträge, die nur eine Seite
    /// kennen (ältere Versionen, erste oder letzte Stufe), zählen mit, wenn diese Seite passt; mindestens ein Eintrag muss beide
    /// Seiten nennen. Null bei zu wenigen Abstürzen oder ohne Häufung: Dann bleibt alles wie ohne diese Erkennung.
    /// </summary>
    public static CrashFocus? Focus(IReadOnlyList<CrashSite> sites)
    {
        var recent = sites.TakeLast(Window).ToList();
        if (recent.Count < MinSites) return null;
        CrashFocus? best = null;
        foreach (var full in recent.Where(s => s.From is not null && s.To is not null))
        {
            var (from, to) = (Key(full.From!), Key(full.To!));
            if (from == to || (best is not null && Key(best.From) == from && Key(best.To) == to)) continue;
            var count = recent.Count(s => (s.From is null || Key(s.From) == from) && (s.To is null || Key(s.To) == to) && (s.From is not null || s.To is not null));
            if (count >= Required(recent.Count) && (best is null || count > best.Count))
                best = new CrashFocus([.. full.From!.OrderBy(c => c)], [.. full.To!.OrderBy(c => c)], count, recent.Count);
        }
        return best;
    }

    /// <summary>Häufung nach der Stelle im Ablauf (Nummer der Stufe), unabhängig von den Kernen; null, wenn es keine gibt.</summary>
    public static (int Index, int Count, int Of)? PositionCluster(IReadOnlyList<CrashSite> sites)
    {
        var recent = sites.TakeLast(Window).ToList();
        if (recent.Count < MinSites) return null;
        var top = recent.GroupBy(s => s.Index).OrderByDescending(g => g.Count()).First();
        return top.Count() >= Required(recent.Count) ? (top.Key, top.Count(), recent.Count) : null;
    }

    /// <summary>Zusammenfassung für Protokoll und Ergebnisansicht; leer, wenn keine Absturzstelle vermerkt ist.</summary>
    public static IReadOnlyList<string> Summary(IReadOnlyList<CrashSite> sites)
    {
        if (sites.Count == 0) return [];
        var lines = new List<string> { $"Abstürze im Lastwechsel mit bekannter Stelle: {sites.Count}." };
        if (Focus(sites) is { } focus)
            lines.Add($"Häufung an einem Übergang: {focus.Count} der letzten {focus.Of} zwischen der Last auf Kern {string.Join(" und ", focus.From)} und der Last auf Kern {string.Join(" und ", focus.To)}. Dieser Übergang läuft in jedem Test zuerst und mehrfach.");
        if (PositionCluster(sites) is { } position)
            lines.Add($"Häufung nach Stelle im Ablauf: {position.Count} der letzten {position.Of} bei Stufe {position.Index}, unabhängig von den Kernen.");
        if (lines.Count == 1) lines.Add(sites.Count < MinSites ? $"Für eine Häufung sind mindestens {MinSites} nötig." : "Keine Häufung an einem Übergang oder einer Stelle.");
        return lines;
    }
}
