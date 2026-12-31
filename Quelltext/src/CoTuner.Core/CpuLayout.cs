using System.Globalization;

namespace CoTuner.Core;

/// <summary>
/// Aufbau des Prozessors, wie ihn das Programm braucht: Anzahl der CCDs, Kerne je CCD und Threads je Kern. Kern k gehört zu
/// CCD k / CoresPerCcd; mit SMT hat Kern k die logischen Prozessoren 2k und 2k+1 (Windows-Zählung), ohne SMT den Prozessor k.
/// Der Aufbau wird beim Start aus der CPU gelesen (<see cref="FromLogical"/>); im Programm steht keine feste Kernzahl.
/// </summary>
public sealed record CpuLayout(int CcdCount, int CoresPerCcd, int ThreadsPerCore)
{
    /// <summary>Zwei CCDs mit je 8 Kernen und SMT (Ryzen 9 9950X und 9950X3D): Vorgabe für Vorschau, Simulation und ältere Läufe.</summary>
    public static readonly CpuLayout Default = new(2, 8, 2);

    public const int MemoryMiBPerThread = 512;

    public int CoreCount => CcdCount * CoresPerCcd;
    public int LogicalProcessors => CoreCount * ThreadsPerCore;
    /// <summary>Speicher, den die Volllast belegt: je Thread <see cref="MemoryMiBPerThread"/> MiB.</summary>
    public long LoadMemoryBytes => (long)LogicalProcessors * MemoryMiBPerThread * 1024 * 1024;

    public int CcdOf(int core) => core / CoresPerCcd;
    public int FirstCoreOf(int ccd) => ccd * CoresPerCcd;
    public int LastCoreOf(int ccd) => (ccd + 1) * CoresPerCcd - 1;

    /// <summary>Erster Kern jedes CCD; bei einem einzigen CCD der erste Kern jeder Hälfte. Für Proben an zwei Kernen.</summary>
    public int[] ProbeCores => CcdCount > 1 ? [.. Enumerable.Range(0, CcdCount).Select(FirstCoreOf)] : [0, CoreCount / 2];

    /// <summary>Aufbauten, für die das Lastprofil ausgelegt und nachgerechnet ist: ein oder zwei CCDs mit je 6 oder 8 Kernen.</summary>
    public bool IsSupported => CcdCount is 1 or 2 && CoresPerCcd is 6 or 8 && ThreadsPerCore is 1 or 2;

    /// <summary>Lesbar, zum Beispiel "12 Kerne (2 CCDs mit je 6 Kernen), SMT ein, 24 logische Prozessoren".</summary>
    public string Describe() => string.Create(CultureInfo.InvariantCulture,
        $"{CoreCount} Kerne ({(CcdCount == 1 ? $"1 CCD mit {CoresPerCcd} Kernen" : $"{CcdCount} CCDs mit je {CoresPerCcd} Kernen")}), SMT {(ThreadsPerCore > 1 ? "ein" : "aus")}, {LogicalProcessors} logische Prozessoren");

    /// <summary>"CCD0 = Kerne 0 bis 7, CCD1 = Kerne 8 bis 15".</summary>
    public string DescribeCcds() => string.Join(", ", Enumerable.Range(0, CcdCount).Select(c => $"CCD{c} = Kerne {FirstCoreOf(c)} bis {LastCoreOf(c)}"));

    /// <summary>Kurzform wie "2x8x2" (CCDs x Kerne je CCD x Threads je Kern), auch als Eingabe für Vorschau und Simulation.</summary>
    public string Code => string.Create(CultureInfo.InvariantCulture, $"{CcdCount}x{CoresPerCcd}x{ThreadsPerCore}");

