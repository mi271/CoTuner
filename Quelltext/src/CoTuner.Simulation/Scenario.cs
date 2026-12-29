using System.Text.Json;
using CoTuner.Core;

namespace CoTuner.Simulation;

/// <summary>
/// Frei erfundene Eigenschaften einer simulierten CPU. Die Werte sind KEINE Messwerte und sagen nichts
/// über eine reale CPU aus; sie dienen nur dazu, die Ablauflogik reproduzierbar zu prüfen.
/// </summary>
public sealed record Scenario
{
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    /// <summary>Negativster stabiler Wert je Kern unter Einzelkernlast.</summary>
    public int[] SingleThreshold { get; init; } = [];
    /// <summary>Negativster stabiler Wert je Kern im Kombinationstest; leer = wie SingleThreshold.</summary>
    public int[] ComboThreshold { get; init; } = [];
    /// <summary>CO-Werte nach (simuliertem) Neustart.</summary>
    public int BootOffset { get; init; } = 0;
    /// <summary>CO-Werte nach Neustart je Kern; leer = BootOffset für alle Kerne.</summary>
    public int[] BootOffsetPerCore { get; init; } = [];

    public int[] BootVector() => BootOffsetPerCore.Length != 0 ? (int[])BootOffsetPerCore.Clone() : Enumerable.Repeat(BootOffset, CoreCount).ToArray();
    /// <summary>Fehlerrate je Minute, wenn ein Kern einen Schritt jenseits seiner Grenze steht.</summary>
    public double HazardPerMinuteAtOneStep { get; init; } = 0.05;
    /// <summary>Faktor der Fehlerrate je weiterem Schritt.</summary>
    public double HazardGrowth { get; init; } = 3.0;
    /// <summary>Fehlerrate je Minute und Kern diesseits der Grenze (Zufallsfehler).</summary>
    public double NoiseHazardPerMinute { get; init; } = 0.0;
    public double WeightComputeError { get; init; } = 0.5;
    public double WeightWhea { get; init; } = 0.2;
    public double WeightSystemCrash { get; init; } = 0.2;
    public double WeightHang { get; init; } = 0.1;
    public double RebootMinutes { get; init; } = 3;
    public double HangDetectionMinutes { get; init; } = 5;

    /// <summary>Nachbildung von Curve Shaper und Taktgrenze; null = nicht nachgebildet (Phase 1 allein).</summary>
    public PlatformModel? Platform { get; init; }

    public int CoreCount => SingleThreshold.Length;

    public int EffectiveComboThreshold(int core) =>
        ComboThreshold.Length == 0 ? SingleThreshold[core] : Math.Max(SingleThreshold[core], ComboThreshold[core]);

    public static Scenario Load(string path) =>
        JsonSerializer.Deserialize<Scenario>(File.ReadAllText(path), Json.Options)
        ?? throw new InvalidDataException("Szenario leer.");

    public IReadOnlyList<string> Validate()
    {
        var e = new List<string>();
        if (CoreCount == 0) e.Add("SingleThreshold fehlt.");
        if (BootOffsetPerCore.Length != 0 && BootOffsetPerCore.Length != CoreCount) e.Add("BootOffsetPerCore hat falsche Länge.");
        if (ComboThreshold.Length != 0 && ComboThreshold.Length != CoreCount) e.Add("ComboThreshold hat falsche Länge.");
        if (HazardPerMinuteAtOneStep <= 0 || HazardGrowth < 1 || NoiseHazardPerMinute < 0) e.Add("Ungültige Fehlerraten.");
        if (WeightComputeError < 0 || WeightWhea < 0 || WeightSystemCrash < 0 || WeightHang < 0 ||
            WeightComputeError + WeightWhea + WeightSystemCrash + WeightHang <= 0) e.Add("Ungültige Gewichte.");
        if (Platform is not null) e.AddRange(Platform.Validate(CoreCount));
        return e;
    }
}

/// <summary>
/// Frei erfundenes Modell für Curve Shaper und Taktgrenze. KEINE Messwerte. Annahmen des Modells:
/// CO und Curve Shaper addieren sich je Bereich; jeder Kern hat je Bereich eine eigene Grenze; eine höhere
/// Taktgrenze verträgt ein Kern nur bis zu einer Reserve, die mit jedem zurückgenommenen CO-Punkt wächst.
/// </summary>
public sealed record PlatformModel
{
    public int StockBoostLimitMHz { get; init; } = 5700;
    /// <summary>Curve-Shaper-Werte nach Neustart, ein Wert je Bereich.</summary>
    public int[] BootShaper { get; init; } = [0, 0, 0, 0, 0];
    /// <summary>Je Kern und Bereich: wie viele Punkte der Bereich tiefer verträgt als die Grenze des Kerns im Kombinationstest.</summary>
    public int[][] RegionSlack { get; init; } = [];
    /// <summary>Je Kern: verträgliche Anhebung der Taktgrenze in MHz an seiner CO-Grenze.</summary>
    public int[] BoostHeadroomMHz { get; init; } = [];
    /// <summary>Zusätzliche verträgliche Anhebung je zurückgenommenem CO-Punkt.</summary>
    public int HeadroomPerCoPointMHz { get; init; } = 15;
    /// <summary>Je Kern: Takt bei geringer Last mit CO 0 ohne Begrenzung durch die Taktgrenze.</summary>
    public double[] LightBaseMHz { get; init; } = [];
    public double LightMHzPerCoPoint { get; init; } = 8;
    public double FullBaseMHz { get; init; } = 4500;
    /// <summary>Je Bereich: Gewinn des Volllasttakts je Punkt Absenkung.</summary>
    public double[] FullMHzPerShaperPoint { get; init; } = [];
    /// <summary>Welcher Bereich den Takt bei geringer Last bestimmt (Standard: der letzte).</summary>
    public int LightRegion { get; init; } = -1;

    public int Regions => BootShaper.Length;

    public IEnumerable<string> Validate(int coreCount)
    {
        if (Regions == 0) yield return "Platform.BootShaper fehlt.";
        if (RegionSlack.Length != coreCount || RegionSlack.Any(r => r.Length != Regions || r.Any(v => v < 0))) yield return "Platform.RegionSlack passt nicht zu Kernen und Bereichen.";
        if (BoostHeadroomMHz.Length != coreCount) yield return "Platform.BoostHeadroomMHz hat falsche Länge.";
        if (LightBaseMHz.Length != coreCount) yield return "Platform.LightBaseMHz hat falsche Länge.";
        if (FullMHzPerShaperPoint.Length != Regions) yield return "Platform.FullMHzPerShaperPoint hat falsche Länge.";
    }
}
