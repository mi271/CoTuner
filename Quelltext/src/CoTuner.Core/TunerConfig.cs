using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CoTuner.Core;

/// <summary>Strategie der Feinsuche zwischen letztem bestandenen und erstem fehlgeschlagenen Wert.</summary>
public enum FineStrategy
{
    /// <summary>Vom Fehlerwert in 1er-Schritten Richtung 0 (Vorgabe aus der Projektübergabe).</summary>
    TowardZeroFromFailure,
    /// <summary>Vom letzten bestandenen Wert in 1er-Schritten ins Negative.</summary>
    FromLastPass,
    /// <summary>Intervallhalbierung.</summary>
    Bisect,

    /// <summary>Keine Feinsuche: Nach dem ersten Fehler bleibt der Kern auf dem letzten bestandenen Grobschritt.</summary>
    CoarseOnly,
}

/// <summary>Suchverfahren.</summary>
public enum SearchMode
{
    /// <summary>Je Test weicht genau ein Kern vom bestätigten Vektor ab.</summary>
    PerCore,
    /// <summary>
    /// Gemeinsamer Abstieg (Entwurfsvorgabe): Vom Startwert je CCD sinken alle noch offenen
    /// Kerne Runde für Runde um <see cref="TunerConfig.CoarseStep"/>; jede Runde ist ein Kombinationstest. Ein
    /// Fehler nimmt nur den betroffenen Kern zurück, die anderen sinken weiter.
    /// </summary>
    Descent,
}

/// <summary>
/// Vollständige Konfiguration eines Laufs. Alle Werte sind explizit; es gibt keine versteckten Defaults
/// ausserhalb dieser Klasse. Der Hash der Konfiguration wird im Checkpoint gespeichert, ein Resume mit
/// geänderter Konfiguration wird abgelehnt.
/// </summary>
public sealed record TunerConfig
{
    /// <summary>Harte, nicht konfigurierbare Grenze. ANNAHME: muss im Preflight gegen die Plattform geprüft werden.</summary>
    public const int AbsoluteMinOffset = -50;

