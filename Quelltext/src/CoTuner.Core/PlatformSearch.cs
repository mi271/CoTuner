using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CoTuner.Core;

/// <summary>Taktgrenze (MHz, global) und Curve Shaper (ein Wert je Bereich, global, negativ = weniger Spannung).</summary>
public sealed record PlatformSettings(int BoostLimitMHz, int[] Shaper)
{
    public bool SameAs(PlatformSettings other) => BoostLimitMHz == other.BoostLimitMHz && Shaper.SequenceEqual(other.Shaper);
}

/// <summary>
/// Einziger Weg zu Taktgrenze und Curve Shaper. Es gibt ausschließlich die nachgebildete Implementierung
/// in CoTuner.Simulation. Der Schreibweg zur echten CPU liegt getrennt in CoTuner.Zen (ZenPlatformPort).
/// </summary>
public interface IPlatformPort
{
    PlatformSettings Read();
    void Write(PlatformSettings settings);
    /// <summary>
    /// Nennt dem Schreibweg den Ausgangszustand des Laufs (beim Start gelesen und gespeichert). Die Taktgrenze lässt sich danach
    /// nur zwischen diesem Wert und <see cref="PlatformConfig.HardMaxBoostRaiseMHz"/> MHz darüber schreiben.
    /// </summary>
    void Anchor(PlatformSettings start) { }
}

public interface IStateStore<T> where T : class
{
    T? Load();
    void Save(T state);
}

public sealed class InMemoryStateStore<T> : IStateStore<T> where T : class
{
    private string? _json;
    public T? Load() => _json is null ? null : JsonSerializer.Deserialize<T>(_json, Json.Options);
    public void Save(T state) => _json = JsonSerializer.Serialize(state, Json.Options);
}

/// <summary>Zustand als JSON-Datei, atomar ersetzt und bis auf den Datenträger geschrieben (wie <see cref="FileCheckpointStore"/>).</summary>
public sealed class FileStateStore<T>(string path) : IStateStore<T> where T : class
{
    public T? Load()
    {
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json.Options) ?? throw new JsonException("leer");
        }
        catch (JsonException ex)
        {
            throw new TunerStartException($"Checkpoint '{path}' ist nicht lesbar ({ex.Message}). Manuelle Prüfung nötig.");
        }
    }

    public void Save(T state)
    {
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(JsonSerializer.SerializeToUtf8Bytes(state, Json.Options));
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }
}

/// <summary>Einstellungen der Phasen 2 (Curve Shaper) und 3 (Taktgrenze mit CO-Nachtest).</summary>
public sealed record PlatformConfig
{
    /// <summary>Ergebnis der Phase 1: bestätigter CO-Wert je Kern.</summary>
    public int[] StartCo { get; init; } = [];
    public int CoReference { get; init; } = 0;
    /// <summary>Schrittweite im Curve Shaper (Punkte ins Negative).</summary>
    public int ShaperStep { get; init; } = 1;
    /// <summary>
    /// Erster Schritt eines Bereichs. Nach Phase 1 steht CO schon an der Grenze; scheitert der kleine erste Schritt, ist der
    /// Bereich mit einem Test erledigt. Erst danach geht es mit <see cref="ShaperStep"/> weiter.
    /// </summary>
    public int ShaperFirstStep { get; init; } = 1;
    /// <summary>
    /// Erster Bereich, der abgesenkt wird. Die Bereiche davor (niedriger Takt) bleiben auf ihrem Startwert und werden nur nach
    /// einem Einfrieren im Leerlauf angehoben: Das Gewinnkriterium misst Takt unter Last und kann dort nichts zeigen.
    /// </summary>
    public int ShaperFirstRegion { get; init; }
    /// <summary>Tiefster zulässiger Wert je Bereich. ZenStates-Core begrenzt Curve-Shaper-Werte auf -50 bis +30.</summary>
    public int ShaperFloor { get; init; } = -50;
    public int BoostStepMHz { get; init; } = 25;
    /// <summary>Höchste Anhebung über den beim Start gelesenen Wert. Das UEFI bietet höchstens +200 MHz an.</summary>
    public int MaxBoostRaiseMHz { get; init; } = 200;
    public double Minutes { get; init; } = 10;
    public double FinalMinutes { get; init; } = 60;
    /// <summary>Mindestgewinn in MHz; darunter gilt ein Schritt als nutzlos. 0 schaltet die Regel ab.</summary>
    public double MinGainMHz { get; init; } = 5;
    /// <summary>Gewinnschwelle der Phase 3 (Takt unter leichter Last, Mittel je CCD); null = wie <see cref="MinGainMHz"/>, 0 = Gewinn wird nicht bewertet.</summary>
    public double? BoostMinGainMHz { get; init; }
    public int GainWindow { get; init; } = 3;
    /// <summary>
    /// Die Absenkung eines Curve-Shaper-Bereichs endet nicht wegen fehlenden Taktgewinns, sondern erst an einem Fehler oder an
    /// der Untergrenze. Die Taktgrenze (Phase 3) und der Anhebungsversuch behalten ihre Regel. Nicht Teil des Prüfwerts.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool NoGainStop { get; init; }
    /// <summary>Wie viele CO-Punkte ein Kern je Taktschritt zurückgenommen werden darf, bevor der Schritt verworfen wird.</summary>
    public int MaxCoRelaxPerCore { get; init; } = 2;
    public int MaxSystemCrashes { get; init; } = 6;
    /// <summary>Die Zahl der Systemabstürze beendet den Lauf nicht. Nicht Teil der gespeicherten Konfiguration und ihres Prüfwerts.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool NoCrashLimit { get; init; }
    public int MaxFinalRelaxations { get; init; } = 5;
    /// <summary>
    /// Die Zahl der Rücknahmen in Eingangstest und Schlussprüfung beendet den Lauf nicht. Im Eingangstest gehen die CO-Werte
    /// schrittweise zurück, in der Schlussprüfung nach Taktgrenze und Curve Shaper; Schluss ist erst beim Rückfallwert.
    /// Nicht Teil des Prüfwerts.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool NoFinalRelaxationLimit { get; init; }
    /// <summary>
    /// Ergebnisse ohne klare Aussage (Lastprogramm hängt wiederholt, Gegentest mit bestätigten Werten scheitert, Hilfsprogramm
    /// oder Messung versagt wiederholt) unterbrechen den Lauf fortsetzbar, statt ihn zu beenden; Werte ändern sich dadurch
    /// nie. Nicht Teil des Prüfwerts.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool PauseWhenUnclear { get; init; }
    /// <summary>Wie oft ein Test ohne Stabilitätsergebnis (Fehler des Testwerkzeugs) unverändert wiederholt wird.</summary>
    public int MaxToolErrorRetries { get; init; } = 2;
    /// <summary>Nummer des ersten Tests; im Suchlauf schließt sie an Phase 1 an, damit Protokolldateien eindeutig bleiben.</summary>
    public int FirstTrialId { get; init; } = 1;
    /// <summary>Leerlaufanteil je Test und in der Schlussprüfung (Leerlauf mit kurzem Aufwecken).</summary>
    public double IdleMinutes { get; init; } = 2;
    public double FinalIdleMinutes { get; init; } = 15;
    /// <summary>Anhebung der beiden unteren Taktbereiche nach einem Einfrieren im Leerlauf, in Punkten.</summary>
    public int IdleShaperStep { get; init; } = 3;
    /// <summary>Höchster positiver Curve-Shaper-Wert der beiden unteren Taktbereiche.</summary>
    public int IdleShaperCeiling { get; init; } = HardIdleShaperCeiling;
    /// <summary>
    /// Obergrenze für positive Curve-Shaper-Werte. Die Bibliothek ließe bis +30 zu. Hier bewusst die Hälfte: Positive Werte
    /// dienen nur dazu, einen Teil der CO-Absenkung im Leerlauf zurückzunehmen, nie dazu, über die Werksspannung zu gehen.
    /// </summary>
    public const int HardIdleShaperCeiling = 15;
    /// <summary>Taktbereiche, die als Leerlaufbereiche behandelt werden (Minimum und Niedrig). ANNAHME, siehe Dokumentation.</summary>
    public const int IdleRegions = 2;
    /// <summary>Wie oft nach einem Einfrieren im Leerlauf alle CO-Werte um einen Punkt zurückgenommen werden, wenn der Curve Shaper nichts mehr hergibt.</summary>
    public int MaxIdleCoReliefs { get; init; } = 3;

    /// <summary>
    /// Höchster Wert, auf den die unteren Taktbereiche angehoben werden dürfen: Curve Shaper plus CO bleibt für jeden Kern
    /// höchstens 0, auch wenn Phase 3 den CO eines Kerns noch zurücknimmt. Kein Kern erhält dadurch mehr Spannung als ab Werk
    /// (unter der Annahme, dass sich CO und Curve Shaper addieren).
    /// </summary>
    /// <summary>
    /// Anhebung des Curve Shapers für Kerne, die in Phase 1 nur durch ein Einfrieren gebremst wurden; null = kein solcher
    /// Schritt. Ohne diesen Eintrag ist die Konfiguration (und ihr Prüfwert) dieselbe wie vor Einführung des Schritts.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PlatformLift? Lift { get; init; }

    /// <summary>Höchster Wert, auf den der Taktbereich Maximum angehoben werden darf. Bewusst eng: nur für den Anhebungsversuch.</summary>
    public const int HardMaxRegionLift = 3;

    /// <summary>
    /// Verfahren ab 0.30.0: Die lange Endprüfung läuft hier statt in der CO-Suche. Scheitert sie, wird zuerst der Curve Shaper
    /// angehoben (Absturz im Leerlauf: Minimum und Niedrig; Absturz beim Aufwärmen oder im Lastwechsel: Maximum), erst danach
    /// geht CO zurück. Das Absenken über den Curve Shaper und der Anhebungsversuch entfallen. Nicht Teil des Prüfwerts.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool Stabilize { get; init; }
    /// <summary>Höchster Wert des Taktbereichs Maximum beim Stabilisieren. Einzige Stelle, an der diese Grenze steht.</summary>
    public const int HardTopLiftCeiling = 6;
    [System.Text.Json.Serialization.JsonIgnore] public int TopLiftCeiling { get; init; } = HardTopLiftCeiling;
    /// <summary>Anhebung des Taktbereichs Maximum je Fehlschlag, in Punkten.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public int TopLiftStep { get; init; } = 2;
    /// <summary>Anhebungen, mit denen ein aus einem früheren Lauf übernommener Stand beginnt (dort sind die Abstürze schon belegt).</summary>
    [System.Text.Json.Serialization.JsonIgnore] public int InitialTopLift { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public int InitialIdleLift { get; init; }
    /// <summary>So viele Punkte darf "CO tiefer versuchen" höchstens unter das Ergebnis der CO-Suche gehen.</summary>
    public const int MaxDeepenDepth = 10;
    /// <summary>Untergrenze des Laufs für CO; "CO tiefer versuchen" unterschreitet sie nicht.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public int CoFloor { get; init; } = HardCoFloor;
    /// <summary>Tiefster CO-Wert, den "CO tiefer versuchen" für diesen Kern prüfen darf.</summary>
    public int DeepenFloor(int core) => Math.Min(StartCo[core], Math.Max(Math.Max(HardCoFloor, CoFloor), StartCo[core] - MaxDeepenDepth));

    public int IdleCap => StartCo.Length == 0 ? 0 : Math.Max(0, Math.Min(Math.Min(IdleShaperCeiling, HardIdleShaperCeiling), CoReference - StartCo.Max() - MaxCoRelaxPerCore));

    public const int HardCoFloor = -50;
    public const int HardShaperFloor = -50;
    /// <summary>Anzahl der CCDs, für die Mittelung des Takts je CCD. Nicht Teil des Prüfwerts.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public int CcdCount { get; init; } = 2;
    public const int HardMaxBoostRaiseMHz = 200;
    /// <summary>
    /// Höchste Taktgrenze, die das Programm je schreibt, gleich auf welchem Prozessor (bis 0.33.0 die feste Obergrenze 5750 + 200).
    /// </summary>
    public const int HardBoostCeilingMHz = 5950;
    /// <summary>Darunter gilt eine gelesene Taktgrenze nicht als plausibel für einen Ryzen 9000.</summary>
    public const int HardBoostFloorMHz = 4500;
    public const int BoostGridMHz = 25;

    /// <summary>
    /// Ob eine beim Start gelesene Taktgrenze als Ausgangswert taugt: im plausiblen Bereich und im 25-MHz-Raster. Der Wert ist
    /// je Modell verschieden; das Programm kennt keine Tabelle dafür, sondern arbeitet mit dem, was die CPU meldet.
    /// </summary>
    public static bool IsBoostStartPlausible(int mhz) => mhz is >= HardBoostFloorMHz and <= HardBoostCeilingMHz && mhz % BoostGridMHz == 0;

    /// <summary>Ob sich <paramref name="mhz"/> schreiben lässt, wenn der Lauf mit <paramref name="startMHz"/> begonnen hat.</summary>
    public static bool IsBoostAllowed(int mhz, int startMHz) =>
        IsBoostStartPlausible(startMHz) && mhz >= startMHz && mhz <= Math.Min(startMHz + HardMaxBoostRaiseMHz, HardBoostCeilingMHz) && mhz % BoostGridMHz == 0;

    public IReadOnlyList<string> Validate()
    {
        var e = new List<string>();
        if (StartCo.Length == 0) e.Add("StartCo fehlt.");
        if (StartCo.Any(v => v < HardCoFloor || v > CoReference)) e.Add($"StartCo außerhalb [{HardCoFloor}, {CoReference}].");
        if (ShaperStep is < 1 or > 5) e.Add("ShaperStep außerhalb 1..5.");
        if (ShaperFirstStep is < 1 or > 5) e.Add("ShaperFirstStep außerhalb 1..5.");
        if (ShaperFirstRegion is < 0 or > 5) e.Add("ShaperFirstRegion außerhalb 0..5.");
        if (ShaperFloor < HardShaperFloor || ShaperFloor > 0) e.Add($"ShaperFloor außerhalb [{HardShaperFloor}, 0].");
        if (BoostStepMHz is < 0 or > 100) e.Add("BoostStepMHz außerhalb 0..100.");
        if (MaxBoostRaiseMHz is < 0 or > HardMaxBoostRaiseMHz) e.Add($"MaxBoostRaiseMHz außerhalb 0..{HardMaxBoostRaiseMHz}.");
        if (Minutes <= 0 || FinalMinutes <= 0) e.Add("Testdauer muss positiv sein.");
        if (MinGainMHz < 0 || GainWindow < 1) e.Add("Ungültige Gewinnregel.");
        if (MaxCoRelaxPerCore is < 0 or > 5) e.Add("MaxCoRelaxPerCore außerhalb 0..5.");
        if (IdleMinutes < 0 || IdleMinutes > Minutes / 2 || FinalIdleMinutes < 0 || FinalIdleMinutes > FinalMinutes / 2) e.Add("Leerlaufanteil höchstens die Hälfte der Testdauer.");
        if (IdleShaperStep is < 1 or > 5) e.Add("IdleShaperStep außerhalb 1..5.");
        if (IdleShaperCeiling is < 0 or > HardIdleShaperCeiling) e.Add($"IdleShaperCeiling außerhalb 0..{HardIdleShaperCeiling}.");
        if (TopLiftCeiling is < 0 or > HardTopLiftCeiling) e.Add($"TopLiftCeiling außerhalb 0..{HardTopLiftCeiling}.");
        if (TopLiftStep is < 1 or > 3) e.Add("TopLiftStep außerhalb 1..3.");
        if (InitialTopLift < 0 || InitialTopLift > TopLiftCeiling || InitialIdleLift < 0 || InitialIdleLift > HardIdleShaperCeiling) e.Add("Übernommene Anhebung außerhalb des zulässigen Rahmens.");
        if (Lift is { } lift)
        {
            if (Stabilize) e.Add("Der Anhebungsversuch gehört zum früheren Verfahren und ist mit dem Stabilisieren nicht kombinierbar.");
            if (lift.Points is < 1 or > HardMaxRegionLift) e.Add($"Lift.Points außerhalb 1..{HardMaxRegionLift}.");
            if (lift.Cores.Length == 0 || lift.ProbeCo.Length != StartCo.Length) e.Add("Lift: Kerne oder Testwerte fehlen.");
            else
                for (var i = 0; i < StartCo.Length; i++)
                {
                    var braked = lift.Cores.Contains(i);
                    // Nur die gebremsten Kerne dürfen tiefer, und nur bis zu dem Wert, an dem sie in Phase 1 gescheitert sind.
                    if (!braked && lift.ProbeCo[i] != StartCo[i]) e.Add($"Lift: Kern {i} ist nicht gebremst und darf nicht vom Ergebnis der Phase 1 abweichen.");
                    if (braked && (lift.ProbeCo[i] >= StartCo[i] || lift.ProbeCo[i] < StartCo[i] - PlatformLift.MaxDepth || lift.ProbeCo[i] < HardCoFloor))
                        e.Add($"Lift: Testwert für Kern {i} außerhalb [{StartCo[i] - PlatformLift.MaxDepth}, {StartCo[i] - 1}].");
                }
        }
        return e;
    }

    public string Hash() =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(this, Json.Compact)))).ToLowerInvariant();
}

