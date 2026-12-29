using System.Globalization;
using System.Text;

namespace CoTuner.Core;

/// <summary>Was der Inhalt eines vollständig gelesenen Testprotokolls aussagt.</summary>
public enum LogVerdict
{
    /// <summary>Protokoll ist abgeschlossen und meldet keinen Fehler.</summary>
    Passed,
    /// <summary>Protokoll enthält eine eindeutige Fehlermeldung des Testprogramms.</summary>
    ComputeError,
    /// <summary>Abschlussmarke fehlt; das Protokoll ist (noch) nicht fertig geschrieben.</summary>
    Incomplete,
    /// <summary>Inhalt entspricht nicht dem erwarteten Format.</summary>
    Unrecognized,
}

/// <summary>
/// Formatwissen über das Protokoll eines Testprogramms. Für y-cruncher wird die Implementierung erst
/// geschrieben, wenn echte Protokolle der installierten Version vorliegen; hier wird kein Format erfunden.
/// </summary>
public interface ITestLogInterpreter
{
    LogVerdict Interpret(string content);
}

public enum LogReadStatus
{
    /// <summary>Gelesen, unverändert geblieben und vom Interpreter als abgeschlossen erkannt.</summary>
    Complete,
    Missing,
    /// <summary>Von einem anderen Prozess gesperrt oder Zugriff verweigert.</summary>
    Locked,
    /// <summary>Inhalt ändert sich noch.</summary>
    StillChanging,
    Incomplete,
    /// <summary>Ungültige Zeichenkodierung, Nullbytes oder unbekanntes Format.</summary>
    Corrupt,
}

public sealed record LogReadResult(LogReadStatus Status, LogVerdict? Verdict, int Attempts, string? Error = null);

public sealed record RetryPolicy
{
    public int MaxAttempts { get; init; } = 6;
    public TimeSpan InitialDelay { get; init; } = TimeSpan.FromMilliseconds(250);
    public double Factor { get; init; } = 2.0;
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>Abstand zwischen den beiden Lesevorgängen, die identisch sein müssen.</summary>
    public TimeSpan SettleDelay { get; init; } = TimeSpan.FromMilliseconds(200);

    public TimeSpan DelayBefore(int attempt) => // attempt >= 2
        TimeSpan.FromMilliseconds(Math.Min(MaxDelay.TotalMilliseconds,
            InitialDelay.TotalMilliseconds * Math.Pow(Factor, attempt - 2)));
}

