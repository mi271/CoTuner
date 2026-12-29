using System.Text.RegularExpressions;

namespace CoTuner.Core;

/// <summary>
/// Prüft vor jedem Start eines Laufs, ob der Rechner zu dem passt, wofür das Programm gebaut ist: AMD-Prozessor der
/// Familie 26 (Zen 5) mit 16 Kernen und eingeschaltetem SMT, Administratorrechte, genug Arbeitsspeicher für die Volllast.
/// Die Prüfung liest nur, was Windows ohnehin bereitstellt, und findet vor jedem Zugriff auf CPU oder Treiber statt.
/// Ob Curve Shaper und Taktgrenze erreichbar sind (Granite Ridge), prüft zusätzlich der Zugang über ZenStates-Core.
/// </summary>
public static partial class SystemRequirements
{
    public const int LogicalProcessors = 32;
    public const int AmdFamilyZen5 = 26;
    /// <summary>Volllast: 32 Threads mit je 512 MiB.</summary>
    public const long LoadMemoryBytes = 32L * 512 * 1024 * 1024;

    /// <param name="processorIdentifier">Inhalt der Umgebungsvariable PROCESSOR_IDENTIFIER, z. B. "AMD64 Family 26 Model 68 Stepping 0, AuthenticAMD".</param>
    /// <param name="totalMemoryBytes">Gesamter Arbeitsspeicher; 0 oder weniger = unbekannt, dann keine Aussage.</param>
    /// <param name="isAdministrator">null = unbekannt, dann keine Aussage.</param>
    public static List<string> Check(string? processorIdentifier, int logicalProcessors, long totalMemoryBytes, bool? isAdministrator)
    {
        var problems = new List<string>();
        var id = processorIdentifier ?? "";
        if (id.Length > 0 && !id.Contains("AuthenticAMD", StringComparison.OrdinalIgnoreCase))
            problems.Add($"Kein AMD-Prozessor (Windows meldet: {id}). CoTuner arbeitet nur mit AMD Ryzen.");
        else if (FamilyPattern().Match(id) is { Success: true } m && int.Parse(m.Groups[1].Value) != AmdFamilyZen5)
            problems.Add($"Prozessorfamilie {m.Groups[1].Value} statt {AmdFamilyZen5} (Zen 5). CoTuner ist für den Ryzen 9 9950X3D gebaut; die Last verwendet eine Zen-5-Binary.");
        if (logicalProcessors != LogicalProcessors)
            problems.Add($"Windows meldet {logicalProcessors} logische Prozessoren statt {LogicalProcessors}. CoTuner ist fest auf 16 Kerne mit eingeschaltetem SMT ausgelegt.");
        if (totalMemoryBytes > 0 && totalMemoryBytes < LoadMemoryBytes + 2L * 1024 * 1024 * 1024)
            problems.Add($"Zu wenig Arbeitsspeicher: {totalMemoryBytes / (1024 * 1024 * 1024.0):F0} GiB vorhanden, die Volllast belegt 16 GiB.");
        if (isAdministrator == false)
            problems.Add("Keine Administratorrechte. CoTuner über CoTuner.exe starten oder in einem Fenster, das als Administrator geöffnet wurde.");
        return problems;
    }

    [GeneratedRegex(@"Family (\d+)")]
    private static partial Regex FamilyPattern();
}
