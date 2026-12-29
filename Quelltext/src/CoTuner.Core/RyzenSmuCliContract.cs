using System.Globalization;
using System.Text.RegularExpressions;

namespace CoTuner.Core;

/// <summary>
/// Schnittstellenwissen über ryzen-smu-cli, abgeleitet aus dem Quelltext (Program.cs) des Commits
/// 4eef23b4093fa8f27a2f6c12dee24fb3bddf30e5 von github.com/sp00n/ryzen-smu-cli. Das ist der Commit,
/// den die mitgelieferte Version 0.1.5.0-sp00n im Versionsstring trägt.
///
/// Diese Klasse startet keinen Prozess. Sie enthält nur Parser und Prüfungen, die ohne Hardware testbar sind.
///
/// Aus dem Quelltext belegte Eigenschaften, die für die spätere Anbindung wichtig sind:
///  - Die CLI liefert nach einem Schreibversuch Exit-Code 0 und die Meldung "Set logical core ...",
///    ohne den Rückgabewert des SMU-Aufrufs zu prüfen. Erfolg ist nur per Readback feststellbar.
///  - --get-offsets-terse lässt Kerne, deren Wert nicht lesbar ist, stillschweigend aus. Die Anzahl der
///    Werte muss deshalb geprüft werden.
///  - Mehrere Schalter in einem Aufruf werden nacheinander ausgeführt (erst schreiben, dann lesen).
/// </summary>
public static partial class RyzenSmuCliContract
{
    public const string VerifiedCommit = "4eef23b4093fa8f27a2f6c12dee24fb3bddf30e5";
    public const string VerifiedVersion = "0.1.5.0-sp00n+" + VerifiedCommit;

    public static readonly IReadOnlySet<string> ReadOnlySwitches = new HashSet<string>
    {
        "--version", "--get-offsets-terse", "--get-pbo-scalar", "--get-enabled-cores", "--get-physical-cores",
    };

    /// <summary>Im Tool grundsätzlich nicht zulässig (Übergabe Abschnitt 5 und 7).</summary>
    public static readonly IReadOnlySet<string> ForbiddenSwitches = new HashSet<string>
    {
        "--set-pbo-scalar", "--disable-cores", "--enable-all-cores",
    };

    /// <summary>Exit-Codes laut Quelltext. 0 bedeutet nicht, dass ein Schreibvorgang wirksam wurde.</summary>
    public static readonly IReadOnlyDictionary<int, string> ExitCodes = new Dictionary<int, string>
    {
        [0] = "Aufruf beendet (kein Erfolgsnachweis für Schreibvorgänge)",
        [1] = "Keine Administratorrechte",
        [2] = "ZenStates-Core konnte nicht initialisiert werden",
        [3] = "CPU unterstützt keine PBO-Offsets",
        [4] = "Format des Offset-Arguments ungültig",
        [5] = "Mehr Offsets als aktive Kerne",
        [6] = "Kernnummer ausserhalb des Bereichs",
        [7] = "Downcore-Option nicht vorhanden",
        [8] = "Kernzuordnung fehlgeschlagen",
    };

    /// <summary>Wirft, wenn die Argumentliste etwas anderes als lesende Schalter enthält.</summary>
    public static void EnsureReadOnly(IEnumerable<string> args)
    {
        foreach (var a in args)
            if (!ReadOnlySwitches.Contains(a))
                throw new GuardViolationException($"Argument '{a}' ist im read-only Preflight nicht zulässig.");
    }