/// <summary>
/// Anhebungsversuch nach der CO-Suche. <see cref="Cores"/> sind die Kerne, deren tieferer CO-Wert in Phase 1 nur an einem
/// Einfrieren oder Neustart gescheitert ist; <see cref="ProbeCo"/> ist das Ergebnis der Phase 1, bei diesen Kernen ersetzt
/// durch den gescheiterten Wert. <see cref="Points"/> ist die Anhebung des Curve Shapers in Punkten.
/// </summary>
public sealed record PlatformLift(int[] Cores, int[] ProbeCo, int Points = 3)
{
    /// <summary>So viele Punkte darf der Testwert höchstens unter dem Ergebnis der Phase 1 liegen (ein 2er-Schritt).</summary>
    public const int MaxDepth = 2;

    /// <summary>
    /// Leitet den Anhebungsversuch aus dem Ergebnis der Phase 1 ab. Ein Kern gilt als gebremst, wenn der Wert direkt unter
    /// seinem Ergebnis in Phase 1 geprüft wurde und laut Fehlerliste an einem Einfrieren oder Neustart gescheitert ist
    /// (nicht an einem Rechenfehler). Liefert null, wenn es keinen solchen Kern gibt. Liest nur den gespeicherten Stand.
    /// </summary>
    public static PlatformLift? From(TunerState state, int[] phaseOne, int points = 3)
    {
        var crashed = new Dictionary<int, HashSet<int>>();
        var other = new Dictionary<int, HashSet<int>>();
        foreach (var f in state.Failures)
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(f.Consequence, @"Kern (\d+): ((?:-?\d+ ?)+) gilt als nicht stabil"))
            {
                var core = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                var target = f.Outcome == OutcomeKind.SystemCrash ? crashed : other;
                if (!target.TryGetValue(core, out var set)) target[core] = set = [];
                foreach (var v in m.Groups[2].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)) set.Add(int.Parse(v, CultureInfo.InvariantCulture));
            }
        var probe = (int[])phaseOne.Clone();
        var cores = new List<int>();
        foreach (var c in state.Cores)
        {
            if (c.Core < 0 || c.Core >= phaseOne.Length) continue;
            // Der am wenigsten negative gescheiterte Wert, höchstens MaxDepth unter dem Ergebnis. Nach einem vorzeitigen
            // Abschluss kann der Wert dazwischen ungeprüft sein; versucht wird dann der Wert, der tatsächlich eingefroren ist.
            if (c.FailBound is not { } below || below >= phaseOne[c.Core] || below < phaseOne[c.Core] - MaxDepth) continue;
            if (below < PlatformConfig.HardCoFloor) continue;
            if (!crashed.TryGetValue(c.Core, out var set) || !set.Contains(below)) continue;
            if (other.TryGetValue(c.Core, out var hard) && hard.Contains(below)) continue;
            probe[c.Core] = below;
            cores.Add(c.Core);
        }
        return cores.Count == 0 ? null : new PlatformLift([.. cores], probe, points);
    }
}

public enum PlatformPhase { Baseline, Shaper, Boost, Final, Done, Halted, Lift, Stabilize, Trim, Deepen }

/// <summary>Folgeschritt, den der Benutzer für einen abgeschlossenen Lauf wählt.</summary>
public enum PlatformRequest { None, Deepen, Boost }

public enum PlatformTrialKind { Baseline, Shaper, Boost, Final, Lift, Stabilize, Trim, Deepen }

public sealed record PlatformTrial
{
    public int Id { get; init; }
    public PlatformTrialKind Kind { get; init; }
    public int[] Co { get; init; } = [];
    public int[] Shaper { get; init; } = [];
    public int BoostLimitMHz { get; init; }
    /// <summary>Nur Phase 2: der veränderte Bereich.</summary>
    public int? Region { get; init; }
    public double Minutes { get; init; }
    public double StartedAtMinutes { get; init; }
    public PlatformSettings Settings => new(BoostLimitMHz, Shaper);
}

public sealed record PlatformHistoryEntry(int Trial, PlatformTrialKind Kind, int? Region, int[] Shaper, int BoostLimitMHz, int[] Co,
    OutcomeKind Outcome, double? FullLoadMHz, double? LightLoadMHz, string Decision)
{
    /// <summary>Kerne, an die der fehlgeschlagene Lastprozess gebunden war; null = unbekannt.</summary>
    public int[]? SuspectCores { get; init; }
    public string? Detail { get; init; }
    /// <summary>Mittlerer Takt unter leichter Last je CCD; null = nicht gemessen.</summary>
    public double?[]? TopMHzPerCcd { get; init; }
}

public sealed class PlatformState
{
    public int SchemaVersion { get; set; } = 1;
    public string ConfigHash { get; set; } = "";
    /// <summary>Anzahl der CCDs laut Konfiguration; wird bei jedem Start gesetzt und nicht gespeichert.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public int CcdCount { get; set; } = 2;
    public PlatformPhase Phase { get; set; } = PlatformPhase.Baseline;
    public string? HaltDetail { get; set; }
    /// <summary>Gesetzt, wenn der Lauf ohne Stabilitätsergebnis unterbrochen wurde (Temperaturgrenze, Abbruch durch den Benutzer). Fortsetzbar.</summary>
    public string? PausedDetail { get; set; }
    /// <summary>Wie oft die unteren Taktbereiche des Curve Shapers nach einem Einfrieren im Leerlauf angehoben wurden.</summary>
    public int IdleReliefs { get; set; }
    /// <summary>Curve-Shaper-Werte vor einer Anhebung nach einem Einfrieren im Leerlauf, solange die CPU sie noch nicht angenommen hat.</summary>
    public int[]? IdleRaiseFrom { get; set; }
    /// <summary>Die CPU hat eine solche Anhebung nicht angenommen: Der Leerlauf wird danach nur noch über CO entschärft.</summary>
    public bool IdleRaiseRefused { get; set; }
    /// <summary>Test, in dem das Lastprogramm zuletzt nicht mehr reagierte; hängt derselbe Test gleich noch einmal, wird der Lauf unterbrochen.</summary>
    public string? HungTest { get; set; }
    /// <summary>Wie oft nach einem Einfrieren im Leerlauf alle CO-Werte um einen Punkt zurückgenommen wurden (wenn der Curve Shaper ausgeschöpft war).</summary>
    public int IdleCoReliefs { get; set; }
    /// <summary>Takt unter leichter Last je CCD beim letzten bestandenen Test; Messgröße für die Taktgrenze.</summary>
    public double?[]? LastTopMHz { get; set; }
    /// <summary>Takt unter leichter Last je CCD vor dem ersten Schritt der Phase 3.</summary>
    public double?[]? BoostBaseTopMHz { get; set; }
    /// <summary>Bestätigter Stand. Nur diese Werte stehen zwischen zwei Tests auf der CPU.</summary>
    public int[] Co { get; set; } = [];
    public int[] Shaper { get; set; } = [];
    public int BoostLimitMHz { get; set; }
    /// <summary>Beim Start gelesene Werte; dorthin kehrt jeder Lauf am Ende zurück.</summary>
    public int[] ShaperStart { get; set; } = [];
    public int BoostStartMHz { get; set; }
    public int Region { get; set; }
    public string?[] RegionResult { get; set; } = [];
    /// <summary>Leistungswert je bestandenem Schritt des aktuellen Bereichs, beginnend mit dem Wert davor.</summary>
    public List<double> RegionScores { get; set; } = [];
    public List<int> RegionValues { get; set; } = [];
    /// <summary>Wert des aktuellen Bereichs, der nach einem größeren Schritt fehlgeschlagen ist; der Wert dazwischen wird noch geprüft.</summary>
    public int? RegionFailAt { get; set; }
    /// <summary>Taktregel beim letzten Start dieses Laufs (true = weitersuchen); null bei Läufen älterer Programmstände.</summary>
    public bool? LastNoGainStop { get; set; }
    /// <summary>Phase 3: CO-Vektor mit zurückgenommenen Kernen, der mit dem nächsten Taktschritt geprüft wird.</summary>
    public int[]? CoTrial { get; set; }
    public int[] RelaxUsed { get; set; } = [];
    public string? BoostResult { get; set; }
    public double? LastFullMHz { get; set; }
    public double? LastLightMHz { get; set; }
    /// <summary>Anhebungsversuch: 0 = untere Taktbereiche stehen an, 1 = Maximum steht an, 2 = erledigt.</summary>
    public int LiftStage { get; set; }
    /// <summary>Je Versuch eine Zeile für den Bericht.</summary>
    public List<string> LiftNotes { get; set; } = [];
    /// <summary>Der behaltene Versuch (0 = untere Taktbereiche, 1 = Maximum), null = keiner.</summary>
    public int? LiftKept { get; set; }
    /// <summary>Verfahren, mit dem dieser Stand begonnen wurde: 0 = bis 0.29 (Curve Shaper absenken), 2 = ab 0.30.0 (Stabilisieren).</summary>
    public int Procedure { get; set; }
    /// <summary>Wie oft der Taktbereich Maximum nach einem Absturz unter wechselnder Last angehoben wurde.</summary>
    public int TopReliefs { get; set; }
    /// <summary>Die CPU hat eine Anhebung des Taktbereichs Maximum nicht angenommen: danach geht nur noch CO zurück.</summary>
    public bool TopRaiseRefused { get; set; }
    /// <summary>Der Versuch, den Taktbereich Maximum nach bestandener Prüfung einen Punkt zurückzunehmen, ist erledigt.</summary>
    public bool TrimDone { get; set; }
    /// <summary>Letzter Stand, der die lange Prüfung bestanden hat; null, solange keiner bestanden hat.</summary>
    public int[]? PassedCo { get; set; }
    public int[]? PassedShaper { get; set; }
    public int? PassedBoostMHz { get; set; }
    /// <summary>"CO tiefer versuchen": Werte des anstehenden Tests.</summary>
    public int[]? DeepenCo { get; set; }
    public int[]? DeepenShaper { get; set; }
    /// <summary>Kerne, die bei "CO tiefer versuchen" nicht weiter sinken, weil der Rechner beim Aufwecken dieses Kerns eingefroren ist.</summary>
    public List<int> DeepenFixed { get; set; } = [];
    /// <summary>Je Schritt des Stabilisierens und der Folgeschritte eine Zeile für den Bericht.</summary>
    public List<string> StepNotes { get; set; } = [];
    public PlatformTrial? InFlight { get; set; }
    /// <summary>Ob das Setzen der Werte des laufenden Tests durch Zurücklesen bestätigt ist; null bei Ständen vor 0.29.0.</summary>
    public bool? InFlightWritten { get; set; }
    /// <summary>Abstürze in Folge, bevor derselbe Test beginnen konnte.</summary>
    public UnconfirmedStart? UnconfirmedStart { get; set; }
    public int NextTrialId { get; set; } = 1;
    public int TrialsRun { get; set; }
    public int SystemCrashes { get; set; }
    public int FinalRelaxations { get; set; }
    public int ToolErrorRetries { get; set; }
    public double ElapsedMinutes { get; set; }
    public List<PlatformHistoryEntry> History { get; set; } = [];
    /// <summary>Was beim Fortsetzen tatsächlich auf der CPU vorgefunden wurde, je Fortsetzen ein Eintrag.</summary>
    public List<string> ResumeNotes { get; set; } = [];