    public int CoreCount { get; init; } = 16;
    /// <summary>
    /// Sicherer Rückfallwert je Kern. Auf ihn wird am Ende und bei jedem Abbruch zurückgestellt; kein
    /// Wert darüber wird je gesetzt. Er gilt als sicher, ohne in diesem Lauf getestet zu werden.
    /// </summary>
    public int ReferenceOffset { get; init; } = 0;
    /// <summary>
    /// Startwert der Suche je Kern; null = ReferenceOffset. Ein abweichender Startwert (zum Beispiel aus
    /// einem früheren Lauf eines anderen Werkzeugs) gilt erst als bestätigt, wenn er den eigenen
    /// Baseline-Test bestanden hat.
    /// </summary>
    public int? StartOffset { get; init; }
    /// <summary>
    /// Startwert der Suche je CCD (Index 0 = CCD0); leer = StartOffset bzw. ReferenceOffset für alle Kerne.
    /// Für jeden Wert gilt dasselbe wie für StartOffset: bestätigt erst nach bestandenem Baseline-Test.
    /// </summary>
    public int[] StartOffsetPerCcd { get; init; } = [];
    /// <summary>Kerne je CCD; Kern k gehört zu CCD k / CoresPerCcd. 9950X3D: 8 (CCD0 = Kerne 0 bis 7, mit V-Cache).</summary>
    public int CoresPerCcd { get; init; } = 8;
    /// <summary>Negativster Wert, der je getestet werden darf.</summary>
    public int FloorOffset { get; init; } = -30;
    public int CoarseStep { get; init; } = 5;
    public SearchMode Mode { get; init; } = SearchMode.PerCore;
    /// <summary>Nur Descent: wie oft die Endprüfung nach einem Fehler mit zurückgenommenen Werten wiederholt wird.</summary>
    public int MaxFinalRelaxations { get; init; } = 5;
    /// <summary>
    /// Die Zahl der Rücknahmen beendet den Lauf nicht: Schluss ist erst, wenn alle Kerne auf dem Rückfallwert stehen. Wie
    /// <see cref="NoCrashLimit"/> nicht Teil der gespeicherten Konfiguration, damit begonnene Läufe fortsetzbar bleiben.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool NoFinalRelaxationLimit { get; init; }
    /// <summary>
    /// Die CO-Suche endet ohne eigene Endprüfung: Der Stand am Ende der Suche ist ihr Ergebnis. Die lange Endprüfung läuft
    /// danach in dem Teil, der auch den Curve Shaper setzen darf (<see cref="PlatformConfig.Stabilize"/>). Nicht Teil des Prüfwerts.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool SkipFinalValidation { get; init; }
    /// <summary>
    /// Ergebnisse ohne klare Aussage (Lastprogramm hängt wiederholt, Gegentest mit bestätigten Werten scheitert, Hilfsprogramm
    /// oder Messung versagt wiederholt) unterbrechen den Lauf fortsetzbar, statt ihn zu beenden; Werte ändern sich dadurch
    /// nie. Nicht Teil des Prüfwerts.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool PauseWhenUnclear { get; init; }
    /// <summary>
    /// Nur Descent: Der Abstieg endet für einen Kern, wenn sein bester Takt bei geringer Last aus den letzten
    /// <see cref="GainWindow"/> Runden den besten davor um weniger als diesen Wert übertrifft. 0 = Kriterium aus.
    /// </summary>
    public double MinGainMHz { get; init; } = 0;
    /// <summary>
    /// Der Abstieg endet nicht wegen fehlenden Taktgewinns: Ein Kern ist erst fertig, wenn seine Grenze durch Fehler feststeht
    /// oder der Wertebereich ausgeschöpft ist. Der Takt wird weiter gemessen und berichtet. Bewusst nicht Teil des Prüfwerts.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool NoGainStop { get; init; }
    public int GainWindow { get; init; } = 3;
    /// <summary>Nur Bericht: Reserve Richtung 0, die für die Übernahme ins UEFI empfohlen wird. Sie wird nicht eigens getestet.</summary>
    public int RecommendedMargin { get; init; } = 2;
    public FineStrategy FineStrategy { get; init; } = FineStrategy.TowardZeroFromFailure;
    /// <summary>Reserve in CO-Schritten Richtung 0 auf das Suchergebnis.</summary>
    public int SafetyMargin { get; init; } = 3;

    public double BaselineMinutes { get; init; } = 60;
    public double PerCoreMinutes { get; init; } = 60;
    public double ComboMinutes { get; init; } = 60;
    public double FinalValidationMinutes { get; init; } = 120;

    public int MaxTrials { get; init; } = 600;
    public double MaxRuntimeHours { get; init; } = 400;
    public int MaxFailuresPerCore { get; init; } = 8;
    public int MaxSystemCrashes { get; init; } = 12;
    /// <summary>
    /// Die Zahl der Systemabstürze beendet den Lauf nicht. Bewusst nicht Teil der gespeicherten Konfiguration und ihres
    /// Prüfwerts: Ein mit Absturzgrenze begonnener Lauf lässt sich so ohne Grenze fortsetzen.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool NoCrashLimit { get; init; }
    /// <summary>
    /// Nur Abstieg: Vor dem Rundentest wird jeder abgesenkte Kern einzeln kurz vorgetestet (alle anderen auf dem bestätigten
    /// Wert). Wie <see cref="NoCrashLimit"/> nicht Teil der gespeicherten Konfiguration, damit ältere Läufe fortsetzbar bleiben.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool SingleCorePretest { get; init; }
    /// <summary>Geplante Dauer eines Vortests in Minuten (für Anzeige und Simulation).</summary>
    [System.Text.Json.Serialization.JsonIgnore] public double PretestMinutes { get; init; } = 2;
    public int MaxToolErrorRetries { get; init; } = 2;
    public int MaxInconclusiveRetriesPerCore { get; init; } = 2;

