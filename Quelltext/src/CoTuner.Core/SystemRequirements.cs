namespace CoTuner.Core;

/// <summary>
/// Prüft vor jedem Start eines Laufs, ob der Rechner zu dem passt, wofür das Programm gebaut ist: ein unterstützter Prozessor
/// (<see cref="CpuSupport"/>) mit erkanntem Aufbau, Administratorrechte, genug Arbeitsspeicher für die Volllast auf allen
/// Threads dieses Prozessors. Die Prüfung liest nur, was CPU und Windows ohnehin bereitstellen, und findet vor jedem Zugriff
/// auf Treiber oder Hilfsprogramme statt. Ob Curve Shaper und Taktgrenze erreichbar sind, prüft zusätzlich der Zugang über
/// ZenStates-Core (der Treiber muss Granite Ridge melden).
/// </summary>
public static class SystemRequirements
{
    /// <summary>Reserve für Windows und das Programm selbst neben dem Speicher der Volllast.</summary>
    public const long SpareMemoryBytes = 2L * 1024 * 1024 * 1024;

    /// <param name="identity">null = nicht lesbar, dann keine Aussage zum Modell.</param>
    /// <param name="layout">null = Aufbau nicht bestimmbar; Begründung in <paramref name="layoutProblem"/>.</param>
    /// <param name="totalMemoryBytes">Gesamter Arbeitsspeicher; 0 oder weniger = unbekannt, dann keine Aussage.</param>
    /// <param name="isAdministrator">null = unbekannt, dann keine Aussage.</param>
    public static List<string> Check(CpuIdentity? identity, CpuLayout? layout, string? layoutProblem, long totalMemoryBytes, bool? isAdministrator)
    {
        var problems = CpuSupport.Check(identity, layout, layoutProblem);
        if (layout is not null && totalMemoryBytes > 0 && totalMemoryBytes < layout.LoadMemoryBytes + SpareMemoryBytes)
            problems.Add($"Zu wenig Arbeitsspeicher: {totalMemoryBytes / (1024 * 1024 * 1024.0):F0} GiB vorhanden, die Volllast belegt {layout.LoadMemoryBytes / (1024 * 1024 * 1024.0):0.#} GiB ({layout.LogicalProcessors} Threads mit je {CpuLayout.MemoryMiBPerThread} MiB).");
        if (isAdministrator == false)
            problems.Add("Keine Administratorrechte. CoTuner über CoTuner.exe starten oder in einem Fenster, das als Administrator geöffnet wurde.");
        return problems;
    }
}