    public PlatformSettings Validated => new(BoostLimitMHz, (int[])Shaper.Clone());
    public PlatformSettings Initial => new(BoostStartMHz, (int[])ShaperStart.Clone());
}

/// <summary>Letzte Prüfung vor jedem Schreibzugriff der Phasen 2 und 3, unabhängig von der Entscheidungslogik.</summary>
public static class PlatformGuard
{
    public static void Check(int[] co, PlatformSettings s, PlatformState state, PlatformConfig cfg)
    {
        if (co.Length != cfg.StartCo.Length) throw new GuardViolationException("CO-Vektor hat die falsche Länge.");
        for (var i = 0; i < co.Length; i++)
        {
            // In diesen Phasen wird CO nie tiefer gesetzt als das Ergebnis der Phase 1. Einzige Ausnahme: der Anhebungsversuch
            // für die dort genannten Kerne, und nur bis zu dem Wert, an dem sie in Phase 1 gescheitert sind.
            // Ab 0.30.0 zusätzlich: "CO tiefer versuchen", begrenzt auf wenige Punkte unter dem Ergebnis der CO-Suche.
            var floor = cfg.Stabilize ? cfg.DeepenFloor(i)
                : cfg.Lift is { } lift && lift.Cores.Contains(i) && i < lift.ProbeCo.Length
                ? Math.Max(Math.Min(cfg.StartCo[i], lift.ProbeCo[i]), Math.Max(cfg.StartCo[i] - PlatformLift.MaxDepth, PlatformConfig.HardCoFloor)) : cfg.StartCo[i];
            if (co[i] < floor || co[i] > cfg.CoReference)
                throw new GuardViolationException($"Kern {i}: CO {co[i]} liegt außerhalb [{floor}, {cfg.CoReference}].");
        }
        if (s.Shaper.Length != state.ShaperStart.Length) throw new GuardViolationException("Curve Shaper hat die falsche Anzahl Bereiche.");
        for (var r = 0; r < s.Shaper.Length; r++)
        {
            var low = Math.Min(state.ShaperStart[r], Math.Max(cfg.ShaperFloor, PlatformConfig.HardShaperFloor));
            // Nur die unteren Taktbereiche dürfen über den Startwert steigen, und nur bis zur Leerlauf-Obergrenze.
            // Der Bereich Maximum (der letzte) darf nur im Anhebungsversuch steigen, höchstens um dessen Punkte und nie über +3.
            // Beim Stabilisieren darf Maximum bis zur dort festgelegten Grenze steigen.
            var high = r < PlatformConfig.IdleRegions ? Math.Max(state.ShaperStart[r], cfg.IdleCap)
                : r == s.Shaper.Length - 1 && cfg.Stabilize ? Math.Max(state.ShaperStart[r], Math.Min(cfg.TopLiftCeiling, PlatformConfig.HardTopLiftCeiling))
                : r == s.Shaper.Length - 1 && cfg.Lift is { } l ? Math.Max(state.ShaperStart[r], Math.Min(PlatformConfig.HardMaxRegionLift, state.ShaperStart[r] + Math.Min(l.Points, PlatformConfig.HardMaxRegionLift)))
                : state.ShaperStart[r];
            if (s.Shaper[r] < low || s.Shaper[r] > high)
                throw new GuardViolationException($"Curve Shaper Bereich {r}: Wert {s.Shaper[r]} liegt außerhalb [{low}, {high}].");
            // Ein angehobener Bereich darf zusammen mit CO bei keinem Kern über der Werksspannung liegen.
            if (s.Shaper[r] > Math.Max(0, state.ShaperStart[r]) && s.Shaper[r] + co.Max() > cfg.CoReference)
                throw new GuardViolationException($"Curve Shaper Bereich {r}: {s.Shaper[r]} plus CO {co.Max()} läge über {cfg.CoReference}.");
        }
        var maxBoost = state.BoostStartMHz + Math.Min(cfg.MaxBoostRaiseMHz, PlatformConfig.HardMaxBoostRaiseMHz);
        if (s.BoostLimitMHz < state.BoostStartMHz || s.BoostLimitMHz > maxBoost)
            throw new GuardViolationException($"Taktgrenze {s.BoostLimitMHz} MHz liegt außerhalb [{state.BoostStartMHz}, {maxBoost}].");
    }
}

/// <summary>
/// Entscheidungslogik der Phasen 2 und 3. Ausgangspunkt ist das Ergebnis der Phase 1 (CO je Kern).
///
/// Phase 2, Curve Shaper: Bereich für Bereich (ab <see cref="PlatformConfig.ShaperFirstRegion"/>) wird der Wert abgesenkt,
/// erst um <see cref="PlatformConfig.ShaperFirstStep"/>, dann in Schritten von <see cref="PlatformConfig.ShaperStep"/>, bis ein Test
/// fehlschlägt oder kein Leistungsgewinn mehr messbar ist. Scheitert ein Schritt von mehr als einem Punkt, wird der Wert dazwischen geprüft. CO je Kern bleibt dabei unverändert. Unter der Annahme, dass
/// sich CO und Curve Shaper addieren, deckt das auch den umgekehrten Weg ab: "einen Bereich anheben und dafür
/// CO tiefer" ist dasselbe wie "alle anderen Bereiche absenken".
///
/// Phase 3, Taktgrenze: Die Grenze wird schrittweise angehoben. Ein Schritt wird nur übernommen, wenn der Test
/// besteht UND der Takt bei geringer Last messbar steigt. Schlägt der Test an einem zuordenbaren Kern fehl,
/// wird dessen CO um einen Punkt zurückgenommen und derselbe Schritt erneut geprüft (CO-Nachtest).
///
/// Am Ende steht eine lange Schlussprüfung des Gesamtergebnisses; schlägt sie fehl, wird das Ergebnis
/// schrittweise zurückgenommen und erneut geprüft.
/// </summary>
public sealed class PlatformOptimizer(PlatformConfig cfg, IEventLog log)
{
    public PlatformTrial? Next(PlatformState s)
    {
        while (true)
        {
            switch (s.Phase)
            {
                case PlatformPhase.Baseline when cfg.Stabilize:
                    s.Phase = PlatformPhase.Stabilize;
                    continue;
                case PlatformPhase.Baseline:
                    return Trial(s, PlatformTrialKind.Baseline, s.Co, s.Shaper, s.BoostLimitMHz, null, cfg.Minutes);
                case PlatformPhase.Stabilize:
                    return Trial(s, PlatformTrialKind.Stabilize, s.Co, s.Shaper, s.BoostLimitMHz, null, cfg.FinalMinutes);
                case PlatformPhase.Trim:
                {
                    var top = s.Shaper.Length - 1;
                    if (s.TrimDone || s.Shaper[top] <= s.ShaperStart[top]) { FinishStabilize(s); continue; }
                    var trimmed = (int[])s.Shaper.Clone();
                    trimmed[top]--;
                    return Trial(s, PlatformTrialKind.Trim, s.Co, trimmed, s.BoostLimitMHz, top, cfg.FinalMinutes);
                }
                case PlatformPhase.Deepen:
                    if (s.DeepenCo is not { } deeper || s.DeepenShaper is not { } deeperShaper) { EndDeepen(s, "kein tieferer Wert mehr möglich"); continue; }
                    return Trial(s, PlatformTrialKind.Deepen, deeper, deeperShaper, s.BoostLimitMHz, null, cfg.FinalMinutes);
                case PlatformPhase.Lift:
                    if (cfg.Lift is not { } lift || s.LiftStage >= 2 || LiftCandidate(s, lift) is not { } lifted)
                    {
                        if (cfg.Lift is not null && s.LiftStage < 2)
                        {
                            s.LiftNotes.Add($"{LiftName(s.LiftStage)}: nicht versucht, der Wert lässt sich im zulässigen Rahmen nicht anheben");
                            s.LiftStage++;
                            continue;
                        }
                        s.Phase = PlatformPhase.Shaper;
                        continue;
                    }
                    return Trial(s, PlatformTrialKind.Lift, lift.ProbeCo, lifted, s.BoostLimitMHz, s.LiftStage == 0 ? 0 : s.Shaper.Length - 1, cfg.Minutes);
                case PlatformPhase.Shaper:
                    if (s.Region >= s.Shaper.Length && Array.FindIndex(s.RegionResult, r => r is null) is var unfinished and >= 0)
                    {
                        // Ein wieder geöffneter Bereich liegt vor dem zuletzt bearbeiteten: Er wird jetzt nachgeholt.
                        s.Region = unfinished;
                        s.RegionScores.Clear();
                        s.RegionValues.Clear();
                        s.RegionFailAt = null;
                        continue;
                    }
                    if (s.Region >= s.Shaper.Length)
                    {
                        s.Phase = cfg.BoostStepMHz > 0 && cfg.MaxBoostRaiseMHz >= cfg.BoostStepMHz ? PlatformPhase.Boost : PlatformPhase.Final;
                        log.Write("platform_phase", new { phase = s.Phase, shaper = s.Shaper });
                        continue;
                    }
                    if (s.RegionResult[s.Region] is not null) { NextRegion(s); continue; }
                    if (s.Region < cfg.ShaperFirstRegion)
                    {
                        CloseRegion(s, "nicht abgesenkt (wirkt bei niedrigem Takt; nur nach Einfrieren im Leerlauf angehoben)");
                        continue;
                    }
                    var current = s.Shaper[s.Region];
                    var step = s.RegionFailAt is not null || current >= s.ShaperStart[s.Region] ? Math.Min(cfg.ShaperFirstStep, cfg.ShaperStep) : cfg.ShaperStep;
                    if (s.RegionFailAt is not null) step = 1;
                    var candidate = Math.Max(current - step, cfg.ShaperFloor);
                    if (candidate >= current || candidate <= s.RegionFailAt)
                    {
                        CloseRegion(s, "Wertebereich ausgeschöpft");
                        continue;
                    }
                    if (s.RegionScores.Count == 0 && Score(s.LastFullMHz, s.LastLightMHz) is { } before)
                    {
                        s.RegionScores.Add(before);
                        s.RegionValues.Add(s.Shaper[s.Region]);
                    }
                    var shaper = (int[])s.Shaper.Clone();
                    shaper[s.Region] = candidate;
                    return Trial(s, PlatformTrialKind.Shaper, s.Co, shaper, s.BoostLimitMHz, s.Region, cfg.Minutes);
                case PlatformPhase.Boost:
                    var limit = s.BoostLimitMHz + cfg.BoostStepMHz;
                    if (limit > s.BoostStartMHz + cfg.MaxBoostRaiseMHz)
                    {
                        EndBoost(s, "höchste zulässige Anhebung erreicht");
                        continue;
                    }
                    return Trial(s, PlatformTrialKind.Boost, s.CoTrial ?? s.Co, s.Shaper, limit, null, cfg.Minutes);
                case PlatformPhase.Final when cfg.Stabilize && IsPassedState(s):
                    // Genau dieser Stand hat die lange Prüfung schon bestanden: kein zweiter Test.
                    s.Phase = PlatformPhase.Done;
                    log.Write("platform_phase", new { phase = s.Phase, reason = "Stand unverändert seit der bestandenen Prüfung" });
                    continue;
                case PlatformPhase.Final:
                    return Trial(s, PlatformTrialKind.Final, s.Co, s.Shaper, s.BoostLimitMHz, null, cfg.FinalMinutes);
                default:
                    return null;
            }
        }
    }