    /// <summary>Ausgabe von --get-offsets-terse: Zeile "Current PBO offsets:", danach eine CSV-Zeile.</summary>
    public static int[] ParseOffsetsTerse(string stdout, int expectedCores)
    {
        var lines = SplitLines(stdout);
        if (lines.Any(l => l.StartsWith("You have manually disabled cores", StringComparison.Ordinal)))
            throw new FormatException("CLI meldet deaktivierte Kerne; Offsets unvollständig.");
        var idx = Array.IndexOf(lines, "Current PBO offsets:");
        if (idx < 0 || idx + 1 >= lines.Length) throw new FormatException("Kopfzeile 'Current PBO offsets:' fehlt.");
        var csv = lines[idx + 1];
        if (!OffsetCsv().IsMatch(csv)) throw new FormatException($"Unerwartete Offset-Zeile: '{csv}'.");
        var values = csv.Split(',').Select(v => int.Parse(v, CultureInfo.InvariantCulture)).ToArray();
        if (values.Length != expectedCores)
            throw new FormatException($"{values.Length} Offsets gelesen, {expectedCores} erwartet.");
        return values;
    }

    /// <summary>Ausgabe von --get-pbo-scalar: "Current PBO scalar: N".</summary>
    public static int ParsePboScalar(string stdout)
    {
        foreach (var l in SplitLines(stdout))
            if (ScalarLine().Match(l) is { Success: true } m)
                return int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        throw new FormatException("Zeile 'Current PBO scalar: N' fehlt.");
    }

    /// <summary>Ausgabe von --get-enabled-cores: je Kern "Core N: Enabled" oder "Core N: Disabled".</summary>
    public static bool[] ParseEnabledCores(string stdout)
    {
        var result = new List<bool>();
        foreach (var l in SplitLines(stdout))
        {
            var m = CoreLine().Match(l);
            if (!m.Success) throw new FormatException($"Unerwartete Zeile: '{l}'.");
            if (int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) != result.Count)
                throw new FormatException("Kernnummern nicht lückenlos aufsteigend.");
            result.Add(m.Groups[2].Value == "Enabled");
        }
        if (result.Count == 0) throw new FormatException("Keine Kernzeilen gefunden.");
        return result.ToArray();
    }

    /// <summary>
    /// Wert für --offset in der Form "0:-10,1:0,...". Die Form mit Kernnummer wird verwendet, weil jede
    /// Zuordnung ausgeschrieben ist und der Wert nie mit einem Minuszeichen beginnt. Die CLI akzeptiert
    /// laut Quelltext höchstens zweistellige Kernnummern und Offsets ohne Pluszeichen.
    /// </summary>
    public static string FormatOffsetArgument(IReadOnlyList<int> offsets)
    {
        if (offsets.Count is < 1 or > 32) throw new GuardViolationException("Ungültige Anzahl Offsets.");
        if (offsets.Any(o => o is < TunerConfig.AbsoluteMinOffset or > 0))
            throw new GuardViolationException("Offset ausserhalb des zulässigen Bereichs.");
        var arg = string.Join(",", offsets.Select((o, i) =>
            i.ToString(CultureInfo.InvariantCulture) + ":" + o.ToString(CultureInfo.InvariantCulture)));
        if (!CliOffsetArgument().IsMatch(arg)) throw new GuardViolationException("Argument entspricht nicht dem CLI-Format.");
        return arg;
    }

    private static string[] SplitLines(string s) =>
        s.Split('\n').Select(l => l.Trim('\r', ' ', '\t')).Where(l => l.Length > 0).ToArray();

    [GeneratedRegex(@"^-?\d{1,2}(,-?\d{1,2})*$")] private static partial Regex OffsetCsv();
    [GeneratedRegex(@"^Current PBO scalar: (\d{1,2})$")] private static partial Regex ScalarLine();
    [GeneratedRegex(@"^Core (\d{1,2}): (Enabled|Disabled)$")] private static partial Regex CoreLine();
    // Identisch zum Prüfausdruck in Program.cs der CLI.
    [GeneratedRegex(@"^(-?\d{1,2}(,-?\d{1,2})*|\d{1,2}:-?\d{1,2}(,\d{1,2}:-?\d{1,2})*)$")]
    private static partial Regex CliOffsetArgument();
}