/// <summary>
/// Liest ein Testprotokoll, ohne je eine Ausnahme wegen Dateizugriffs nach aussen zu geben.
/// Anlass: Eine noch gesperrte y-cruncher-Logdatei lässt sich kurzzeitig nicht lesen; ein Werkzeug, das das
/// nicht abfängt, bricht mit einer IOException ab.
///
/// Das Protokoll gilt erst als auswertbar, wenn es zweimal im Abstand von SettleDelay bytegleich
/// gelesen wurde, gültiges UTF-8 ohne Nullbytes ist und der Interpreter die Abschlussmarke erkennt.
/// Andernfalls wird mit wachsender Wartezeit begrenzt oft wiederholt. Die Datei wird nur gelesen,
/// nie verändert, verschoben oder gelöscht.
/// </summary>
public sealed class RobustLogReader(RetryPolicy policy, Action<TimeSpan> sleep)
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public LogReadResult Read(string path, ITestLogInterpreter interpreter)
    {
        var last = new LogReadResult(LogReadStatus.Missing, null, 0);
        for (var attempt = 1; attempt <= policy.MaxAttempts; attempt++)
        {
            if (attempt > 1) sleep(policy.DelayBefore(attempt));
            last = TryOnce(path, interpreter) with { Attempts = attempt };
            if (last.Status == LogReadStatus.Complete) return last;
        }
        return last;
    }

    private LogReadResult TryOnce(string path, ITestLogInterpreter interpreter)
    {
        try
        {
            if (!File.Exists(path)) return new(LogReadStatus.Missing, null, 0);
            var first = ReadAll(path);
            sleep(policy.SettleDelay);
            var second = ReadAll(path);
            if (!first.AsSpan().SequenceEqual(second)) return new(LogReadStatus.StillChanging, null, 0);
            if (Array.IndexOf(second, (byte)0) >= 0) return new(LogReadStatus.Corrupt, null, 0, "Nullbytes im Protokoll");

            string text;
            try
            {
                text = StrictUtf8.GetString(second);
            }
            catch (DecoderFallbackException)
            {
                return new(LogReadStatus.Corrupt, null, 0, "Ungültige Zeichenkodierung");
            }

            var verdict = interpreter.Interpret(text);
            return verdict switch
            {
                LogVerdict.Incomplete => new(LogReadStatus.Incomplete, verdict, 0),
                LogVerdict.Unrecognized => new(LogReadStatus.Corrupt, verdict, 0, "Unbekanntes Format"),
                _ => new(LogReadStatus.Complete, verdict, 0),
            };
        }
        catch (FileNotFoundException)
        {
            return new(LogReadStatus.Missing, null, 0);
        }
        catch (DirectoryNotFoundException)
        {
            return new(LogReadStatus.Missing, null, 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(LogReadStatus.Locked, null, 0, ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static byte[] ReadAll(string path)
    {
        // Lesend und ohne eigene Sperre öffnen, damit der Schreiber nicht behindert wird.
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        return ms.ToArray();
    }
}

public enum ProcessEnd
{
    ExitedCleanly,
    /// <summary>Unerwartet oder mit Fehlercode beendet.</summary>
    ExitedAbnormally,
    /// <summary>Zeitlimit überschritten; Prozess wurde kontrolliert beendet.</summary>
    TimedOutAndTerminated,
    /// <summary>Zeitlimit überschritten und Beenden nicht bestätigt.</summary>
    TerminationFailed,
    StartFailed,
}

/// <param name="ProcessTreeGone">Hauptprozess und alle relevanten Kindprozesse sind nachweislich beendet.</param>
public sealed record ProcessOutcome(ProcessEnd End, bool ProcessTreeGone, double ElapsedMinutes, int? ExitCode = null);

/// <summary>
/// Führt Prozessende und Protokoll zu einem Testergebnis zusammen. Regel: Nur ein eindeutig
/// abgeschlossenes Protokoll ergibt "bestanden" oder "Rechenfehler". Alles andere ist ein
/// Werkzeugfehler: kein bestandener Test und keine CO-Korrektur.
/// </summary>
public static class TrialEvaluator
{
    public static Observation Evaluate(ProcessOutcome process, LogReadResult? log)
    {
        var t = process.ElapsedMinutes;
        switch (process.End)
        {
            case ProcessEnd.StartFailed:
                return Tool(t, "Programmfehler: Testprozess konnte nicht gestartet werden");
            case ProcessEnd.TerminationFailed:
                return Tool(t, "Programmfehler: Testprozess liess sich nach Zeitüberschreitung nicht beenden");
            case ProcessEnd.TimedOutAndTerminated:
                return new Observation(OutcomeKind.Hang, t, Detail: "Zeitlimit überschritten, Test kontrolliert beendet");
        }
        if (!process.ProcessTreeGone)
            return Tool(t, "Programmfehler: Kindprozesse laufen noch, Protokoll kann nicht endgültig sein");
        if (log is null) return Tool(t, "Programmfehler: Protokoll wurde nicht ausgewertet");

        if (log.Status != LogReadStatus.Complete)
            return Tool(t, "Dateizugriffsfehler: Protokoll " + log.Status + " nach " +
                           log.Attempts.ToString(CultureInfo.InvariantCulture) + " Versuchen" +
                           (log.Error is null ? "" : $" ({log.Error})"));

        if (log.Verdict == LogVerdict.ComputeError)
            return new Observation(OutcomeKind.ComputeError, t, Detail: "Testprogramm meldet Rechenfehler");
        if (log.Verdict == LogVerdict.Passed && process.End == ProcessEnd.ExitedCleanly)
            return new Observation(OutcomeKind.Pass, t);
        return Tool(t, $"Programmfehler: Prozessende {process.End} (Exit-Code {process.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "unbekannt"}) passt nicht zum Protokoll");
    }

    private static Observation Tool(double minutes, string detail) => new(OutcomeKind.ToolError, minutes, Detail: detail);
}

/// <summary>Eindeutige Protokolldatei je Lauf, Test und Versuch. Vorhandene Dateien werden nie überschrieben.</summary>
public static class TrialLogNaming
{
    public static string PathFor(string directory, string runId, int trialId, int attempt)
    {
        if (runId.Length == 0 || runId.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-')))
            throw new ArgumentException("runId darf nur Buchstaben, Ziffern und '-' enthalten.");
        if (trialId < 1 || attempt < 1) throw new ArgumentOutOfRangeException(nameof(trialId));
        var path = Path.Combine(directory, string.Create(CultureInfo.InvariantCulture,
            $"{runId}_trial-{trialId:D4}_attempt-{attempt:D2}.log"));
        if (File.Exists(path))
            throw new IOException($"Protokolldatei '{path}' existiert bereits; sie wird nicht überschrieben.");
        return path;
    }
}