    public void Apply(PlatformState s, PlatformTrial t, Observation o)
    {
        s.TrialsRun++;
        s.ElapsedMinutes += o.ElapsedMinutes;
        var light = MeanLight(o);
        string decision;
        if (o.Kind == OutcomeKind.ToolError && ++s.ToolErrorRetries <= cfg.MaxToolErrorRetries)
        {
            // Kein Stabilitätsergebnis: Der Stand bleibt, derselbe Test wird neu angesetzt.
            decision = $"kein Stabilitätsergebnis ({o.Detail}), Test wird wiederholt";
        }
        else if (o.Kind == OutcomeKind.ToolError && cfg.PauseWhenUnclear)
            decision = Pause(s, t, PauseText.Tool(t.Id, s.ToolErrorRetries, o.Detail));
        else if (o.Kind == OutcomeKind.Hang && cfg.PauseWhenUnclear && t.Kind is PlatformTrialKind.Baseline or PlatformTrialKind.Final or PlatformTrialKind.Stabilize or PlatformTrialKind.Trim or PlatformTrialKind.Deepen)
        {
            // Kein klares Ergebnis und kein Kandidat, der sich verwerfen ließe: einmal wiederholen, dann fortsetzbar unterbrechen.
            var test = $"{t.Kind}|{t.BoostLimitMHz}|{string.Join(',', t.Shaper)}|{string.Join(',', t.Co)}";
            var again = s.HungTest == test;
            decision = again ? Pause(s, t, PauseText.Hang(t.Id, t.Kind switch { PlatformTrialKind.Final => "Schlussprüfung", PlatformTrialKind.Baseline => "Eingangstest vor dem Curve Shaper", _ => "Endprüfung" }))
                : "Lastprogramm reagierte nicht mehr: kein Ergebnis, Test wird einmal wiederholt";
            s.HungTest = again ? null : test;
        }
        else if (o.IsInfrastructure)
        {
            decision = "kein Stabilitätsergebnis, Lauf angehalten";
            Halt(s, $"Test {t.Id}: {o.Kind} ({o.Detail}). Kein Stabilitätsergebnis.");
        }
        else if (o.Kind == OutcomeKind.SystemCrash && ++s.SystemCrashes > cfg.MaxSystemCrashes && !cfg.NoCrashLimit)
        {
            decision = "Absturzgrenze erreicht, Lauf angehalten";
            Halt(s, $"Mehr als {cfg.MaxSystemCrashes} Systemabstürze.");
        }
        else if (cfg.Stabilize && o.Kind == OutcomeKind.SystemCrash && o.Part == "Leerlauf" && t.Kind is not (PlatformTrialKind.Lift or PlatformTrialKind.Trim or PlatformTrialKind.Deepen)
                 && o.SuspectCores is [var woken] && woken >= 0 && woken < s.Co.Length && s.Co[woken] < cfg.CoReference)
        {
            // Der Rechner fror ein, während genau dieser Kern aus der Ruhe geweckt wurde: Nur er geht zurück, der Test läuft erneut.
            s.Co[woken]++;
            s.CoTrial = null;
            MakeRoom(s);
            s.FinalRelaxations++;
            decision = $"Einfrieren im Leerlauf beim Aufwecken von Kern {woken}: nur dieser Kern geht auf {s.Co[woken]} zurück, gleicher Test wird wiederholt";
            s.StepNotes.Add(decision);
            log.Write("idle_core_relief", new { core = woken, co = s.Co });
        }
        else if (o.Kind == OutcomeKind.SystemCrash && o.Part == "Leerlauf" && t.Kind is not (PlatformTrialKind.Lift or PlatformTrialKind.Trim or PlatformTrialKind.Deepen) && !(t.Kind == PlatformTrialKind.Shaper && t.Region < PlatformConfig.IdleRegions) && (IdleRelief(s) ?? IdleCoRelief(s)) is { } relief)
        {
            // Einfrieren im Leerlauf sagt nichts über den gerade geprüften Schritt unter Last: erst den Leerlauf entschärfen, dann denselben Test erneut.
            decision = relief;
            if (cfg.Stabilize) s.StepNotes.Add(relief);
        }
        else
        {
            decision = t.Kind switch
            {
                PlatformTrialKind.Baseline => ApplyBaseline(s, o, light),
                PlatformTrialKind.Shaper => ApplyShaper(s, t, o, light),
                PlatformTrialKind.Boost => ApplyBoost(s, t, o, light),
                PlatformTrialKind.Lift => ApplyLift(s, t, o, light),
                PlatformTrialKind.Stabilize => ApplyStabilize(s, o, light),
                PlatformTrialKind.Trim => ApplyTrim(s, t, o, light),
                PlatformTrialKind.Deepen => ApplyDeepen(s, t, o, light),
                _ => ApplyFinal(s, o, light),
            };
        }
        if (o.Kind != OutcomeKind.ToolError) s.ToolErrorRetries = 0;
        if (o.Kind != OutcomeKind.Hang) s.HungTest = null;
        s.History.Add(new PlatformHistoryEntry(t.Id, t.Kind, t.Region, t.Shaper, t.BoostLimitMHz, t.Co, o.Kind, o.PerformanceMHz, light, decision) { SuspectCores = o.SuspectCores, Detail = o.Detail, TopMHzPerCcd = TopPerCcd(o) });
        log.Write("platform_trial_finished", new { trial = t.Id, kind = t.Kind, outcome = o.Kind, fullLoadMHz = o.PerformanceMHz, lightLoadMHz = light, decision });
    }

    private string Pause(PlatformState s, PlatformTrial t, string detail)
    {
        s.PausedDetail = detail;
        s.ToolErrorRetries = 0;
        log.Write("platform_paused", new { trial = t.Id, detail });
        return "kein Ergebnis, Lauf fortsetzbar unterbrochen";
    }

    /// <summary>Wie <see cref="Optimizer.ApplyUnconfirmedStart"/>, für die Phasen 2 und 3.</summary>
    public bool ApplyUnconfirmedStart(PlatformState s, PlatformTrial t)
    {
        var start = UnconfirmedStart.Next(s.UnconfirmedStart, $"{t.Kind}|{t.Region}|{t.BoostLimitMHz}|{string.Join(',', t.Shaper)}|{string.Join(',', t.Co)}");
        if (start.Crashes >= UnconfirmedStart.CountsAsFailureAt) { s.UnconfirmedStart = null; return false; }
        s.UnconfirmedStart = start;
        s.SystemCrashes++;
        s.History.Add(new PlatformHistoryEntry(t.Id, t.Kind, t.Region, t.Shaper, t.BoostLimitMHz, t.Co, OutcomeKind.SystemCrash, null, null, start.Consequence) { Detail = UnconfirmedStart.Detail });
        log.Write("start_crash_inconclusive", new { trial = t.Id, kind = t.Kind, crashes = start.Crashes, co = t.Co, shaper = t.Shaper, boostLimitMHz = t.BoostLimitMHz });
        return true;
    }

    /// <summary>
    /// Hebt die beiden unteren Taktbereiche des Curve Shapers um einen Schritt an (mehr Spannung bei niedrigem Takt).
    /// Liefert null, wenn die Obergrenze schon erreicht ist; dann greift die gewöhnliche Fehlerbehandlung des Tests.
    /// </summary>
    private string? IdleRelief(PlatformState s)
    {
        if (s.IdleRaiseRefused) return null;
        var before = (int[])s.Shaper.Clone();
        var changed = false;
        for (var r = 0; r < Math.Min(PlatformConfig.IdleRegions, s.Shaper.Length); r++)
        {
            // Curve Shaper plus CO bleibt für jeden Kern höchstens 0, auch wenn CO inzwischen zurückgenommen wurde.
            var cap = Math.Min(cfg.IdleCap, cfg.CoReference - s.Co.Max());
            var value = Math.Min(Math.Max(s.ShaperStart[r], cap), s.Shaper[r] + cfg.IdleShaperStep);
            if (value <= s.Shaper[r]) continue;
            s.Shaper[r] = value;
            s.RegionResult[r] = $"nach Einfrieren im Leerlauf auf {value} angehoben";
            changed = true;
        }
        if (!changed) return null;
        s.IdleRaiseFrom ??= before;
        s.IdleReliefs++;
        log.Write("idle_relief", new { shaper = s.Shaper, count = s.IdleReliefs });
        return $"Einfrieren im Leerlauf: untere Taktbereiche des Curve Shapers angehoben auf [{string.Join(" ", s.Shaper.Take(PlatformConfig.IdleRegions))}], gleicher Test wird wiederholt";
    }

    /// <summary>
    /// Zweite Stufe nach einem Einfrieren im Leerlauf, wenn der Curve Shaper ausgeschöpft ist: Der Auslöser ist keinem Kern
    /// zuzuordnen, deshalb gehen alle Kerne unterhalb des Rückfallwerts einen CO-Punkt zurück. Begrenzt auf wenige Male.
    /// </summary>
    private string? IdleCoRelief(PlatformState s)
    {
        if (s.IdleCoReliefs >= cfg.MaxIdleCoReliefs || s.Co.All(v => v >= cfg.CoReference)) return null;
        RelaxAllCo(s);
        s.CoTrial = null;
        s.IdleCoReliefs++;
        log.Write("idle_co_relief", new { co = s.Co, count = s.IdleCoReliefs });
        return $"Einfrieren im Leerlauf, Curve Shaper ausgeschöpft: CO aller Kerne um einen Punkt zurückgenommen auf [{string.Join(" ", s.Co)}], gleicher Test wird wiederholt";
    }

    /// <summary>Alle Kerne unter dem Rückfallwert gehen einen CO-Punkt zurück. Eine Anhebung des Curve Shapers weicht dafür so weit, dass Curve Shaper plus CO für jeden Kern höchstens 0 bleibt.</summary>
    private void RelaxAllCo(PlatformState s)
    {
        s.Co = s.Co.Select(v => Math.Min(cfg.CoReference, v + 1)).ToArray();
        MakeRoom(s);
    }

    private void MakeRoom(PlatformState s)
    {
        var room = cfg.CoReference - s.Co.Max();
        for (var r = 0; r < s.Shaper.Length; r++)
            if (s.Shaper[r] > room) s.Shaper[r] = Math.Max(s.ShaperStart[r], room);
    }

    /// <summary>
    /// Eingangstest nicht bestanden, Regel wie bei der Endprüfung der CO-Suche: Ein eindeutiger Kern geht einen Punkt zurück,
    /// sonst alle in Frage kommenden; danach läuft der Eingangstest erneut.
    /// </summary>
    private string RelaxAfterBaseline(PlatformState s, Observation o, string test = "Eingangstest")
    {
        var lowered = Enumerable.Range(0, s.Co.Length).Where(c => s.Co[c] < cfg.CoReference).ToArray();
        if (lowered.Length == 0)
        {
            Halt(s, $"{test} auch mit CO auf dem Rückfallwert nicht bestanden; Ursache liegt nicht in den gesuchten Werten.");
            return $"{test} nicht bestanden, Lauf angehalten";
        }
        var relaxed = o.Kind == OutcomeKind.ComputeError && o.SuspectCores is { Length: > 0 } group ? lowered.Where(group.Contains).ToArray() : lowered;
        if (relaxed.Length == 0) relaxed = lowered;
        s.Co = s.Co.Select((v, c) => relaxed.Contains(c) ? v + 1 : v).ToArray();
        MakeRoom(s);
        log.Write("baseline_relaxed", new { cores = relaxed, co = s.Co, reason = o.Kind });
        return relaxed.Length == 1
            ? $"{test} nicht bestanden: Kern {relaxed[0]} geht auf {s.Co[relaxed[0]]} zurück, Test wird wiederholt"
            : $"{test} nicht bestanden: {(relaxed.Length == lowered.Length ? "alle abgesenkten Kerne" : "Kern " + string.Join(", ", relaxed))} einen Punkt zurück, Test wird wiederholt";
    }

    private string ApplyBaseline(PlatformState s, Observation o, double? light)
    {
        if (!o.IsPass && cfg.NoFinalRelaxationLimit) return RelaxAfterBaseline(s, o);
        if (!o.IsPass && o.Part == "Leerlauf")
        {
            Halt(s, $"Einfrieren im Leerlauf, das sich weder mit dem Curve Shaper im zulässigen Rahmen (höchstens {cfg.IdleCap:+0;-0;0} in den unteren Taktbereichen) noch mit {cfg.MaxIdleCoReliefs} CO-Punkten Rücknahme auffangen ließ. Suche mit höheren (weniger negativen) CO-Startwerten wiederholen.");
            return "Leerlauf nicht stabil, Lauf angehalten";
        }
        if (!o.IsPass)
        {
            Halt(s, "Das Ergebnis der Phase 1 besteht den Eingangstest nicht. Phase 1 wiederholen.");
            return "Eingangstest nicht bestanden, Lauf angehalten";
        }
        Remember(s, o, light);
        s.Phase = cfg.Lift is not null ? PlatformPhase.Lift : PlatformPhase.Shaper;
        if (cfg.Lift is not null && !s.Co.SequenceEqual(cfg.StartCo))
        {
            // Der Versuch ginge vom Ergebnis der Phase 1 aus. Hat schon dieses nicht bestanden, wäre ein noch tieferer Wert sinnlos.
            s.LiftNotes.Add("Anhebungsversuch entfällt: Die CO-Werte wurden im Eingangstest zurückgenommen.");
            s.LiftStage = 2;
            s.Phase = PlatformPhase.Shaper;
        }
        return "Ausgangspunkt bestätigt";
    }

    /// <summary>
    /// Der Curve Shaper hat eine Anhebung nach einem Einfrieren im Leerlauf nicht angenommen (nach dem Schreiben anders
    /// gelesen). Das Einfrieren selbst ist belegt: Statt der Anhebung gehen alle CO-Werte einen Punkt zurück. False, wenn die
    /// Abweichung nicht von dieser Anhebung stammt; dann hält der Lauf wie bei jeder anderen Abweichung an.
    /// </summary>
    public bool ReplaceRefusedIdleRaise(PlatformState s, PlatformTrial t, PlatformSettings back)
    {
        if (s.IdleRaiseFrom is not { } from || back.BoostLimitMHz != t.BoostLimitMHz || back.Shaper.Length != t.Shaper.Length) return false;
        var top = t.Shaper.Length - 1;
        bool idleRefused = false, topRefused = false;
        for (var r = 0; r < t.Shaper.Length; r++)
        {
            if (back.Shaper[r] == t.Shaper[r]) continue;
            if (t.Shaper[r] <= from[r]) return false;
            if (r < PlatformConfig.IdleRegions) idleRefused = true;
            else if (cfg.Stabilize && r == top) topRefused = true;
            else return false;
        }
        if (!idleRefused && !topRefused && cfg.Stabilize) return false;
        if (idleRefused || !cfg.Stabilize)
        {
            for (var r = 0; r < Math.Min(PlatformConfig.IdleRegions, s.Shaper.Length); r++)
            {
                if (s.Shaper[r] <= from[r]) continue;
                s.Shaper[r] = from[r];
                s.RegionResult[r] = "Anhebung nach Einfrieren im Leerlauf von der CPU nicht angenommen";
            }
            s.IdleRaiseRefused = true;
        }
        if (topRefused)
        {
            s.Shaper[top] = from[top];
            s.RegionResult[top] = "Anhebung nach Absturz unter wechselnder Last von der CPU nicht angenommen";
            s.TopRaiseRefused = true;
        }
        s.IdleRaiseFrom = null;
        var lowered = s.Co.Any(v => v < cfg.CoReference);
        if (lowered) { RelaxAllCo(s); s.CoTrial = null; if (idleRefused || !cfg.Stabilize) s.IdleCoReliefs++; }
        var what = topRefused && !idleRefused ? "Absturz unter wechselnder Last" : "Einfrieren im Leerlauf";
        var decision = $"{what}: Die CPU hat die Anhebung des Curve Shapers nicht angenommen" + (lowered ? $"; stattdessen CO aller Kerne einen Punkt zurück auf [{string.Join(" ", s.Co)}], Test wird wiederholt" : ", Test wird ohne sie wiederholt");
        if (cfg.Stabilize) s.StepNotes.Add(decision);
        s.History.Add(new PlatformHistoryEntry(t.Id, t.Kind, t.Region, t.Shaper, t.BoostLimitMHz, t.Co, OutcomeKind.ToolError, null, null, decision)
            { Detail = $"Gesetzt Curve Shaper [{string.Join(" ", t.Shaper)}], gelesen [{string.Join(" ", back.Shaper)}]. Kein Test gelaufen." });
        log.Write("idle_raise_refused", new { trial = t.Id, shaper = t.Shaper, readback = back.Shaper, co = s.Co });
        return true;
    }

