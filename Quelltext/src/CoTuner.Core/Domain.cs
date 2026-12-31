using System.Text.Json;
using System.Text.Json.Serialization;

namespace CoTuner.Core;

public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static readonly JsonSerializerOptions Compact = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() },
    };
}

public enum TrialKind
{
    /// <summary>Kombinationstest am Referenzvektor vor jeder Änderung.</summary>
    Baseline,
    /// <summary>Genau ein Kern weicht vom bestätigten Vektor ab; Last auf diesem Kern.</summary>
    PerCore,
    /// <summary>Kombinationstest (All-Core und wechselnde Kerngruppen) des bestätigten Vektors.</summary>
    Combo,
    /// <summary>Kombinationstest einer Teilmenge zur Eingrenzung eines nicht zuordenbaren Fehlers.</summary>
    Isolation,
    /// <summary>Kombinationstest des Endergebnisses inklusive Reserve.</summary>
    FinalValidation,
    /// <summary>Gegentest nach zweimaligem Timeout: gleiches Lastprofil, aber nur bestätigte Werte.</summary>
    CounterTest,
    /// <summary>
    /// Kurzer Vortest: Genau ein Kern steht auf seinem neuen Wert, alle anderen auf dem bestätigten. Ein Fehler ist damit
    /// sofort diesem Kern zuzuordnen. Ein bestandener Vortest bestätigt nichts; das tut erst der volle Rundentest.
    /// </summary>
    PreTest,
}

public enum OutcomeKind
{
    Pass,
    /// <summary>Das Testprogramm meldet einen Rechenfehler.</summary>
    ComputeError,
    /// <summary>WHEA-Ereignis im Zeitfenster des Tests (auch korrigierte Fehler).</summary>
    WheaError,
    /// <summary>Testprozess unerwartet beendet.</summary>
    ProcessCrash,
    /// <summary>Test reagiert nicht mehr, Timeout.</summary>
    Hang,
    /// <summary>Systemabsturz, Neustart oder Stromverlust; wird erst beim Resume festgestellt.</summary>
    SystemCrash,
    /// <summary>Temperatur- oder anderer Schutzgrenzwert erreicht. Kein Stabilitätsergebnis.</summary>
    ThermalAbort,
    /// <summary>Fehler des Testwerkzeugs oder der Messkette. Kein Stabilitätsergebnis.</summary>
    ToolError,
}

/// <summary>Worauf sich die Zuordnung eines Fehlers zu einem Kern stützt.</summary>
public enum AttributionBasis
{
    /// <summary>Nur dieser Kern wich vom bestätigten Vektor ab.</summary>
    SingleVariable,
    /// <summary>WHEA-Ereignis mit nachgewiesener APIC-Zuordnung.</summary>
    WheaApic,
    /// <summary>Ergebnis der Gruppenhalbierung nach einem nicht zuordenbaren Fehler.</summary>
    Isolation,
    /// <summary>Rechenfehler eines Lastprozesses, der an eine Kerngruppe gebunden war, in der nur dieser Kern verändert war.</summary>
    LoadGroup,
}

public sealed record Observation(OutcomeKind Kind, double ElapsedMinutes, int? WheaApicId = null, string? Detail = null)
{
    /// <summary>
    /// Kerne, an die der fehlgeschlagene Lastprozess gebunden war; null = unbekannt oder alle. Nur bei einem
    /// Rechenfehler grenzt das den Verursacher ein: Gerechnet wurde ausschliesslich auf diesen Kernen.
    /// </summary>
    public int[]? SuspectCores { get; init; }
    /// <summary>
    /// Leistungsmessgrösse des Tests: mittlerer effektiver Takt aller Kerne unter Volllast in MHz; null = nicht gemessen.
    /// </summary>
    public double? PerformanceMHz { get; init; }
    /// <summary>Je Kern der effektive Takt bei geringer Last (siehe <see cref="LightLoadClock"/>); null = nicht gemessen.</summary>
    public double?[]? CoreLightMHz { get; init; }
    /// <summary>Je Kern der effektive Takt unter leichter Last (ein Thread, skalar); Messgrösse für die Taktgrenze. null = nicht gemessen.</summary>
    public double?[]? CoreTopMHz { get; init; }
    /// <summary>Testteil, in dem das Ergebnis entstand: "Aufwärmen", "Lastwechsel", "Leerlauf" oder "Volllast"; null = unbekannt.</summary>
    public string? Part { get; init; }
    /// <summary>Lastart des fehlgeschlagenen Lastprozesses: "schwere Last" oder "leichte Last"; null = unbekannt oder kein Lastprozess.</summary>
    public string? LoadKind { get; init; }
    public bool IsPass => Kind == OutcomeKind.Pass;
    /// <summary>Ergebnisse, die nichts über die Stabilität des Kandidaten aussagen.</summary>
    public bool IsInfrastructure => Kind is OutcomeKind.ThermalAbort or OutcomeKind.ToolError;
}