    /// <summary>
    /// Nur wenn die Zuordnung WHEA-APIC-ID -> SMU-Kern auf dem jeweiligen System nachgewiesen wurde, darf ein
    /// WHEA-Ereignis einem ANDEREN als dem gerade veränderten Kern zugeschrieben werden.
    /// </summary>
    public bool WheaApicMappingVerified { get; init; } = false;
    /// <summary>APIC-ID -> SMU-Kern. Leer = unbekannt.</summary>
    public Dictionary<int, int> ApicToCore { get; init; } = new();

    /// <summary>Reihenfolge der Kerne je Runde; leer = aufsteigend.</summary>
    public int[] CoreOrder { get; init; } = [];

    /// <summary>
    /// Kerne, die in diesem Lauf abgesenkt werden dürfen. Leer = alle. Alle anderen Kerne bleiben auf ihrem
    /// Startwert und werden nie Kandidat; sie laufen in Volllasttests nur mit.
    /// </summary>
    public int[] TunedCores { get; init; } = [];

    public bool IsTuned(int core) => TunedCores.Length == 0 || Array.IndexOf(TunedCores, core) >= 0;

    public IReadOnlyList<string> Validate()
    {
        var e = new List<string>();
        if (CoreCount is < 1 or > 32) e.Add("CoreCount muss zwischen 1 und 32 liegen.");
        if (FloorOffset < AbsoluteMinOffset) e.Add($"FloorOffset darf nicht unter {AbsoluteMinOffset} liegen.");
        if (ReferenceOffset > 0) e.Add("ReferenceOffset > 0 wird nicht unterstützt.");
        if (FloorOffset > ReferenceOffset) e.Add("FloorOffset muss <= ReferenceOffset sein.");
        if (StartOffset is { } start && (start > ReferenceOffset || start < FloorOffset))
            e.Add("StartOffset muss zwischen FloorOffset und ReferenceOffset liegen.");
        if (CoresPerCcd < 1) e.Add("CoresPerCcd muss >= 1 sein.");
        else if (StartOffsetPerCcd.Length != 0)
        {
            if (StartOffset is not null) e.Add("StartOffset und StartOffsetPerCcd schliessen sich aus.");
            if (CoreCount % CoresPerCcd != 0 || StartOffsetPerCcd.Length != CoreCount / CoresPerCcd)
                e.Add("StartOffsetPerCcd braucht genau einen Wert je CCD (CoreCount / CoresPerCcd).");
            if (StartOffsetPerCcd.Any(v => v > ReferenceOffset || v < FloorOffset))
                e.Add("Jeder Wert in StartOffsetPerCcd muss zwischen FloorOffset und ReferenceOffset liegen.");
        }
        if (CoarseStep is < 1 or > 10) e.Add("CoarseStep muss zwischen 1 und 10 liegen.");
        if (SafetyMargin is < 0 or > 20) e.Add("SafetyMargin muss zwischen 0 und 20 liegen.");
        foreach (var (n, v) in new[] { ("BaselineMinutes", BaselineMinutes), ("PerCoreMinutes", PerCoreMinutes),
                     ("ComboMinutes", ComboMinutes), ("FinalValidationMinutes", FinalValidationMinutes) })
            if (!(v > 0) || v > 24 * 60) e.Add($"{n} muss > 0 und <= 1440 sein.");
        if (Mode == SearchMode.Descent)
        {
            if (SafetyMargin != 0) e.Add("Im Abstiegsverfahren wird die Endprüfung mit den gefundenen Werten gefahren (SafetyMargin 0); die Reserve steht in RecommendedMargin.");
            if (FineStrategy != FineStrategy.TowardZeroFromFailure) e.Add("Das Abstiegsverfahren verwendet die Feinsuche TowardZeroFromFailure.");
        }
        if (MinGainMHz is < 0 or > 500) e.Add("MinGainMHz muss zwischen 0 und 500 liegen.");
        if (GainWindow is < 1 or > 20) e.Add("GainWindow muss zwischen 1 und 20 liegen.");
        if (MaxFinalRelaxations is < 0 or > 20) e.Add("MaxFinalRelaxations muss zwischen 0 und 20 liegen.");
        if (RecommendedMargin is < 0 or > 10) e.Add("RecommendedMargin muss zwischen 0 und 10 liegen.");
        if (MaxTrials < 1) e.Add("MaxTrials muss >= 1 sein.");
        if (!(MaxRuntimeHours > 0)) e.Add("MaxRuntimeHours muss > 0 sein.");
        if (MaxFailuresPerCore < 1) e.Add("MaxFailuresPerCore muss >= 1 sein.");
        if (MaxSystemCrashes < 0) e.Add("MaxSystemCrashes muss >= 0 sein.");
        if (MaxToolErrorRetries < 0) e.Add("MaxToolErrorRetries muss >= 0 sein.");
        if (MaxInconclusiveRetriesPerCore < 0) e.Add("MaxInconclusiveRetriesPerCore muss >= 0 sein.");
        if (CoreOrder.Length != 0 &&
            !CoreOrder.OrderBy(x => x).SequenceEqual(Enumerable.Range(0, CoreCount)))
            e.Add("CoreOrder muss jeden Kern genau einmal enthalten.");
        if (TunedCores.Any(c => c < 0 || c >= CoreCount) || TunedCores.Distinct().Count() != TunedCores.Length)
            e.Add("TunedCores darf nur vorhandene Kerne enthalten, jeden höchstens einmal.");
        if (ApicToCore.Values.Any(c => c < 0 || c >= CoreCount)) e.Add("ApicToCore verweist auf unbekannten Kern.");
        if (WheaApicMappingVerified && ApicToCore.Count == 0)
            e.Add("WheaApicMappingVerified=true erfordert eine ApicToCore-Tabelle.");
        return e;
    }