    // ---------------------------------------------------------------------------------------------------------------------
    // Verfahren ab 0.30.0: Endprüfung mit Stabilisieren über den Curve Shaper, danach auf Wunsch die Folgeschritte.
    // ---------------------------------------------------------------------------------------------------------------------

    private static string Signed(int v) => v.ToString("+0;-0;0", CultureInfo.InvariantCulture);

    private bool IsPassedState(PlatformState s) =>
        s.PassedCo is { } co && s.PassedShaper is { } shaper && s.PassedBoostMHz == s.BoostLimitMHz && co.SequenceEqual(s.Co) && shaper.SequenceEqual(s.Shaper);

    private static void SetPassed(PlatformState s)
    {
        s.PassedCo = (int[])s.Co.Clone();
        s.PassedShaper = (int[])s.Shaper.Clone();
        s.PassedBoostMHz = s.BoostLimitMHz;
    }

    /// <summary>
    /// Hebt den Taktbereich Maximum um einen Schritt an (mehr Spannung bei hohem Takt), höchstens bis zur festgelegten Grenze
    /// und nie so weit, dass Curve Shaper plus CO bei einem Kern über 0 läge. Null, wenn nichts mehr anzuheben ist.
    /// </summary>
    private string? TopRelief(PlatformState s)
    {
        if (s.TopRaiseRefused) return null;
        var top = s.Shaper.Length - 1;
        var cap = Math.Min(Math.Min(cfg.TopLiftCeiling, PlatformConfig.HardTopLiftCeiling), cfg.CoReference - s.Co.Max());
        var value = Math.Min(Math.Max(s.ShaperStart[top], cap), s.Shaper[top] + cfg.TopLiftStep);
        if (value <= s.Shaper[top]) return null;
        s.IdleRaiseFrom ??= (int[])s.Shaper.Clone();
        s.Shaper[top] = value;
        s.RegionResult[top] = $"nach Absturz unter wechselnder Last auf {Signed(value)} angehoben";
        s.TopReliefs++;
        log.Write("top_relief", new { shaper = s.Shaper, count = s.TopReliefs });
        return $"Absturz beim Aufwärmen oder im Lastwechsel: Taktbereich Maximum auf {Signed(value)} angehoben, CO bleibt, Endprüfung wird wiederholt";
    }

    /// <summary>
    /// Endprüfung (60 min, mit Leerlauf). Bestanden: Der Stand gilt. Nicht bestanden, je nach Fehlerbild:
    ///  - Rechenfehler: CO zurück (nur die Kerne der Lastgruppe, sonst alle), der Curve Shaper hilft dort nicht gezielt;
    ///  - Absturz unter anhaltender Volllast am Ende: CO aller Kerne einen Punkt zurück;
    ///  - Absturz im Leerlauf: Minimum und Niedrig anheben (schon vor diesem Aufruf erledigt, solange dort Spielraum ist);
    ///  - Absturz beim Aufwärmen, im Lastwechsel oder ohne bekannten Testteil: Maximum anheben; ist das ausgeschöpft, CO zurück.
    /// </summary>
    private string ApplyStabilize(PlatformState s, Observation o, double? light)
    {
        if (o.IsPass)
        {
            Remember(s, o, light);
            SetPassed(s);
            var top = s.Shaper.Length - 1;
            var trim = !s.TrimDone && s.Shaper[top] > s.ShaperStart[top];
            s.StepNotes.Add($"Endprüfung bestanden mit CO [{string.Join(" ", s.Co)}], Curve Shaper [{string.Join(" ", s.Shaper)}]");
            if (trim) { s.Phase = PlatformPhase.Trim; return $"Endprüfung bestanden; als Nächstes wird Maximum mit {Signed(s.Shaper[top] - 1)} geprüft"; }
            FinishStabilize(s);
            return "Endprüfung bestanden";
        }
        s.FinalRelaxations++;
        string decision;
        if (o.Kind == OutcomeKind.ComputeError || o.Part == "Volllast" || o.Part == "Leerlauf") decision = RelaxAfterBaseline(s, o, "Endprüfung");
        else decision = TopRelief(s) ?? RelaxAfterBaseline(s, o, "Endprüfung");
        s.StepNotes.Add($"{Describe(o)}: {decision}");
        return decision;
    }

    private static string Describe(Observation o) => (o.Kind switch
    {
        OutcomeKind.ComputeError => "Rechenfehler", OutcomeKind.SystemCrash => "Einfrieren oder Neustart", OutcomeKind.WheaError => "WHEA-Hardwarefehler",
        OutcomeKind.Hang => "Lastprogramm reagierte nicht", OutcomeKind.ProcessCrash => "Lastprogramm abgestürzt", _ => o.Kind.ToString(),
    }) + (o.Part is null ? "" : $" im Testteil {o.Part}");

    private void FinishStabilize(PlatformState s)
    {
        for (var r = 0; r < s.RegionResult.Length; r++) s.RegionResult[r] ??= "unverändert";
        s.Region = s.Shaper.Length;
        s.Phase = PlatformPhase.Done;
        log.Write("platform_phase", new { phase = s.Phase, co = s.Co, shaper = s.Shaper });
    }

    /// <summary>
    /// Nach bestandener Endprüfung mit angehobenem Maximum: einmal mit einem Punkt weniger prüfen, damit nicht mehr Spannung
    /// bleibt als nötig. Besteht das, gilt der niedrigere Wert; sonst bleibt der bestandene Stand. Weitere Versuche gibt es nicht.
    /// </summary>
    private string ApplyTrim(PlatformState s, PlatformTrial t, Observation o, double? light)
    {
        s.TrimDone = true;
        var top = s.Shaper.Length - 1;
        string decision;
        if (o.IsPass)
        {
            s.Shaper = (int[])t.Shaper.Clone();
            s.RegionResult[top] = s.Shaper[top] > s.ShaperStart[top] ? $"auf {Signed(s.Shaper[top])} angehoben (ein Punkt weniger als zuerst bestanden)" : "Anhebung wieder zurückgenommen, auch ohne sie bestanden";
            Remember(s, o, light);
            SetPassed(s);
            decision = $"Maximum {Signed(t.Shaper[top])} bestanden, wird übernommen";
        }
        else decision = $"Maximum {Signed(t.Shaper[top])} nicht bestanden ({Describe(o)}), es bleibt bei {Signed(s.Shaper[top])}";
        s.StepNotes.Add(decision);
        FinishStabilize(s);
        return decision;
    }

    /// <summary>Nächster Stand für "CO tiefer versuchen": alle abgesenkten Kerne einen Punkt tiefer; null, wenn kein Kern mehr tiefer darf.</summary>
    private int[]? Deeper(int[] co, PlatformState s)
    {
        var next = co.Select((v, i) => v < cfg.CoReference && !s.DeepenFixed.Contains(i) ? Math.Max(v - 1, cfg.DeepenFloor(i)) : v).ToArray();
        return next.SequenceEqual(co) ? null : next;
    }

    private int[] RaiseTop(int[] shaper, PlatformState s, int[] co)
    {
        var result = (int[])shaper.Clone();
        if (s.TopRaiseRefused) return result;
        var top = result.Length - 1;
        var cap = Math.Min(Math.Min(cfg.TopLiftCeiling, PlatformConfig.HardTopLiftCeiling), cfg.CoReference - co.Max());
        result[top] = Math.Max(result[top], Math.Min(Math.Max(s.ShaperStart[top], cap), result[top] + cfg.TopLiftStep));
        return result;
    }

    /// <summary>
    /// Folgeschritt für einen abgeschlossenen Lauf. Deepen: Maximum anheben und CO aller Kerne schrittweise tiefer prüfen, bis
    /// die Prüfung scheitert. Boost: Taktgrenze schrittweise anheben. False, wenn der Lauf nicht abgeschlossen ist.
    /// </summary>
    public bool Begin(PlatformState s, PlatformRequest request)
    {
        if (request == PlatformRequest.None || s.Phase != PlatformPhase.Done || !cfg.Stabilize || s.InFlight is not null) return false;
        if (s.PassedCo is null) SetPassed(s);
        if (request == PlatformRequest.Boost)
        {
            s.BoostResult = null;
            s.CoTrial = null;
            Array.Clear(s.RelaxUsed);
            s.Phase = PlatformPhase.Boost;
            s.StepNotes.Add("Folgeschritt gewählt: Taktgrenze anheben");
        }
        else
        {
            s.DeepenFixed.Clear();
            s.DeepenCo = Deeper(s.Co, s);
            s.DeepenShaper = s.DeepenCo is null ? null : RaiseTop(s.Shaper, s, s.DeepenCo);
            s.Phase = PlatformPhase.Deepen;
            s.StepNotes.Add("Folgeschritt gewählt: CO mit angehobenem Maximum tiefer versuchen");
        }
        log.Write("platform_step_requested", new { request, co = s.Co, shaper = s.Shaper, boostLimitMHz = s.BoostLimitMHz });
        return true;
    }

    private void EndDeepen(PlatformState s, string reason)
    {
        s.DeepenCo = null;
        s.DeepenShaper = null;
        s.StepNotes.Add($"CO tiefer versuchen beendet: {reason}. Es gilt CO [{string.Join(" ", s.Co)}], Curve Shaper [{string.Join(" ", s.Shaper)}].");
        s.Phase = PlatformPhase.Done;
        log.Write("deepen_finished", new { reason, co = s.Co, shaper = s.Shaper });
    }

    /// <summary>Die CPU hat die Curve-Shaper-Werte eines Tests von "CO tiefer versuchen" nicht angenommen: Der Schritt endet, der bestandene Stand bleibt.</summary>
    public void DeepenRefused(PlatformState s, PlatformTrial t, int[] readback)
    {
        s.History.Add(new PlatformHistoryEntry(t.Id, t.Kind, t.Region, t.Shaper, t.BoostLimitMHz, t.Co, OutcomeKind.ToolError, null, null, "Curve Shaper nicht angenommen, Schritt beendet")
            { Detail = $"Gesetzt Curve Shaper [{string.Join(" ", t.Shaper)}], gelesen [{string.Join(" ", readback)}]. Kein Test gelaufen." });
        EndDeepen(s, "die CPU hat die Curve-Shaper-Werte nicht angenommen");
    }

    /// <summary>
    /// Ergebnis eines Tests von "CO tiefer versuchen". Bestanden: Der Stand gilt, der nächste Punkt folgt. Absturz im Leerlauf
    /// oder unter wechselnder Last: einmal mehr anheben und denselben CO-Stand erneut prüfen, solange Spielraum ist. Alles
    /// andere beendet den Schritt; das letzte bestandene Ergebnis bleibt.
    /// </summary>
    private string ApplyDeepen(PlatformState s, PlatformTrial t, Observation o, double? light)
    {
        if (o.IsPass)
        {
            s.Co = (int[])t.Co.Clone();
            s.Shaper = (int[])t.Shaper.Clone();
            for (var r = 0; r < s.Shaper.Length; r++)
                if (s.Shaper[r] > s.ShaperStart[r]) s.RegionResult[r] = $"auf {Signed(s.Shaper[r])} angehoben, damit tiefere CO-Werte bestehen";
            Remember(s, o, light);
            SetPassed(s);
            s.StepNotes.Add($"Tiefer bestanden: CO [{string.Join(" ", s.Co)}], Curve Shaper [{string.Join(" ", s.Shaper)}]");
            s.DeepenCo = Deeper(s.Co, s);
            s.DeepenShaper = s.DeepenCo is null ? null : (int[])s.Shaper.Clone();
            if (s.DeepenCo is null) { EndDeepen(s, "tiefster zulässiger Wert erreicht"); return "bestanden; tiefer geht es im zulässigen Rahmen nicht"; }
            return "bestanden, alle Kerne gehen einen weiteren Punkt tiefer";
        }
        if (o.Kind == OutcomeKind.SystemCrash && o.Part == "Leerlauf" && o.SuspectCores is [var woken] && woken >= 0 && woken < t.Co.Length && t.Co[woken] < s.Co[woken])
        {
            // Eingefroren beim Aufwecken genau dieses Kerns: Er bleibt auf seinem bestandenen Wert, die anderen werden erneut geprüft.
            s.DeepenFixed.Add(woken);
            var co = (int[])t.Co.Clone();
            co[woken] = s.Co[woken];
            var note = $"Einfrieren im Leerlauf beim Aufwecken von Kern {woken}: Er bleibt auf {s.Co[woken]}";
            if (co.SequenceEqual(s.Co)) { EndDeepen(s, note); return "nicht bestanden, das letzte bestandene Ergebnis bleibt"; }
            s.DeepenCo = co;
            s.StepNotes.Add("Tiefer: " + note + ", die übrigen Kerne werden erneut geprüft");
            return note + ", die übrigen Kerne werden erneut geprüft";
        }
        var shaper = (int[])t.Shaper.Clone();
        if (o.Kind != OutcomeKind.ComputeError && o.Part == "Leerlauf" && !s.IdleRaiseRefused)
        {
            var cap = Math.Min(cfg.IdleCap, cfg.CoReference - t.Co.Max());
            for (var r = 0; r < Math.Min(PlatformConfig.IdleRegions, shaper.Length); r++)
                shaper[r] = Math.Max(shaper[r], Math.Min(Math.Max(s.ShaperStart[r], cap), shaper[r] + cfg.IdleShaperStep));
        }
        else if (o.Kind != OutcomeKind.ComputeError && o.Part != "Volllast" && o.Part != "Leerlauf") shaper = RaiseTop(shaper, s, t.Co);
        if (!shaper.SequenceEqual(t.Shaper))
        {
            s.DeepenShaper = shaper;
            var text = $"nicht bestanden ({Describe(o)}): Curve Shaper auf [{string.Join(" ", shaper)}] angehoben, gleiche CO-Werte werden erneut geprüft";
            s.StepNotes.Add("Tiefer " + text);
            return text;
        }
        EndDeepen(s, $"CO [{string.Join(" ", t.Co)}] mit Curve Shaper [{string.Join(" ", t.Shaper)}] nicht bestanden ({Describe(o)})");
        return "nicht bestanden, das letzte bestandene Ergebnis bleibt";
    }