public sealed record TrialSpec
{
    public int Id { get; init; }
    public TrialKind Kind { get; init; }
    /// <summary>Nur PerCore: der veränderte Kern.</summary>
    public int? Core { get; init; }
    /// <summary>Nur PerCore: der Kandidatenwert.</summary>
    public int? Candidate { get; init; }
    /// <summary>Vollständiger CO-Vektor, der für diesen Test gesetzt wird.</summary>
    public int[] Vector { get; init; } = [];
    public double Minutes { get; init; }
    /// <summary>Nur Isolation: Kerne, die in diesem Test auf ihrem neuen Wert stehen.</summary>
    public int[] Subset { get; init; } = [];
    public double StartedAtMinutes { get; init; }
    /// <summary>Anteil des Tests, der als Leerlaufphase mit kurzem Aufwecken läuft (nur Phasen 2 und 3).</summary>
    public double IdleMinutes { get; init; }
}

public enum CoreStatus
{
    Active,
    /// <summary>Zwischen bestem bestandenen und erstem fehlgeschlagenen Wert liegt kein ungetesteter Wert mehr.</summary>
    Converged,
    /// <summary>Untergrenze ohne Fehler erreicht; die tatsächliche Grenze ist unbekannt.</summary>
    FloorReached,
    /// <summary>Suche für diesen Kern abgebrochen (Grund in StatusReason); Kern bleibt auf bestätigtem Wert.</summary>
    Parked,
}

public sealed class CoreState
{
    public int Core { get; set; }
    public CoreStatus Status { get; set; } = CoreStatus.Active;
    public string? StatusReason { get; set; }
    /// <summary>Bestätigter Wert; Bestandteil des bestätigten Vektors.</summary>
    public int Current { get; set; }
    public SortedSet<int> Passed { get; set; } = [];
    public SortedSet<int> Failed { get; set; } = [];
    public int Failures { get; set; }
    public int InconclusiveRetries { get; set; }
    /// <summary>Nur Descent: Takt des Kerns bei geringer Last je bestandener Runde, in der er gemessen wurde.</summary>
    public List<double> LightClock { get; set; } = [];

    /// <summary>Am wenigsten negativer fehlgeschlagener Wert. Alles gleich oder negativer gilt als instabil.</summary>
    [JsonIgnore] public int? FailBound => Failed.Count > 0 ? Failed.Max : null;

    /// <summary>Negativster bestandener Wert oberhalb der Fehlergrenze, sonst null.</summary>
    [JsonIgnore]
    public int? BestValidPass
    {
        get
        {
            var fb = FailBound;
            foreach (var p in Passed) // aufsteigend: negativster zuerst
                if (fb is null || p > fb) return p;
            return null;
        }
    }
}

public enum Phase { Baseline, Search, Isolation, FinalValidation, Done, Halted }

public enum HaltReason
{
    None,
    PreflightMismatch,
    BaselineUnstable,
    ReferenceUnstable,
    UnexplainedInstability,
    ReadbackMismatch,
    ThermalLimit,
    ToolError,
    SystemCrashLimit,
    FinalValidationFailed,
    /// <summary>Unerwarteter Fehler im Tool selbst; kein Stabilitätsergebnis.</summary>
    InternalError,
    /// <summary>Auch der Gegentest mit bestätigten Werten läuft in den Timeout; Ursache liegt vermutlich nicht im CO.</summary>
    TimeoutNotAttributable,
}

public sealed class IsolationState
{
    /// <summary>Im Kombinationstest bestätigter Vektor, von dem aus eingegrenzt wird.</summary>
    public int[] Base { get; set; } = [];
    /// <summary>Kerne, deren Änderung den Fehler verursacht haben kann.</summary>
    public List<int> Suspects { get; set; } = [];
    /// <summary>Worauf sich die Zuordnung stützt, wenn genau ein Verdächtiger übrig ist.</summary>
    public AttributionBasis Basis { get; set; } = AttributionBasis.Isolation;
}

/// <summary>Merker für die Timeout-Regel: derselbe Test darf einmal hängen, beim zweiten Mal folgt der Gegentest.</summary>
public sealed class TimeoutProbe
{
    public string Signature { get; set; } = "";
    public int Hangs { get; set; }
    public bool CounterTestPending { get; set; }
    public TrialSpec? Original { get; set; }
}