    public IEnumerable<int> OrderedCores() => CoreOrder.Length != 0 ? CoreOrder : Enumerable.Range(0, CoreCount);

    public int[] ReferenceVector() => Enumerable.Repeat(ReferenceOffset, CoreCount).ToArray();

    public int CcdOf(int core) => core / CoresPerCcd;

    /// <summary>Startwert eines Kerns: Wert seines CCD, sonst StartOffset, sonst ReferenceOffset.</summary>
    public int StartOffsetFor(int core) =>
        StartOffsetPerCcd.Length != 0 ? StartOffsetPerCcd[CcdOf(core)] : StartOffset ?? ReferenceOffset;

    public int[] StartVector() => Enumerable.Range(0, CoreCount).Select(StartOffsetFor).ToArray();

    [System.Text.Json.Serialization.JsonIgnore] public bool StartsAtReference => StartVector().All(v => v == ReferenceOffset);

    /// <summary>Lesbare Beschreibung des Startwerts für Bericht und Meldungen.</summary>
    public string DescribeStart() => StartOffsetPerCcd.Length != 0
        ? string.Join(", ", StartOffsetPerCcd.Select((v, i) => $"CCD{i} (Kerne {i * CoresPerCcd} bis {(i + 1) * CoresPerCcd - 1}): {v}"))
        : (StartOffset ?? ReferenceOffset).ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Stabiler Hash über alle Konfigurationswerte (kanonisches JSON, sortierte Schlüssel).</summary>
    public string Hash()
    {
        var canonical = this with { ApicToCore = new Dictionary<int, int>(ApicToCore.OrderBy(k => k.Key)) };
        var json = JsonSerializer.Serialize(canonical, Json.Options);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant();
    }
}