    private static string LiftName(int stage) => stage == 0 ? "Taktbereiche Minimum und Niedrig" : "Taktbereich Maximum";

    /// <summary>
    /// Curve-Shaper-Werte des anstehenden Anhebungsversuchs oder null, wenn sich nichts anheben lässt. Stufe 0 hebt die
    /// beiden unteren Taktbereiche an (innerhalb der Leerlauf-Obergrenze), Stufe 1 nur den Bereich Maximum, höchstens auf +3.
    /// </summary>
    private int[]? LiftCandidate(PlatformState s, PlatformLift lift)
    {
        var shaper = (int[])s.Shaper.Clone();
        if (s.LiftStage == 0)
            for (var r = 0; r < Math.Min(PlatformConfig.IdleRegions, shaper.Length); r++)
                shaper[r] = Math.Max(shaper[r], Math.Min(Math.Max(s.ShaperStart[r], cfg.IdleCap), shaper[r] + lift.Points));
        else
        {
            var top = shaper.Length - 1;
            shaper[top] = Math.Max(shaper[top], Math.Min(PlatformConfig.HardMaxRegionLift, s.ShaperStart[top] + Math.Min(lift.Points, PlatformConfig.HardMaxRegionLift)));
        }
        return shaper.SequenceEqual(s.Shaper) ? null : shaper;
    }

    /// <summary>
    /// Ergebnis eines Anhebungsversuchs. Behalten wird er nur, wenn der Test besteht und der gemessene Takt nicht messbar
    /// sinkt. In jedem anderen Fall bleibt alles beim bestätigten Stand: Das CO-Ergebnis der Phase 1 wird nie verändert.
    /// </summary>
    private string ApplyLift(PlatformState s, PlatformTrial t, Observation o, double? light)
    {
        var inv = CultureInfo.InvariantCulture;
        var stage = s.LiftStage;
        var name = LiftName(stage);
        var values = stage == 0 ? string.Join("/", t.Shaper.Take(PlatformConfig.IdleRegions).Select(v => v.ToString("+0;-0;0", inv))) : t.Shaper[^1].ToString("+0;-0;0", inv);
        var cores = cfg.Lift is { } lift ? string.Join(", ", lift.Cores.Select(c => $"Kern {c} auf {t.Co[c]}")) : "";
        s.LiftStage = stage + 1;
        if (!o.IsPass)
        {
            s.LiftNotes.Add($"{name} auf {values} mit {cores}: nicht bestanden ({o.Kind}{(o.Part is null ? "" : ", Testteil " + o.Part)}); zurückgestellt");
            log.Write("lift_rejected", new { stage, shaper = t.Shaper, co = t.Co, outcome = o.Kind });
            return $"Anhebung {name} hilft nicht, zurückgestellt";
        }
        var before = Score(s.LastFullMHz, s.LastLightMHz);
        var after = Score(o.PerformanceMHz, light);
        var change = before is { } b && after is { } a ? a - b : (double?)null;
        if (cfg.MinGainMHz > 0 && change is { } loss && loss <= -cfg.MinGainMHz)
        {
            s.LiftNotes.Add(string.Create(inv, $"{name} auf {values} mit {cores}: bestanden, aber der Takt sank um {-loss:0} MHz (Messschwelle {cfg.MinGainMHz:0} MHz); zurückgestellt"));
            log.Write("lift_rejected", new { stage, shaper = t.Shaper, co = t.Co, outcome = o.Kind, changeMHz = change });
            return $"Anhebung {name} bestanden, aber mit Taktverlust; zurückgestellt";
        }
        s.Shaper = (int[])t.Shaper.Clone();
        s.Co = (int[])t.Co.Clone();
        s.LiftKept = stage;
        s.LiftStage = 2;
        for (var r = 0; r < s.Shaper.Length; r++)
            if (s.Shaper[r] > s.ShaperStart[r]) s.RegionResult[r] = $"auf {s.Shaper[r]} angehoben, damit {cores} besteht";
        Remember(s, o, light);
        s.LiftNotes.Add(string.Create(inv, $"{name} auf {values} mit {cores}: bestanden{(change is { } c ? $", Takt {c:+0;-0;0} MHz gegenüber dem Eingangstest" : ", Taktänderung nicht gemessen")}; behalten"));
        log.Write("lift_kept", new { stage, shaper = s.Shaper, co = s.Co, changeMHz = change });
        return $"Anhebung {name} behalten, {cores}";
    }

    /// <summary>
    /// Der Curve Shaper hat den Wert des Anhebungsversuchs nicht angenommen (nach dem Schreiben anders gelesen). Das ist kein
    /// Stabilitätsergebnis: Der Versuch wird übersprungen und im Bericht genannt, der bestätigte Stand bleibt.
    /// </summary>
    public void SkipLift(PlatformState s, PlatformTrial t, int[] readback)
    {
        var note = $"{LiftName(s.LiftStage)}: übersprungen. Gesetzt wurde Curve Shaper [{string.Join(" ", t.Shaper)}], danach gelesen [{string.Join(" ", readback)}]; die CPU hat den Wert nicht angenommen. Kein Stabilitätsergebnis.";
        s.LiftNotes.Add(note);
        s.LiftStage++;
        s.History.Add(new PlatformHistoryEntry(t.Id, t.Kind, t.Region, t.Shaper, t.BoostLimitMHz, t.Co, OutcomeKind.ToolError, null, null, "Anhebung übersprungen, Wert nicht angenommen") { Detail = note });
        log.Write("lift_skipped", new { stage = s.LiftStage - 1, shaper = t.Shaper, readback });
    }

    private string ApplyShaper(PlatformState s, PlatformTrial t, Observation o, double? light)
    {
        var region = t.Region!.Value;
        if (!o.IsPass)
        {
            var failed = t.Shaper[region];
            if (s.RegionFailAt is null && s.Shaper[region] - failed > 1)
            {
                // Größerer Schritt gescheitert: Der Wert dazwischen ist noch nie geprüft und wird als Nächstes getestet.
                s.RegionFailAt = failed;
                return $"Bereich {region}: Fehler bei {failed}, Zwischenwert {s.Shaper[region] - 1} wird geprüft";
            }
            CloseRegion(s, s.RegionFailAt is { } earlier ? $"Fehler bei {earlier} und {failed} ({o.Kind})" : $"Fehler bei {failed} ({o.Kind})");
            return $"Bereich {region} bleibt bei {s.Shaper[region]}";
        }
        s.Shaper = (int[])t.Shaper.Clone();
        Remember(s, o, light);
        // Nach einem Fehler war dies der Zwischenwert: Der Bereich ist damit fertig, sofern die Gewinnregel ihn nicht zurücknimmt.
        string Confirmed()
        {
            if (s.RegionFailAt is not { } failAt) return $"Bereich {region} auf {s.Shaper[region]} bestätigt";
            var value = s.Shaper[region];
            CloseRegion(s, $"Fehler bei {failAt}, Zwischenwert {value} bestätigt");
            return $"Bereich {region} auf {value} bestätigt, fertig";
        }
        if (Score(o.PerformanceMHz, light) is not { } score) return Confirmed();
        s.RegionScores.Add(score);
        s.RegionValues.Add(s.Shaper[region]);
        if (cfg.NoGainStop || cfg.MinGainMHz <= 0 || s.RegionScores.Count <= cfg.GainWindow) return Confirmed();
        var split = s.RegionScores.Count - cfg.GainWindow;
        var bestBefore = s.RegionScores.Take(split).Max();
        if (s.RegionScores.Skip(split).Max() - bestBefore >= cfg.MinGainMHz) return Confirmed();
        // Schritte ohne messbaren Gewinn werden zurückgenommen: weniger Spannung ohne Nutzen ist nur Risiko.
        var keep = s.RegionValues[s.RegionScores.Take(split).ToList().IndexOf(bestBefore)];
        s.Shaper[region] = keep;
        CloseRegion(s, $"{NoGainClosed}, zurück auf {keep}");
        return $"Bereich {region} ohne Gewinn, zurück auf {keep}";
    }

    private string ApplyBoost(PlatformState s, PlatformTrial t, Observation o, double? light)
    {
        if (o.IsPass)
        {
            // Messgröße ist der Takt unter leichter Last je CCD; es zählt das CCD mit dem größeren Gewinn, weil die CCDs
            // eigene Obergrenzen haben können (3D-V-Cache). Fehlt die Messung, zählt der Takt unter schwerer Last auf 2 Kernen.
            var top = TopPerCcd(o, s.CcdCount);
            s.BoostBaseTopMHz ??= s.LastTopMHz;
            var perCcd = top is not null && s.LastTopMHz is { } old && old.Length == top.Length
                ? Enumerable.Range(0, top.Length).Select(i => top[i] is not null && old[i] is not null ? (double?)(top[i]!.Value - old[i]!.Value) : null).ToArray()
                : null;
            double? gain = perCcd?.Where(v => v is not null).DefaultIfEmpty(null).Max();
            var perCcdText = perCcd is null ? "" : "; je CCD " + string.Join("/", perCcd.Select(v => v is { } x ? x.ToString("+0;-0", CultureInfo.InvariantCulture) : "-")) + " MHz";
            gain ??= light is { } now && s.LastLightMHz is { } before ? now - before : null;
            var minGain = cfg.BoostMinGainMHz ?? cfg.MinGainMHz;
            if (minGain > 0 && gain is { } g && g < minGain)
            {
                EndBoost(s, string.Create(CultureInfo.InvariantCulture, $"{t.BoostLimitMHz} MHz bestanden, aber kein Taktgewinn über der Messschwelle von {minGain:0} MHz ({g:+0.0;-0.0} MHz{perCcdText}); nicht übernommen"));
                return "kein Taktgewinn, Schritt verworfen";
            }
            s.BoostLimitMHz = t.BoostLimitMHz;
            s.Co = (int[])t.Co.Clone();
            s.CoTrial = null;
            Array.Clear(s.RelaxUsed);
            Remember(s, o, light);
            return $"Taktgrenze {t.BoostLimitMHz} MHz übernommen";
        }
        if (o.Kind == OutcomeKind.ComputeError && o.SuspectCores is [var core] && core >= 0 && core < t.Co.Length
            && t.Co[core] < cfg.CoReference && s.RelaxUsed[core] < cfg.MaxCoRelaxPerCore)
        {
            var co = (int[])t.Co.Clone();
            co[core]++;
            s.CoTrial = co;
            s.RelaxUsed[core]++;
            return $"Fehler an Kern {core}: CO auf {co[core]} zurückgenommen, gleicher Taktschritt wird erneut geprüft";
        }
        EndBoost(s, $"Fehler bei {t.BoostLimitMHz} MHz ({o.Kind}); nicht übernommen");
        return "Schritt verworfen";
    }

    private string ApplyFinal(PlatformState s, Observation o, double? light)
    {
        if (o.IsPass)
        {
            Remember(s, o, light);
            if (cfg.Stabilize) { SetPassed(s); s.StepNotes.Add($"Endprüfung bestanden mit Taktgrenze {s.BoostLimitMHz} MHz"); }
            s.Phase = PlatformPhase.Done;
            return "Schlussprüfung bestanden";
        }
        if (++s.FinalRelaxations > cfg.MaxFinalRelaxations && !cfg.NoFinalRelaxationLimit)
        {
            Halt(s, "Schlussprüfung mehrfach nicht bestanden.");
            return "Schlussprüfung nicht bestanden, Lauf angehalten";
        }
        if (s.BoostLimitMHz > s.BoostStartMHz)
        {
            s.BoostLimitMHz = Math.Max(s.BoostStartMHz, s.BoostLimitMHz - cfg.BoostStepMHz);
            return $"Schlussprüfung nicht bestanden: Taktgrenze zurück auf {s.BoostLimitMHz} MHz";
        }
        if (s.LiftKept is { } kept && cfg.Lift is { } lift)
        {
            // Der tiefere CO-Wert der gebremsten Kerne ist der am wenigsten abgesicherte Teil: zuerst ihn zurücknehmen.
            foreach (var c in lift.Cores) s.Co[c] = Math.Max(s.Co[c], cfg.StartCo[c]);
            if (kept == 1) { s.Shaper[^1] = s.ShaperStart[^1]; s.RegionResult[^1] = "Anhebung nach der Schlussprüfung zurückgenommen"; }
            s.LiftKept = null;
            s.LiftNotes.Add("Schlussprüfung nicht bestanden: Die gebremsten Kerne stehen wieder auf dem Ergebnis der Phase 1" + (kept == 1 ? ", der Taktbereich Maximum wieder auf dem Startwert." : "; die unteren Taktbereiche bleiben angehoben."));
            return "Schlussprüfung nicht bestanden: Anhebungsversuch zurückgenommen";
        }
        if (cfg.Stabilize && s.PassedCo is { } passedCo && s.PassedShaper is { } passedShaper)
        {
            // Ohne angehobene Taktgrenze bleibt nur der Stand, der die lange Prüfung schon bestanden hat.
            s.Co = (int[])passedCo.Clone();
            s.Shaper = (int[])passedShaper.Clone();
            s.CoTrial = null;
            s.StepNotes.Add("Endprüfung nach der Taktgrenze nicht bestanden: zurück auf das letzte bestandene Ergebnis");
            s.Phase = PlatformPhase.Done;
            return "Schlussprüfung nicht bestanden: zurück auf das letzte bestandene Ergebnis";
        }
        var lowered = Enumerable.Range(0, s.Shaper.Length).Where(r => s.Shaper[r] < s.ShaperStart[r]).ToArray();
        if (lowered.Length > 0)
        {
            foreach (var r in lowered) s.Shaper[r] = Math.Min(s.ShaperStart[r], s.Shaper[r] + 1);
            return "Schlussprüfung nicht bestanden: abgesenkte Curve-Shaper-Bereiche um einen Punkt zurück";
        }
        if (cfg.NoFinalRelaxationLimit)
        {
            if (s.Co.All(v => v >= cfg.CoReference))
            {
                Halt(s, "Schlussprüfung auch mit CO auf dem Rückfallwert nicht bestanden; Ursache liegt nicht in den gesuchten Werten.");
                return "Schlussprüfung nicht bestanden, Lauf angehalten";
            }
            RelaxAllCo(s);
            return $"Schlussprüfung nicht bestanden: CO aller abgesenkten Kerne um einen Punkt zurück auf [{string.Join(" ", s.Co)}]";
        }
        Halt(s, "Das Ergebnis der Phase 1 besteht die Schlussprüfung nicht. Phase 1 wiederholen.");
        return "Schlussprüfung nicht bestanden, Lauf angehalten";
    }