/// <summary>Meldungen für fortsetzbar unterbrochene Läufe: was geschah und was der Benutzer tun kann.</summary>
public static class PauseText
{
    private const string Again = "Kein Ergebnis, es wurde nichts zurückgenommen. Menüpunkt 3 wiederholt den Test. ";
    private const string Check = "Tritt es wieder auf: mit CO 0 im UEFI den Stabilitätstest (Menüpunkt 5) laufen lassen. Scheitert auch er, liegt die Ursache nicht an den gesuchten Werten, sondern zum Beispiel an RAM oder Kühlung.";
    public static string Hang(int trial, string test) => $"Test {trial} ({test}): Das Lastprogramm hat zweimal hintereinander nicht mehr reagiert. {Again}{Check}";
    public static string CounterTest(int trial, OutcomeKind kind) => $"Test {trial}: Auch der Gegentest mit bereits bestätigten Werten ist gescheitert ({(kind == OutcomeKind.Hang ? "Lastprogramm reagierte nicht" : kind switch { OutcomeKind.ComputeError => "Rechenfehler", OutcomeKind.SystemCrash => "Einfrieren oder Neustart", OutcomeKind.WheaError => "WHEA-Hardwarefehler", _ => "Lastprogramm abgestürzt" })}). {Again}{Check}";
    public static string Tool(int trial, int times, string? detail) => $"Test {trial}: Ein Hilfsprogramm oder die Messung hat {times}-mal hintereinander versagt ({detail}). {Again}Vorher den Rechner neu starten und mit Menüpunkt 9 die Programme prüfen.";
    public static string Error(int trial, Exception ex) => $"Test {trial}: Fehler im Programm oder in der Messung ({ex.GetType().Name}: {ex.Message}). {Again}Vorher den Rechner neu starten und mit Menüpunkt 9 die Programme prüfen.";
}

/// <summary>
/// Regel für Abstürze, bevor das Setzen der Testwerte bestätigt ist: Der Test hat nicht begonnen, also gibt es kein Ergebnis.
/// Derselbe Test wird wiederholt. Erst der dritte Absturz in Folge an derselben Stelle mit denselben Werten zählt als nicht
/// bestanden; sonst käme ein Lauf nicht weiter, dessen Werte den Rechner schon beim Setzen einfrieren lassen.
/// </summary>
public sealed class UnconfirmedStart
{
    public const int CountsAsFailureAt = 3;
    public const string Detail = "Absturz oder Neustart, bevor das Setzen der Testwerte bestätigt war";
    public string Signature { get; set; } = "";
    public int Crashes { get; set; }

    /// <summary>Zählt einen weiteren Absturz; bei anderen Werten oder einem anderen Test beginnt die Zählung neu.</summary>
    public static UnconfirmedStart Next(UnconfirmedStart? previous, string signature) =>
        new() { Signature = signature, Crashes = previous?.Signature == signature ? previous.Crashes + 1 : 1 };

    [JsonIgnore] public string Consequence => $"kein Stabilitätsergebnis, Test wird wiederholt (Absturz {Crashes} vor Testbeginn; erst der {CountsAsFailureAt}. in Folge mit denselben Werten zählt als Fehler)";
}