    public static CpuLayout Parse(string code)
    {
        var parts = code.Split('x');
        if (parts.Length is not (2 or 3) || parts.Any(p => !int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
            throw new ArgumentException("Aufbau erwartet die Form CCDs x Kerne je CCD x Threads je Kern, zum Beispiel 2x8x2 oder 1x6x2.");
        var layout = new CpuLayout(int.Parse(parts[0], CultureInfo.InvariantCulture), int.Parse(parts[1], CultureInfo.InvariantCulture), parts.Length == 3 ? int.Parse(parts[2], CultureInfo.InvariantCulture) : 2);
        if (!layout.IsSupported) throw new ArgumentException("Unterstützt sind 1 oder 2 CCDs mit je 6 oder 8 Kernen und 1 oder 2 Threads je Kern.");
        return layout;
    }

    /// <summary>
    /// Leitet den Aufbau aus den logischen Prozessoren ab, in der Reihenfolge, in der Windows sie zählt. Je Prozessor: seine
    /// Kernkennung und die Kennung des L3-Cache, den er teilt (beides aus der APIC-ID). Ein CCD ist die Gruppe der Kerne mit
    /// gemeinsamem L3-Cache. Das Programm setzt voraus, was hier geprüft wird: die Threads eines Kerns liegen nebeneinander,
    /// die Kerne eines CCD ebenso, und alle CCDs sind gleich groß. Trifft das nicht zu, gibt es keinen Aufbau, sondern eine
    /// Begründung; dann startet kein Lauf.
    /// </summary>
    public static CpuLayout? FromLogical(IReadOnlyList<(int CoreId, int CacheId)> logical, out string? problem)
    {
        problem = null;
        if (logical.Count == 0) { problem = "Es wurde kein logischer Prozessor gelesen."; return null; }
        var cores = new List<(int CoreId, int CacheId, int Threads)>();
        foreach (var (coreId, cacheId) in logical)
        {
            if (cores.Count > 0 && cores[^1].CoreId == coreId) { cores[^1] = (coreId, cores[^1].CacheId, cores[^1].Threads + 1); continue; }
            if (cores.Any(c => c.CoreId == coreId)) { problem = "Die Threads eines Kerns liegen in der Zählung von Windows nicht nebeneinander."; return null; }
            cores.Add((coreId, cacheId, 1));
        }
        var threads = cores[0].Threads;
        if (cores.Any(c => c.Threads != threads)) { problem = "Die Kerne haben unterschiedlich viele Threads."; return null; }
        var ccds = new List<(int CacheId, int Cores)>();
        foreach (var core in cores)
        {
            if (ccds.Count > 0 && ccds[^1].CacheId == core.CacheId) { ccds[^1] = (core.CacheId, ccds[^1].Cores + 1); continue; }
            if (ccds.Any(c => c.CacheId == core.CacheId)) { problem = "Die Kerne eines CCD liegen in der Zählung von Windows nicht nebeneinander."; return null; }
            ccds.Add((core.CacheId, 1));
        }
        if (ccds.Any(c => c.Cores != ccds[0].Cores))
        { problem = "Die CCDs haben unterschiedlich viele aktive Kerne (" + string.Join(" und ", ccds.Select(c => c.Cores)) + "). Sind im UEFI Kerne abgeschaltet?"; return null; }
        return new CpuLayout(ccds.Count, ccds[0].Cores, threads);
    }
}

/// <summary>Was die CPU über sich selbst meldet (CPUID): Hersteller, Familie, Modell und Name.</summary>
public sealed record CpuIdentity(string Vendor, int Family, int Model, string Name)
{
    /// <summary>
    /// Aus der Umgebungsvariable PROCESSOR_IDENTIFIER von Windows, zum Beispiel "AMD64 Family 26 Model 68 Stepping 0, AuthenticAMD".
    /// Null, wenn die Angabe fehlt oder nicht diese Form hat.
    /// </summary>
    public static CpuIdentity? FromProcessorIdentifier(string? identifier, string name = "")
    {
        var id = identifier ?? "";
        var match = System.Text.RegularExpressions.Regex.Match(id, @"Family (\d+) Model (\d+)");
        var comma = id.LastIndexOf(',');
        if (!match.Success || comma < 0) return null;
        return new CpuIdentity(id[(comma + 1)..].Trim(), int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture), name);
    }
}

/// <summary>
/// Welche Prozessoren CoTuner bedient: die Desktop-Reihe AMD Ryzen 9000 (Zen 5, Codename Granite Ridge, Sockel AM5) mit
/// 6, 8, 12 oder 16 Kernen, mit und ohne 3D-V-Cache. Grundlage ist, was die verwendeten Hilfsprogramme können:
///  - ZenStates-Core führt die Befehle für Curve Shaper und Taktgrenze nur für Granite Ridge (Familie 26, Modell 68) und die
///    Server-Reihe; für Notebook-Prozessoren (Strix Point, Krackan Point, Strix Halo) und Threadripper 9000 (Shimada Peak)
///    kennt es keinen Befehl für den Curve Shaper.
///  - ryzen-smu-cli rechnet die Kernadresse nur für Prozessoren mit höchstens zwei CCDs zu je acht Kernplätzen aus.
/// Notebook- und Server-Prozessoren sind nach Vorgabe nicht Ziel des Programms. Alles andere wird abgelehnt, bevor ein
/// Hilfsprogramm oder Treiber angesprochen wird.
/// </summary>
public static class CpuSupport
{
    public const int FamilyZen5 = 26;
    /// <summary>Familie 26 (1Ah), Modell 68 (44h): Granite Ridge. Dieselbe Kennung tragen die Notebook-Modelle "Fire Range" (HX).</summary>
    public const int ModelGraniteRidge = 0x44;