    private PlatformTrial Trial(PlatformState s, PlatformTrialKind kind, int[] co, int[] shaper, int limit, int? region, double minutes) => new()
    {
        Id = s.NextTrialId, Kind = kind, Co = (int[])co.Clone(), Shaper = (int[])shaper.Clone(), BoostLimitMHz = limit, Region = region, Minutes = minutes,
    };

    private void CloseRegion(PlatformState s, string reason)
    {
        s.RegionResult[s.Region] = reason;
        log.Write("shaper_region_closed", new { region = s.Region, value = s.Shaper[s.Region], reason });
        NextRegion(s);
    }

    public const string NoGainClosed = "kein Leistungsgewinn mehr";

    /// <summary>
    /// Gleicht den gespeicherten Stand mit der gewählten Taktregel ab. Weitersuchen: Bereiche, die nur wegen fehlenden
    /// Taktgewinns geschlossen wurden, werden wieder geöffnet, solange die Curve-Shaper-Phase noch läuft. Aufhören nach
    /// Weitersuchen: Die Gewinnmessung beginnt beim jetzigen Wert neu, bereits bestätigte tiefere Werte bleiben.
    /// </summary>
    public bool ApplyGainRule(PlatformState s)
    {
        var changed = false;
        if (s.InFlight is null && s.Phase == PlatformPhase.Shaper)
        {
            if (cfg.NoGainStop)
            {
                var reopened = Enumerable.Range(0, s.RegionResult.Length).Where(r => s.RegionResult[r]?.StartsWith(NoGainClosed, StringComparison.Ordinal) == true).ToArray();
                foreach (var r in reopened) s.RegionResult[r] = null;
                if (reopened.Length > 0) { log.Write("shaper_no_gain_reopened", new { regions = reopened }); changed = true; }
            }
            else if (s.LastNoGainStop == true && s.RegionScores.Count > 0)
            {
                s.RegionScores.Clear();
                s.RegionValues.Clear();
                changed = true;
            }
        }
        if (s.LastNoGainStop != cfg.NoGainStop) { s.LastNoGainStop = cfg.NoGainStop; changed = true; }
        return changed;
    }

    private static void NextRegion(PlatformState s)
    {
        s.Region++;
        s.RegionScores.Clear();
        s.RegionValues.Clear();
        s.RegionFailAt = null;
    }

    private void EndBoost(PlatformState s, string reason)
    {
        s.BoostResult = reason;
        s.CoTrial = null;
        s.Phase = PlatformPhase.Final;
        log.Write("boost_closed", new { limit = s.BoostLimitMHz, reason });
    }

    private void Halt(PlatformState s, string detail)
    {
        s.Phase = PlatformPhase.Halted;
        s.HaltDetail = detail;
        s.CoTrial = null;
        log.Write("platform_halted", new { detail });
    }

    private static void Remember(PlatformState s, Observation o, double? light)
    {
        s.LastFullMHz = o.PerformanceMHz;
        s.LastLightMHz = light;
        s.LastTopMHz = TopPerCcd(o, s.CcdCount);
    }

    /// <summary>Mittel des Takts unter leichter Last je CCD; die Kerne eines CCD liegen in der Zählung nebeneinander.</summary>
    public static double?[]? TopPerCcd(Observation o, int ccdCount = 2)
    {
        if (o.CoreTopMHz is not { Length: > 1 } top) return null;
        var ccds = ccdCount >= 1 && top.Length % ccdCount == 0 ? ccdCount : 1;
        var size = top.Length / ccds;
        double? Mean(IEnumerable<double?> v) { var x = v.Where(a => a is not null).Select(a => a!.Value).ToArray(); return x.Length > 0 ? x.Average() : null; }
        double?[] result = [.. Enumerable.Range(0, ccds).Select(c => Mean(top.Skip(c * size).Take(size)))];
        return result.All(v => v is null) ? null : result;
    }

    private static double? MeanLight(Observation o)
    {
        var values = o.CoreLightMHz?.Where(v => v is not null).Select(v => v!.Value).ToArray();
        return values is { Length: > 0 } ? values.Average() : null;
    }

    /// <summary>Leistungswert eines Tests: Volllasttakt plus mittlerer Takt bei geringer Last; null = nichts gemessen.</summary>
    private static double? Score(double? full, double? light) => light ?? full;
}

/// <summary>
/// Ablaufsteuerung der Phasen 2 und 3, nach demselben Muster wie <see cref="TunerRunner"/>: Test im Checkpoint
/// vermerken, erst danach schreiben, zurücklesen, testen, bestätigten Stand wiederherstellen. Am Ende stehen
/// wieder CO-Rückfallwert und die beim Start gelesenen Werte von Taktgrenze und Curve Shaper.
/// </summary>
public sealed class PlatformRunner(PlatformConfig cfg, ISmuPort smu, IPlatformPort platform, IStressPort stress,
    IStateStore<PlatformState> store, IEventLog log, IClock clock, Func<int, string?>? interruptedPart = null, Func<int, bool?>? writeConfirmed = null, Func<int, int?>? interruptedCore = null)
{
    private readonly PlatformOptimizer _optimizer = new(cfg, log);

    public PlatformState Run(bool resume, PlatformRequest request = PlatformRequest.None)
    {
        var errors = cfg.Validate();
        if (errors.Count > 0) throw new TunerStartException("Ungültige Konfiguration: " + string.Join(" ", errors));
        var state = store.Load();
        var restore = true;
        if (state is null)
        {
            if (resume) throw new TunerStartException("Resume angefordert, aber kein Checkpoint vorhanden.");
            state = Start(out restore);
            state.CcdCount = cfg.CcdCount;
        }
        else
        {
            if (!resume) throw new TunerStartException("Checkpoint vorhanden. Fortsetzen nur mit ausdrücklichem Resume.");
            if (state.ConfigHash != cfg.Hash()) throw new TunerStartException("Konfiguration weicht vom Checkpoint ab; Resume abgelehnt.");
            state.CcdCount = cfg.CcdCount;
            state.PausedDetail = null;
            // Erst lesen, was nach der Unterbrechung tatsächlich auf der CPU steht, dann bewerten, dann weiter.
            var foundCo = smu.ReadOffsets();
            var foundSettings = platform.Read();
            var found = ClassifyResume(state, foundCo, foundSettings, cfg.CoReference);
            state.ResumeNotes.Add(found.Note);
            log.Write("platform_resumed", new { phase = state.Phase, inFlight = state.InFlight?.Id, co = foundCo, settings = foundSettings, expected = found.Expected, note = found.Note });
            if (!found.Expected)
            {
                // Ein Zustand, den dieser Lauf nie gesetzt hat: nichts überschreiben, anhalten.
                state.InFlight = null;
                state.Phase = PlatformPhase.Halted;
                state.HaltDetail = found.Note;
                restore = false;
                store.Save(state);
            }
            else if (state.InFlight is { } open)
            {
                var part = interruptedPart?.Invoke(open.Id);
                var written = part is not null || (state.InFlightWritten ?? writeConfirmed?.Invoke(open.Id) ?? true);
                if (written || !_optimizer.ApplyUnconfirmedStart(state, open))
                    _optimizer.Apply(state, open, new Observation(OutcomeKind.SystemCrash, Math.Max(0, clock.NowMinutes - open.StartedAtMinutes),
                        Detail: written ? (part is null ? "" : $"Testteil {part}: ") + "Test war beim Start noch als laufend vermerkt"
                            : $"{UnconfirmedStart.Detail}, {UnconfirmedStart.CountsAsFailureAt} mal in Folge mit denselben Werten")
                        { Part = part, SuspectCores = part == "Leerlauf" && interruptedCore?.Invoke(open.Id) is { } woken ? [woken] : null });
                state.InFlight = null;
                store.Save(state);
            }
            if (state.Phase is not (PlatformPhase.Halted or PlatformPhase.Done) && _optimizer.ApplyGainRule(state)) store.Save(state);
            if (found.Expected && _optimizer.Begin(state, request)) store.Save(state);
        }

        while (state.PausedDetail is null && state.Phase is not (PlatformPhase.Done or PlatformPhase.Halted))
        {
            var trial = _optimizer.Next(state);
            if (trial is null) break;
            trial = trial with { StartedAtMinutes = clock.NowMinutes };
            state.InFlight = trial;
            state.InFlightWritten = false;
            state.NextTrialId = trial.Id + 1;
            store.Save(state);
            log.Write("platform_trial_started", new { trial = trial.Id, kind = trial.Kind, region = trial.Region, co = trial.Co, shaper = trial.Shaper, boostLimitMHz = trial.BoostLimitMHz, minutes = trial.Minutes });
            if (trial.Kind == PlatformTrialKind.Lift && Write(trial.Co, trial.Settings, state, "trial") is { Ok: false, CoOk: true } refused)
            {
                // Nur der Curve Shaper weicht ab: Die CPU nimmt den angehobenen Wert nicht an. Versuch überspringen, Stand wiederherstellen.
                _optimizer.SkipLift(state, trial, refused.Back.Shaper);
                state.InFlight = null;
                if (!WriteAndVerify(state, state.Co, state.Validated, "confirmed")) break;
                store.Save(state);
                continue;
            }
            if (trial.Kind == PlatformTrialKind.Deepen && Write(trial.Co, trial.Settings, state, "trial") is { Ok: false, CoOk: true } notTaken)
            {
                _optimizer.DeepenRefused(state, trial, notTaken.Back.Shaper);
                state.InFlight = null;
                if (!WriteAndVerify(state, state.Co, state.Validated, "confirmed")) break;
                store.Save(state);
                continue;
            }
            if (trial.Kind == PlatformTrialKind.Deepen) { }
            else if (state.IdleRaiseFrom is not null && trial.Kind != PlatformTrialKind.Lift)
            {
                var raised = Write(trial.Co, trial.Settings, state, "trial");
                if (!raised.Ok && raised.CoOk && _optimizer.ReplaceRefusedIdleRaise(state, trial, raised.Back))
                {
                    state.InFlight = null;
                    if (!WriteAndVerify(state, state.Co, state.Validated, "confirmed")) break;
                    store.Save(state);
                    continue;
                }
                if (!raised.Ok) { HaltOnMismatch(state, "trial"); break; }
                state.IdleRaiseFrom = null;
            }
            else if (!WriteAndVerify(state, trial.Co, trial.Settings, "trial")) break;
            // Ab hier zählt ein Absturz für die Testwerte.
            state.InFlightWritten = true;
            state.UnconfirmedStart = null;
            store.Save(state);

            Observation observation;
            try
            {
                observation = stress.Run(new TrialSpec
                {
                    Id = trial.Id, Kind = IsLong(trial.Kind) ? TrialKind.FinalValidation : TrialKind.Combo,
                    Vector = trial.Co, Minutes = trial.Minutes, StartedAtMinutes = trial.StartedAtMinutes,
                    IdleMinutes = IsLong(trial.Kind) ? cfg.FinalIdleMinutes : cfg.IdleMinutes,
                });
            }
            catch (Exception ex) when (ex is not ProcessDeathSimulation)
            {
                state.InFlight = null;
                if (cfg.PauseWhenUnclear)
                {
                    state.PausedDetail = PauseText.Error(trial.Id, ex);
                    log.Write("platform_paused", new { trial = trial.Id, detail = state.PausedDetail });
                    store.Save(state);
                    break;
                }
                state.Phase = PlatformPhase.Halted;
                state.HaltDetail = $"{ex.GetType().Name}: {ex.Message}";
                log.Write("platform_halted", new { detail = state.HaltDetail, trial = trial.Id });
                store.Save(state);
                break;
            }

            if (observation.Kind == OutcomeKind.ThermalAbort)
            {
                // Kein Stabilitätsergebnis und kein Fehler der Einstellungen: Stand unverändert lassen, Lauf ist fortsetzbar.
                state.InFlight = null;
                state.PausedDetail = $"Test {trial.Id}: {observation.Detail}";
                log.Write("platform_paused", new { trial = trial.Id, detail = observation.Detail });
                store.Save(state);
                break;
            }
            _optimizer.Apply(state, trial, observation);
            state.InFlight = null;
            if (state.Phase is not PlatformPhase.Halted && !WriteAndVerify(state, state.Co, state.Validated, "confirmed")) break;
            store.Save(state);
        }

        if (restore) Finish(state);
        store.Save(state);
        log.Write("platform_finished", new { phase = state.Phase, detail = state.HaltDetail, trials = state.TrialsRun, crashes = state.SystemCrashes });
        return state;
    }

    /// <summary>
    /// Bewertet den nach einer Unterbrechung gelesenen Zustand. Erwartet ist für jede der drei Einstellungen entweder der
    /// Ausgangswert (nach dem Ausschalten verfallen) oder ein Wert, den dieser Lauf zuletzt gesetzt hat (bestätigter Stand
    /// oder der unterbrochene Test). Alles andere hat der Lauf nicht gesetzt.
    /// </summary>
    public static (bool Expected, string Note) ClassifyResume(PlatformState state, int[] co, PlatformSettings settings, int coReference)
    {
        var open = state.InFlight;
        string Co() => co.All(v => v == coReference) ? "Ausgangswert" : co.SequenceEqual(state.Co) ? "bestätigter Stand" : open is not null && co.SequenceEqual(open.Co) ? "Wert des unterbrochenen Tests" : "UNERWARTET";
        string Shaper() => settings.Shaper.SequenceEqual(state.ShaperStart) ? "Ausgangswert" : settings.Shaper.SequenceEqual(state.Shaper) ? "bestätigter Stand" : open is not null && settings.Shaper.SequenceEqual(open.Shaper) ? "Wert des unterbrochenen Tests" : "UNERWARTET";
        string Boost() => settings.BoostLimitMHz == state.BoostStartMHz ? "Ausgangswert" : settings.BoostLimitMHz == state.BoostLimitMHz ? "bestätigter Stand" : open is not null && settings.BoostLimitMHz == open.BoostLimitMHz ? "Wert des unterbrochenen Tests" : "UNERWARTET";
        var (c, s, b) = (Co(), Shaper(), Boost());
        var note = $"Beim Fortsetzen gelesen: CO [{string.Join(" ", co)}] = {c}; Curve Shaper [{string.Join(" ", settings.Shaper)}] = {s}; Taktgrenze {settings.BoostLimitMHz} MHz = {b}.";
        var ok = c != "UNERWARTET" && s != "UNERWARTET" && b != "UNERWARTET";
        return (ok, ok ? note : note + " Mindestens ein Wert stammt nicht aus diesem Lauf; es wird nichts geschrieben.");
    }

    private static bool IsLong(PlatformTrialKind kind) => kind is PlatformTrialKind.Final or PlatformTrialKind.Stabilize or PlatformTrialKind.Trim or PlatformTrialKind.Deepen;

    private PlatformState Start(out bool restore)
    {
        restore = true;
        var initial = platform.Read();
        var state = new PlatformState
        {
            ConfigHash = cfg.Hash(), Co = (int[])cfg.StartCo.Clone(), Shaper = (int[])initial.Shaper.Clone(), ShaperStart = (int[])initial.Shaper.Clone(),
            BoostLimitMHz = initial.BoostLimitMHz, BoostStartMHz = initial.BoostLimitMHz,
            RegionResult = new string?[initial.Shaper.Length], RelaxUsed = new int[cfg.StartCo.Length], NextTrialId = cfg.FirstTrialId,
        };
        if (cfg.Stabilize)
        {
            state.Procedure = 2;
            state.Phase = PlatformPhase.Stabilize;
            // Übernommener Lauf: Die Abstürze, die diese Anhebungen begründen, sind dort schon belegt.
            var room = cfg.CoReference - cfg.StartCo.Max();
            var top = state.Shaper.Length - 1;
            var before = (int[])state.Shaper.Clone();
            if (cfg.InitialIdleLift > 0)
                for (var r = 0; r < Math.Min(PlatformConfig.IdleRegions, state.Shaper.Length); r++)
                {
                    state.Shaper[r] = Math.Max(state.Shaper[r], Math.Min(Math.Min(cfg.IdleCap, room), state.Shaper[r] + cfg.InitialIdleLift));
                    if (state.Shaper[r] > before[r]) state.RegionResult[r] = $"Beginn mit {state.Shaper[r]:+0;-0;0}: im übernommenen Lauf nach Einfrieren im Leerlauf angehoben";
                }
            if (cfg.InitialTopLift > 0 && top >= PlatformConfig.IdleRegions)
            {
                state.Shaper[top] = Math.Max(state.Shaper[top], Math.Min(Math.Min(Math.Min(cfg.TopLiftCeiling, PlatformConfig.HardTopLiftCeiling), room), state.Shaper[top] + cfg.InitialTopLift));
                if (state.Shaper[top] > before[top]) state.RegionResult[top] = $"Beginn mit {state.Shaper[top]:+0;-0;0}: Im übernommenen Lauf ist die Endprüfung ohne Anhebung abgestürzt";
            }
            if (!state.Shaper.SequenceEqual(before))
            {
                state.IdleRaiseFrom = before;
                state.StepNotes.Add($"Beginn mit Curve Shaper [{string.Join(" ", state.Shaper)}] wegen der Abstürze im übernommenen Lauf");
            }
        }
        var actual = smu.ReadOffsets();
        log.Write("platform_started", new { config = cfg, co = actual, settings = initial, procedure = state.Procedure, shaper = state.Shaper });
        if (!actual.SequenceEqual(Enumerable.Repeat(cfg.CoReference, cfg.StartCo.Length)))
        {
            // Nur lesender Preflight: ein unerwarteter Ist-Zustand wird nicht "korrigiert" und auch am Ende nicht überschrieben.
            state.Phase = PlatformPhase.Halted;
            state.HaltDetail = "Aktive CO-Werte entsprechen nicht dem Rückfallwert; der Lauf beginnt nur von dort.";
            restore = false;
            log.Write("platform_halted", new { detail = state.HaltDetail });
        }
        store.Save(state);
        return state;
    }

    private (bool Ok, bool CoOk, PlatformSettings Back) Write(int[] co, PlatformSettings settings, PlatformState state, string purpose)
    {
        PlatformGuard.Check(co, settings, state, cfg);
        smu.WriteOffsets(co);
        var coBack = smu.ReadOffsets();
        platform.Write(settings);
        var back = platform.Read();
        var coOk = coBack.SequenceEqual(co);
        var ok = coOk && back.SameAs(settings);
        log.Write("platform_write", new { purpose, co, coReadback = coBack, settings, readback = back, ok });
        return (ok, coOk, back);
    }

    private bool WriteAndVerify(PlatformState state, int[] co, PlatformSettings settings, string purpose)
    {
        if (Write(co, settings, state, purpose).Ok) return true;
        HaltOnMismatch(state, purpose);
        return false;
    }

    private void HaltOnMismatch(PlatformState state, string purpose)
    {
        state.InFlight = null;
        state.Phase = PlatformPhase.Halted;
        state.HaltDetail = $"Die nach dem Setzen gelesenen Werte weichen ab ({purpose}).";
        log.Write("platform_halted", new { detail = state.HaltDetail });
        store.Save(state);
    }

    private void Finish(PlatformState state)
    {
        var reference = Enumerable.Repeat(cfg.CoReference, cfg.StartCo.Length).ToArray();
        smu.WriteOffsets(reference);
        platform.Write(state.Initial);
        var ok = smu.ReadOffsets().SequenceEqual(reference) && platform.Read().SameAs(state.Initial);
        log.Write("platform_restore", new { co = reference, settings = state.Initial, ok });
        if (!ok) log.Write("manual_recovery_required", new { hint = "Ausgangswerte konnten nicht bestätigt wiederhergestellt werden." });
    }
}