public sealed class TunerState
{
    public int SchemaVersion { get; set; } = 1;
    public string ConfigHash { get; set; } = "";
    public Phase Phase { get; set; } = Phase.Baseline;
    public HaltReason HaltReason { get; set; } = HaltReason.None;
    public string? HaltDetail { get; set; }
    /// <summary>Gesetzt, wenn der Lauf ohne Stabilitätsergebnis unterbrochen wurde (Temperaturgrenze, Abbruch durch den Benutzer). Der Lauf ist fortsetzbar.</summary>
    public string? PausedDetail { get; set; }
    /// <summary>Gesetzt, wenn die Suche auf Wunsch vorzeitig abgeschlossen wurde: was dabei übernommen wurde.</summary>
    public string? EarlyFinishNote { get; set; }
    /// <summary>Gesetzt, wenn dieser Stand aus einem anderen Lauf übernommen wurde: woher und was.</summary>
    public string? TakeoverNote { get; set; }
    /// <summary>Kerne, deren neuer Wert in dieser Runde den Vortest bestanden hat (noch nicht bestätigt).</summary>
    public List<int> PrePassed { get; set; } = [];
    public List<CoreState> Cores { get; set; } = [];
    /// <summary>Letzter Vektor, der einen Kombinationstest bestanden hat.</summary>
    public int[] Validated { get; set; } = [];
    public int Round { get; set; }
    public List<int> RoundQueue { get; set; } = [];
    public IsolationState? Isolation { get; set; }
    public TimeoutProbe? TimeoutProbe { get; set; }
    /// <summary>Laufender, noch nicht ausgewerteter Test. Nach einem Absturz ist er hier noch eingetragen.</summary>
    public TrialSpec? InFlight { get; set; }
    /// <summary>Ob das Setzen der Werte des laufenden Tests durch Zurücklesen bestätigt ist; null bei Ständen vor 0.29.0.</summary>
    public bool? InFlightWritten { get; set; }
    /// <summary>Abstürze in Folge, bevor derselbe Test beginnen konnte.</summary>
    public UnconfirmedStart? UnconfirmedStart { get; set; }
    public int NextTrialId { get; set; } = 1;
    public int TrialsRun { get; set; }
    public int SystemCrashes { get; set; }
    public int ToolErrorRetries { get; set; }
    public double ElapsedMinutes { get; set; }
    public bool BudgetExhausted { get; set; }
    /// <summary>Nur Descent: Zahl der Rücknahmen nach einer nicht bestandenen Endprüfung.</summary>
    public int FinalRelaxations { get; set; }
    /// <summary>Nur Descent: Leistungsmessgrösse jeder bestandenen Runde in der Reihenfolge der Runden.</summary>
    public List<double> RoundPerformance { get; set; } = [];
    /// <summary>Nur Descent: Für mindestens einen Kern endete der Abstieg, weil sein Takt nicht mehr gestiegen ist.</summary>
    public bool StoppedForNoGain { get; set; }
    /// <summary>Jeder Test ohne "bestanden", in der Reihenfolge des Auftretens, mit Einstellungen und Folge.</summary>
    public List<FailureRecord> Failures { get; set; } = [];
    /// <summary>Endergebnis inklusive Reserve; nur gesetzt, wenn die Endvalidierung bestanden wurde.</summary>
    public int[]? FinalOffsets { get; set; }

    public int[] ConfirmedVector() => Cores.Select(c => c.Current).ToArray();

    public static TunerState Create(TunerConfig cfg) => cfg.Mode == SearchMode.Descent ? CreateDescent(cfg) : new()
    {
        ConfigHash = cfg.Hash(),
        Cores = Enumerable.Range(0, cfg.CoreCount)
            .Select(i => new CoreState
            {
                Core = i, Current = cfg.StartOffsetFor(i),
                Status = cfg.IsTuned(i) ? CoreStatus.Active : CoreStatus.Parked,
                StatusReason = cfg.IsTuned(i) ? null : "nicht Teil dieses Laufs",
            }).ToList(),
        Validated = cfg.StartVector(),
    };

    /// <summary>
    /// Abstieg: Bestätigt ist zu Beginn nur der Rückfallwert. Die Startwerte je CCD stehen als erster,
    /// noch ungeprüfter Stand in <see cref="CoreState.Current"/> und müssen die erste Runde bestehen.
    /// </summary>
    private static TunerState CreateDescent(TunerConfig cfg) => new()
    {
        ConfigHash = cfg.Hash(),
        Phase = Phase.Search,
        Cores = Enumerable.Range(0, cfg.CoreCount)
            .Select(i => new CoreState
            {
                Core = i, Current = cfg.IsTuned(i) ? cfg.StartOffsetFor(i) : cfg.ReferenceOffset,
                Passed = [cfg.ReferenceOffset],
                Status = cfg.IsTuned(i) ? CoreStatus.Active : CoreStatus.Parked,
                StatusReason = cfg.IsTuned(i) ? null : "nicht Teil dieses Laufs",
            }).ToList(),
        Validated = cfg.ReferenceVector(),
    };
}

/// <summary>
/// Ein Test, der nicht bestanden wurde: wo im Ablauf, mit welchen Einstellungen, mit welchem Fehlerbild, an welchen
/// Kernen der fehlgeschlagene Lastprozess rechnete (falls bekannt) und was das Programm daraus gemacht hat.
/// </summary>
public sealed record FailureRecord(string Phase, int Trial, string Test, OutcomeKind Outcome, int[] Co, int[]? Shaper, int? BoostLimitMHz,
    int[]? SuspectCores, string? Detail, string Consequence)
{
    /// <summary>Kein Stabilitätsergebnis: Spätere Befunde einer Eingrenzung gehören nicht zu diesem Eintrag.</summary>
    public bool NoResult { get; init; }
}

/// <summary>Strukturiertes Ereignis für das Protokoll.</summary>
public sealed record TunerEvent(string Type, IReadOnlyDictionary<string, object?> Data);
