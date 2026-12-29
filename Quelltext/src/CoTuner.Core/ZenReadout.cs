using System.Globalization;

namespace CoTuner.Core;

public sealed class ZenUnavailableException(string message) : Exception(message);

/// <summary>Nur lesender Zugang zu Taktgrenze und Curve Shaper.</summary>
public interface IZenReader
{
    ZenReadout Read();
}

/// <summary>Curve-Shaper-Werte eines Taktbereichs: Spannungsabstand bei niedriger, mittlerer und hoher Temperatur.</summary>
public sealed record ShaperTier(int Index, int TierId, int Low, int Medium, int High, uint Raw);

/// <summary>
/// Rohantworten der beiden Lesebefehle. Status 0 = vom Treiber als erfolgreich gemeldet.
/// Taktgrenze: erstes Argument in MHz (laut ZenStates-Core, Cpu.GetFMax).
/// Curve Shaper: die ersten fünf Argumente sind die Taktbereiche Minimum, Niedrig, Mittel, Hoch, Maximum
/// (Kommentar in Zen4Settings.cs). Aufbau eines Arguments, wie ihn der Schreibbefehl der Bibliothek
/// (SetCurveShaperMargin.cs: hoch &lt;&lt; 24 | mittel &lt;&lt; 16 | niedrig &lt;&lt; 8 | Bit 7 | Bereich) und das Programm
/// RyzenPboStudio beim Lesen verwenden: Bits 0 bis 6 Nummer des Taktbereichs, Bits 8 bis 15 Wert bei niedriger,
/// 16 bis 23 bei mittlerer, 24 bis 31 bei hoher Temperatur, jeweils mit Vorzeichen. Auf Hardware gesehen
/// ist davon nur die Nummer des Taktbereichs (0, 1, 2, 3, 4 bei Curve Shaper im Standard).
/// </summary>
public sealed record ZenReadout(string CodeName, uint SmuVersion, uint BoostLimitCommand, int BoostLimitStatus, uint[] BoostLimitArgs,
    uint CurveShaperCommand, int CurveShaperStatus, uint[] CurveShaperArgs)
{
    public static readonly string[] Tiers = ["Minimum", "Niedrig", "Mittel", "Hoch", "Maximum"];

    public uint? BoostLimitMHz => BoostLimitStatus == 0 && BoostLimitArgs.Length > 0 && BoostLimitArgs[0] is >= 1000 and <= 8000 ? BoostLimitArgs[0] : null;

    public static ShaperTier Decode(int index, uint raw) =>
        new(index, (int)(raw & 0x7F), (sbyte)(raw >> 8), (sbyte)(raw >> 16), (sbyte)(raw >> 24), raw);

    public IReadOnlyList<ShaperTier> ShaperTiers =>
        CurveShaperStatus == 0 ? CurveShaperArgs.Take(Tiers.Length).Select((raw, i) => Decode(i, raw)).ToArray() : [];

    /// <summary>Jedes Argument trägt die Nummer seines Taktbereichs. Fehlt sie, ist die Antwort nicht im erwarteten Format.</summary>
    public bool ShaperFormatRecognised => ShaperTiers.Count == Tiers.Length && ShaperTiers.All(t => t.TierId == t.Index);

    public bool CurveShaperAllZero => ShaperTiers.Count == Tiers.Length && ShaperTiers.All(t => t is { Low: 0, Medium: 0, High: 0 });

    public IEnumerable<string> Describe()
    {
        var inv = CultureInfo.InvariantCulture;
        string Version() => string.Create(inv, $"{(SmuVersion >> 16) & 0xff}.{(SmuVersion >> 8) & 0xff}.{SmuVersion & 0xff}");
        yield return $"CPU-Generation laut Treiber: {CodeName}, SMU-Version {Version()} (roh 0x{SmuVersion:X8})";
        yield return string.Create(inv, $"Taktgrenze (Befehl 0x{BoostLimitCommand:X2}): Status 0x{BoostLimitStatus:X8}, Antwort {string.Join(" ", BoostLimitArgs.Select(v => "0x" + v.ToString("X8", inv)))}");
        yield return BoostLimitMHz is { } mhz
            ? string.Create(inv, $"  Gelesene Taktgrenze: {mhz} MHz")
            : "  Keine plausible Taktgrenze gelesen (Status ungleich 0 oder Wert ausserhalb 1000 bis 8000 MHz).";
        yield return string.Create(inv, $"Curve Shaper (Befehl 0x{CurveShaperCommand:X2}): Status 0x{CurveShaperStatus:X8}");
        if (CurveShaperStatus != 0)
        {
            yield return "  Nicht gelesen.";
            yield break;
        }
        yield return "  Taktbereich   Nr.  niedrige Temp.  mittlere Temp.  hohe Temp.   roh";
        foreach (var t in ShaperTiers)
            yield return string.Create(inv, $"  {Tiers[t.Index],-12} {t.TierId,3}  {t.Low,14:+0;-0;0}  {t.Medium,14:+0;-0;0}  {t.High,10:+0;-0;0}   0x{t.Raw:X8}");
        if (CurveShaperArgs.Length > 5) yield return string.Create(inv, $"  Sechstes Argument (laut Bibliothek unbenutzt): 0x{CurveShaperArgs[5]:X8}");
        if (!ShaperFormatRecognised)
            yield return "  Die Antwort hat NICHT das erwartete Format (jedes Argument müsste die Nummer seines Taktbereichs tragen). Die Werte oben sind dann nicht verlässlich.";
        else if (CurveShaperAllZero)
            yield return "  Format erkannt, alle 15 Werte sind 0: Der Curve Shaper ist nicht in Benutzung.";
        else
            yield return "  Format erkannt, mindestens ein Wert ist nicht 0. Die Zuordnung zu den Temperaturstufen folgt der Bibliothek und ist auf diesem System nicht gegengeprüft.";
    }
}