public static class PlatformReport
{
    /// <summary>Ab diesem Abstand zwischen gemessenem Takt und Taktgrenze gilt: Die Grenze ist nicht das, was den Takt dieses CCD begrenzt.</summary>
    public const double FarBelowLimitMHz = 100;

    /// <summary>
    /// Wirkung der Phase 3 je CCD. Hintergrund: Bei einem Ryzen 9 9950X3D bleibt das CCD mit 3D-V-Cache deutlich
    /// unter der Taktgrenze, das andere knapp darunter. Ob das Anheben der Grenze ein CCD überhaupt erreicht, zeigt nur die Messung.
    /// </summary>
    public static IReadOnlyList<string> BoostPerCcd(PlatformState s, PlatformConfig cfg)
    {
        var lines = new List<string>();
        if (s.BoostBaseTopMHz is not { } baseTop) return lines;
        var inv = CultureInfo.InvariantCulture;
        var minGain = cfg.BoostMinGainMHz ?? cfg.MinGainMHz;
        lines.Add("  Takt unter leichter Last, Mittel der Kerne je CCD, vor der Anhebung -> mit dem Ergebnis:");
        for (var i = 0; i < baseTop.Length; i++)
        {
            if (baseTop[i] is not { } b) { lines.Add($"    CCD{i}: nicht gemessen"); continue; }
            var end = s.LastTopMHz is { } last && i < last.Length ? last[i] : null;
            var gap = s.BoostStartMHz - b;
            var note = gap > FarBelowLimitMHz
                ? string.Create(inv, $"lag schon vorher {gap:0} MHz unter der Taktgrenze; die Grenze begrenzt dieses CCD in dieser Last nicht, ein Anheben kann hier nichts bewirken")
                : string.Create(inv, $"Abstand zur Taktgrenze vorher {gap:0} MHz");
            var gain = end is { } e ? e - b : (double?)null;
            var effect = s.BoostLimitMHz == s.BoostStartMHz ? ""
                : gain is not { } g ? ""
                : minGain > 0 && g < minGain ? string.Create(inv, $"; kein Gewinn über der Messschwelle von {minGain:0} MHz")
                : minGain > 0 ? string.Create(inv, $"; Gewinn {g:+0;-0} MHz")
                : string.Create(inv, $"; Änderung {g:+0;-0} MHz, wegen zu großer Messstreuung nicht bewertet");
            lines.Add(string.Create(inv, $"    CCD{i}: {b:0} -> {(end is { } x ? x.ToString("0", inv) : "-")} MHz; {note}{effect}"));
        }
        if (minGain <= 0) lines.Add("  Hinweis: Die Messstreuung war für eine Gewinnaussage zu groß. Bestandene Schritte wurden übernommen; ob sie Takt bringen, ist nicht belegt.");
        return lines;
    }

    public static string Render(PlatformState s, PlatformConfig cfg, IReadOnlyList<string>? regionNames = null)
    {
        var sb = new StringBuilder();
        string Name(int r) => regionNames is not null && r < regionNames.Count ? regionNames[r] : $"Bereich {r}";
        sb.AppendLine(s.Procedure == 2 ? "Endprüfung, Stabilisieren mit dem Curve Shaper, Folgeschritte" : "Phasen 2 und 3: Curve Shaper und Taktgrenze");
        sb.AppendLine(s.Phase == PlatformPhase.Done ? (s.Procedure == 2 ? "Stand: abgeschlossen, Endprüfung bestanden" : "Stand: abgeschlossen, Schlussprüfung bestanden")
            : s.PausedDetail is not null ? $"Stand: unterbrochen ohne Stabilitätsergebnis, fortsetzbar - {s.PausedDetail}"
            : $"Stand: {s.Phase}{(s.HaltDetail is null ? "" : " - " + s.HaltDetail)}");
        if (s.IdleCoReliefs > 0) sb.AppendLine($"Einfrieren im Leerlauf: {s.IdleCoReliefs} mal alle CO-Werte um einen Punkt zurückgenommen (Curve Shaper war ausgeschöpft).");
        if (s.IdleReliefs > 0) sb.AppendLine($"Einfrieren im Leerlauf: {s.IdleReliefs} mal die unteren Taktbereiche des Curve Shapers angehoben.");
        sb.AppendLine($"Tests: {s.TrialsRun}, Systemabstürze: {s.SystemCrashes}, Dauer: {s.ElapsedMinutes:0} min");
        sb.AppendLine();
        sb.AppendLine("Curve Shaper (Start -> Ergebnis):");
        for (var r = 0; r < s.Shaper.Length; r++)
            sb.AppendLine($"  {Name(r),-10} {s.ShaperStart[r],4} -> {s.Shaper[r],4}   {s.RegionResult[r] ?? "nicht abgeschlossen"}");
        sb.AppendLine();
        if (s.LiftNotes.Count > 0)
        {
            sb.AppendLine("Anhebung des Curve Shapers für Kerne, die in Phase 1 nur durch Einfrieren gebremst wurden:");
            foreach (var n in s.LiftNotes) sb.AppendLine("  " + n);
            sb.AppendLine();
        }
        sb.AppendLine($"Taktgrenze: {s.BoostStartMHz} MHz -> {s.BoostLimitMHz} MHz   {s.BoostResult ?? (s.Phase == PlatformPhase.Done ? "" : "nicht abgeschlossen")}");
        foreach (var line in BoostPerCcd(s, cfg)) sb.AppendLine(line);
        sb.AppendLine();
        if (s.StepNotes.Count > 0)
        {
            sb.AppendLine("Schritte in ihrer Reihenfolge:");
            foreach (var n in s.StepNotes) sb.AppendLine("  " + n);
            sb.AppendLine();
        }
        sb.AppendLine(s.Procedure == 2 ? "CO je Kern (CO-Suche -> Ergebnis):" : "CO je Kern (Phase 1 -> Ergebnis):");
        for (var i = 0; i < s.Co.Length; i++)
            sb.AppendLine($"  Kern {i,2}: {cfg.StartCo[i],4} -> {s.Co[i],4}{(s.Co[i] > cfg.StartCo[i] ? (s.Procedure == 2 ? "   zurückgenommen" : "   zurückgenommen (höhere Taktgrenze oder Leerlauf)") : s.Co[i] < cfg.StartCo[i] ? "   tiefer, mit angehobenem Curve Shaper bestanden" : "")}");
        sb.AppendLine();
        if (s.ResumeNotes.Count > 0)
        {
            sb.AppendLine("Fortsetzen nach Unterbrechung:");
            foreach (var n in s.ResumeNotes) sb.AppendLine("  " + n);
            sb.AppendLine();
        }
        sb.AppendLine("Verlauf:");
        foreach (var h in s.History)
            sb.AppendLine($"  Test {h.Trial,3} {h.Kind,-8} Shaper [{string.Join(" ", h.Shaper)}] Grenze {h.BoostLimitMHz} MHz: {h.Outcome}" +
                          $"{(h.FullLoadMHz is { } f ? $", Volllast {f:0} MHz" : "")}{(h.LightLoadMHz is { } l ? $", schwere Last auf 2 Kernen {l:0} MHz" : "")}{(h.TopMHzPerCcd is { } tc ? $", leichte Last je CCD {string.Join("/", tc.Select(v => v is { } x ? x.ToString("0") : "-"))} MHz" : "")}. {h.Decision}");
        return sb.ToString();
    }
}