    private static readonly Dictionary<int, string> OtherZen5 = new()
    {
        [0x02] = "EPYC 9005 (Turin)", [0x11] = "EPYC 9005 (Turin Dense)", [0x08] = "Threadripper 9000 (Shimada Peak)",
        [0x20] = "Ryzen AI 300 (Strix Point)", [0x24] = "Ryzen AI 300 (Strix Point)", [0x60] = "Ryzen AI 300 (Krackan Point)",
        [0x68] = "Ryzen AI 200/300 (Krackan Point)", [0x70] = "Ryzen AI Max (Strix Halo)",
    };

    public const string Supported = "AMD Ryzen 9000 für den Sockel AM5 (Zen 5, Granite Ridge) mit 6, 8, 12 oder 16 Kernen";

    /// <summary>Notebook-Modelle derselben Kennung tragen "HX" im Namen (zum Beispiel Ryzen 9 9955HX, 9955HX3D).</summary>
    public static bool IsNotebookName(string name) => System.Text.RegularExpressions.Regex.IsMatch(name, @"\d{4}HX", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>Leere Liste = unterstützt. <paramref name="identity"/> null = nicht lesbar, dann keine Aussage zum Modell.</summary>
    public static List<string> Check(CpuIdentity? identity, CpuLayout? layout, string? layoutProblem)
    {
        var problems = new List<string>();
        if (identity is not null)
        {
            if (!identity.Vendor.Contains("AuthenticAMD", StringComparison.OrdinalIgnoreCase))
                problems.Add($"Kein AMD-Prozessor (gemeldet: {identity.Vendor}). CoTuner arbeitet nur mit {Supported}.");
            else if (identity.Family != FamilyZen5)
                problems.Add($"Prozessorfamilie {identity.Family} statt {FamilyZen5} (Zen 5). CoTuner arbeitet nur mit {Supported}; die Last verwendet eine Zen-5-Binary.");
            else if (identity.Model != ModelGraniteRidge)
                problems.Add(OtherZen5.TryGetValue(identity.Model, out var known)
                    ? $"Dieser Prozessor gehört zur Reihe {known}. Sie wird nicht unterstützt: Die verwendeten Hilfsprogramme führen dafür keine geprüften Befehle für Curve Optimizer und Curve Shaper. CoTuner arbeitet nur mit {Supported}."
                    : $"Unbekanntes Zen-5-Modell (Familie {identity.Family}, Modell {identity.Model}). CoTuner arbeitet nur mit {Supported} (Modell {ModelGraniteRidge}).");
            else if (IsNotebookName(identity.Name))
                problems.Add($"Notebook-Prozessor ({identity.Name.Trim()}). Notebook-Prozessoren werden nicht unterstützt; CoTuner arbeitet nur mit {Supported}.");
        }
        if (problems.Count > 0) return problems;
        if (layout is null)
            problems.Add("Der Aufbau des Prozessors (Kerne, CCDs, SMT) ließ sich nicht bestimmen" + (layoutProblem is null ? "." : ": " + layoutProblem));
        else if (!layout.IsSupported)
            problems.Add($"Aufbau des Prozessors: {layout.Describe()}. Unterstützt sind 1 oder 2 CCDs mit je 6 oder 8 aktiven Kernen. Sind im UEFI Kerne abgeschaltet, bitte wieder einschalten.");
        return problems;
    }
}
