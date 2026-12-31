using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace CoTuner.Core;

/// <summary>Ein Stresstest-Auftrag an y-cruncher. Enthält keine CO-Werte.</summary>
public sealed record StressRequest
{
    /// <summary>Logische Prozessoren (Windows-Zählung), auf denen y-cruncher rechnen soll.</summary>
    public IReadOnlyList<int> LogicalCpus { get; init; } = [];
    public IReadOnlyList<string> Tests { get; init; } = ["SVT", "N63", "VT3"];
    public int SecondsPerTest { get; init; } = 60;
    public int SecondsTotal { get; init; } = 60;
    public long TotalMemoryBytes { get; init; }
    public bool StopOnError { get; init; } = true;
    /// <summary>Leichte Last: wird mit der Binary ohne AVX gerechnet (siehe ToolLayout.YCruncherLightBinary).</summary>
    public bool Light { get; init; }
}

/// <summary>
/// Erzeugt die Konfigurationsdatei für den y-cruncher "Component Stress Tester".
///
/// Quelle des Formats: Funktion zur Konfigurationserzeugung im CoreCycler-Skript 0.11.0.3 (github.com/sp00n/CoreCycler),
/// das dieselbe y-cruncher-Version 0.8.7 Build 9547 steuert. y-cruncher selbst dokumentiert das Format
/// nicht ("There is currently no documentation for the object configs").
/// </summary>
public static partial class YCruncherStressConfig
{
    /// <summary>Testkürzel laut Menü des Stresstests in den Protokollen von y-cruncher 0.8.7.</summary>
    public static readonly IReadOnlyList<string> KnownTests = ["BKT", "BBP", "SFTv4", "SNT", "SVT", "FFTv4", "N63", "VT3"];

    public const int MaxLogicalCpus = 64;
    public const int MaxSeconds = 4 * 3600;

    public static IReadOnlyList<string> Validate(StressRequest r)
    {
        var e = new List<string>();
        if (r.LogicalCpus.Count == 0) e.Add("Keine logischen Prozessoren angegeben.");
        if (r.LogicalCpus.Any(c => c is < 0 or >= MaxLogicalCpus)) e.Add("Logischer Prozessor außerhalb 0..63.");
        if (r.LogicalCpus.Distinct().Count() != r.LogicalCpus.Count) e.Add("Logischer Prozessor mehrfach angegeben.");
        if (r.Tests.Count == 0) e.Add("Keine Tests angegeben.");
        foreach (var t in r.Tests.Where(t => !KnownTests.Contains(t))) e.Add($"Unbekannter Test '{t}'.");
        if (r.SecondsPerTest is < 1 or > MaxSeconds) e.Add("SecondsPerTest außerhalb 1..14400.");
        if (r.SecondsTotal is < 1 or > MaxSeconds) e.Add("SecondsTotal außerhalb 1..14400.");
        if (r.TotalMemoryBytes < 64L * 1024 * 1024 * r.LogicalCpus.Count) e.Add("Weniger als 64 MiB Speicher je Thread.");
        return e;
    }

    public static string Render(StressRequest r)
    {
        var errors = Validate(r);
        if (errors.Count > 0) throw new GuardViolationException("Ungültiger Stresstest-Auftrag: " + string.Join(" ", errors));
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.Append("{\r\n");
        sb.Append("    Action : \"StressTest\"\r\n");
        sb.Append("    StressTest : {\r\n");
        sb.Append("        AllocateLocally : \"true\"\r\n");
        sb.Append("        LogicalCores : [").Append(string.Join(" ", r.LogicalCpus.Select(c => c.ToString(inv)))).Append("]\r\n");
        sb.Append("        TotalMemory : ").Append(r.TotalMemoryBytes.ToString(inv)).Append("\r\n");
        sb.Append("        SecondsPerTest : ").Append(r.SecondsPerTest.ToString(inv)).Append("\r\n");
        sb.Append("        SecondsTotal : ").Append(r.SecondsTotal.ToString(inv)).Append("\r\n");
        sb.Append("        StopOnError : \"").Append(r.StopOnError ? "true" : "false").Append("\"\r\n");
        sb.Append("        Tests : [\r\n");
        foreach (var t in r.Tests) sb.Append("            \"").Append(t).Append("\"\r\n");
        sb.Append("        ]\r\n");
        sb.Append("    }\r\n");
        sb.Append("}\r\n");
        return sb.ToString();
    }

    /// <summary>
    /// Logische Prozessoren eines physischen Kerns. Mit SMT (zwei Threads je Kern): Das y-cruncher-Protokoll eines 16-Kern-Ryzen
    /// meldet "Physical Cores: even{0-30}", also Kern k = logische Prozessoren 2k und 2k+1. Ohne SMT: Kern k = Prozessor k.
    /// Dass die Threads eines Kerns in der Zählung von Windows nebeneinander liegen, prüft die Erkennung des Aufbaus beim Start.
    /// ANNAHME: Diese Windows-Zählung entspricht der Kernnummer der SMU-CLI. Das ist vor dem ersten
    /// CO-Schreibvorgang gesondert nachzuweisen.
    /// </summary>
    public static int[] LogicalCpusOfCore(int core, int coreCount, int threadsPerCore = 2)
    {
        if (core < 0 || core >= coreCount) throw new GuardViolationException($"Kern {core} existiert nicht.");
        if (threadsPerCore is not (1 or 2)) throw new GuardViolationException("Threads je Kern: 1 oder 2.");
        return [.. Enumerable.Range(threadsPerCore * core, threadsPerCore)];
    }

    public static int[] AllLogicalCpus(int coreCount, int threadsPerCore = 2) => Enumerable.Range(0, threadsPerCore * coreCount).ToArray();

    /// <summary>
    /// Logische Prozessoren, für die y-cruncher laut Protokoll Speicher angelegt hat (Zeilen "Core N: ...").
    /// Damit wird geprüft, ob y-cruncher tatsächlich auf den angeforderten Prozessoren gerechnet hat.
    /// </summary>
    public static SortedSet<int> ParseAllocatedCpus(string log)
    {
        var result = new SortedSet<int>();
        var inBlock = false;
        foreach (var raw in log.Split('\n'))
        {
            var line = raw.Trim('\r', ' ', '\t');
            if (line.StartsWith("Allocating Memory...", StringComparison.Ordinal)) { inBlock = true; continue; }
            if (!inBlock) continue;
            var m = CoreLine().Match(line);
            if (m.Success) result.Add(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
            else if (line.Length > 0) break;
        }
        return result;
    }

    [GeneratedRegex(@"^Core\s+(\d{1,3}):")] private static partial Regex CoreLine();
}
