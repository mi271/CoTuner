using System.Text.RegularExpressions;

namespace CoTuner.Core;

/// <summary>
/// Auswertung der Konsolenausgabe des y-cruncher "Component Stress Tester" (Version 0.8.7 Build 9547).
///
/// Abgeleitet aus fehlerfreien Protokollen von y-cruncher 0.8.7 Build 9547:
///   - Kopf enthält die Zeile "Component Stress Tester".
///   - Je Test eine Zeile "Running {Tag}: Passed  Test Speed: ...".
///   - Reguläres Ende: "Test Finished. Waiting for threads to terminate...".
///
/// NICHT an einem echten Protokoll belegt ist das Aussehen eines Fehlers. Die Fehlermarken stammen aus
/// der Beschreibung im CoreCycler-Skript 0.11.0.3 ("Exception Encountered: ...",
/// "Error(s) encountered on logical core X", "Failed  Test Speed", "Errors encountered. Stopping test...").
/// Laut demselben Skript bezeichnet die dort genannte Kernnummer nicht zuverlässig den getesteten Kern;
/// sie wird deshalb hier nicht ausgewertet.
///
/// Regeln: Eine Fehlermarke ergibt ComputeError, auch ohne Abschlusszeile. "Passed" gibt es nur mit
/// Abschlusszeile, mindestens einem Test und ausschliesslich bestandenen Tests. Alles andere ist
/// Incomplete oder Unrecognized und wird damit weder als bestanden noch als Rechenfehler gewertet.
/// </summary>
public sealed partial class YCruncherStressLogInterpreter : ITestLogInterpreter
{
    public LogVerdict Interpret(string content)
    {
        var lines = YCruncherLog.Lines(content);
        if (!lines.Contains("Component Stress Tester")) return LogVerdict.Unrecognized;
        if (lines.Any(l => YCruncherLog.ErrorMarker().IsMatch(l))) return LogVerdict.ComputeError;

        var running = lines.Where(l => l.StartsWith("Running ", StringComparison.Ordinal)).ToList();
        if (running.Any(l => !PassedLine().IsMatch(l)))
            return LogVerdict.Unrecognized; // weder "Passed" noch bekannte Fehlermarke: nicht raten
        if (!lines.Any(l => l.StartsWith("Test Finished.", StringComparison.Ordinal))) return LogVerdict.Incomplete;
        return running.Count > 0 ? LogVerdict.Passed : LogVerdict.Unrecognized;
    }

    /// <summary>Anzahl bestandener Einzeltests, für das Protokoll des Tuners.</summary>
    public static int CountPassed(string content) => YCruncherLog.Lines(content).Count(l => PassedLine().IsMatch(l));

    [GeneratedRegex(@"^Running \S+: Passed(\s|$)")] private static partial Regex PassedLine();
}

/// <summary>
/// Auswertung einer normalen y-cruncher-Berechnung (hier: Pi) als kurzer Lasttest auf
/// wenigen Threads. Abgeleitet aus vollständigen und einem abgeschnittenen Protokoll von y-cruncher 0.8.7:
///   - Kopf enthält "Begin Computation:".
///   - Erfolg: Zeile "Spot Check: Good through {Stellen}".
///   - Letzte Zeile eines vollständigen Protokolls: "Validation File: ...".
/// Ein Fehlerprotokoll liegt nicht vor. Als Fehler gilt "Exception Encountered" (laut CoreCycler-Skript)
/// oder eine "Spot Check:"-Zeile, die nicht "Good through" meldet (Annahme).
/// </summary>
public sealed class YCruncherComputationLogInterpreter : ITestLogInterpreter
{
    public LogVerdict Interpret(string content)
    {
        var lines = YCruncherLog.Lines(content);
        if (!lines.Contains("Begin Computation:")) return LogVerdict.Unrecognized;
        if (lines.Any(l => YCruncherLog.ErrorMarker().IsMatch(l))) return LogVerdict.ComputeError;

        var spot = lines.Where(l => l.StartsWith("Spot Check:", StringComparison.Ordinal)).ToList();
        if (spot.Any(l => !l.StartsWith("Spot Check: Good through ", StringComparison.Ordinal))) return LogVerdict.ComputeError;
        if (spot.Count == 0 || !lines.Any(l => l.StartsWith("Validation File:", StringComparison.Ordinal)))
            return LogVerdict.Incomplete;
        return LogVerdict.Passed;
    }
}

internal static partial class YCruncherLog
{
    public static List<string> Lines(string content) =>
        content.Split('\n').Select(l => l.Trim('\r', ' ', '\t')).Where(l => l.Length > 0).ToList();

    [GeneratedRegex(@"Exception Encountered|Error\(s\) encountered|Errors encountered|^Running \S+: Failed|^Failed\s+Test Speed",
        RegexOptions.IgnoreCase)]
    public static partial Regex ErrorMarker();
}
