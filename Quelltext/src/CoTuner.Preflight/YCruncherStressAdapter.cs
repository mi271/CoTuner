using System.Text;
using CoTuner.Core;

namespace CoTuner.Preflight;

public sealed record StressRunResult(Observation Observation, string ConfigPath, string LogPath,
    LogReadResult? Log, int PassedTests, IReadOnlyList<int> AllocatedCpus, int? ExitCode, double ElapsedSeconds);

/// <summary>
/// Führt einen y-cruncher-Stresstest aus und klassifiziert das Ergebnis. Der Adapter kennt keine CO-Werte
/// und hat keinen Weg, welche zu setzen.
///
/// Ablauf: eindeutige Konfigurations- und Protokolldatei je Test und Versuch anlegen, y-cruncher starten,
/// auf das Prozessende warten (bei Zeitüberschreitung kontrolliert beenden), Protokoll robust lesen,
/// tatsächlich verwendete Prozessoren mit den angeforderten vergleichen, Ergebnis bilden.
/// Alle Dateien eines Tests bleiben erhalten.
/// </summary>
public sealed class YCruncherStressAdapter(
    IYCruncherLauncher launcher, string binaryPath, string runDirectory, string runId,
    RetryPolicy? retry = null, Action<TimeSpan>? sleep = null, int graceSeconds = 120, string? lightBinaryPath = null)
{
    private readonly RobustLogReader _reader = new(retry ?? new RetryPolicy(), sleep ?? Thread.Sleep);
    private readonly YCruncherStressLogInterpreter _interpreter = new();

    /// <summary>Bereits laufende y-cruncher-Prozesse aus dem Programmordner (für die Vorprüfung von Lastschichten).</summary>
    public IReadOnlyList<string> RunningInstances() => launcher.RunningInstances();

    public bool HasLightBinary => lightBinaryPath is not null;

    /// <param name="sibling">Lastschicht neben einem bereits laufenden eigenen Lauf: Die Prüfung auf laufende y-cruncher-Prozesse entfällt.</param>
    public StressRunResult Run(int trialId, int attempt, StressRequest request, Func<string?>? abortReason = null, bool sibling = false)
    {
        var errors = YCruncherStressConfig.Validate(request);
        if (errors.Count > 0) return Fail("Programmfehler: ungültiger Auftrag: " + string.Join(" ", errors));

        string logPath, configPath;
        try
        {
            Directory.CreateDirectory(runDirectory);
            logPath = TrialLogNaming.PathFor(runDirectory, runId, trialId, attempt);
            configPath = Path.ChangeExtension(logPath, ".cfg");
            if (File.Exists(configPath)) throw new IOException($"'{configPath}' existiert bereits.");
            File.WriteAllText(configPath, YCruncherStressConfig.Render(request), new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail("Dateizugriffsfehler: Testdateien konnten nicht angelegt werden: " + ex.Message);
        }

        var running = sibling ? [] : launcher.RunningInstances();
        if (running.Count > 0)
            return Fail("Programmfehler: y-cruncher läuft bereits (" + string.Join(", ", running) + "); kein zweiter Lasttest.", configPath, logPath);

        var timeout = TimeSpan.FromSeconds(request.SecondsTotal + graceSeconds);
        YCruncherProcessResult p;
        try
        {
            if (request.Light && lightBinaryPath is null) return Fail("Programmfehler: leichte Last angefordert, aber keine Binary dafür angegeben.", configPath, logPath);
            p = launcher.Run(new YCruncherInvocation(request.Light ? lightBinaryPath! : binaryPath, configPath, logPath, timeout, abortReason, AllowSiblings: sibling));
        }
        catch (GuardViolationException ex)
        {
            return Fail("Programmfehler: Start verweigert: " + ex.Message, configPath, logPath);
        }
        SaveOutput(logPath, ".stdout.txt", p.StdOut);
        SaveOutput(logPath, ".stderr.txt", p.StdErr);

        var minutes = p.ElapsedSeconds / 60.0;
        if (p.Aborted is not null)
        {
            // Auf Anforderung beendet: kein Urteil über die Stabilität, aber nur wenn der Prozess wirklich weg ist.
            var gone = p.TerminationConfirmed && p.LeftoverProcesses.Count == 0;
            return new StressRunResult(new Observation(gone ? OutcomeKind.ThermalAbort : OutcomeKind.ToolError, minutes,
                    Detail: gone ? "Abbruch: " + p.Aborted : "Programmfehler: Testprozess liess sich nach Abbruch (" + p.Aborted + ") nicht beenden"),
                configPath, logPath, null, 0, [], p.ExitCode, p.ElapsedSeconds);
        }
        var end = p.StartError is not null ? ProcessEnd.StartFailed
            : p.TimedOut ? (p.TerminationConfirmed && p.LeftoverProcesses.Count == 0 ? ProcessEnd.TimedOutAndTerminated : ProcessEnd.TerminationFailed)
            : p.ExitCode == 0 ? ProcessEnd.ExitedCleanly
            : ProcessEnd.ExitedAbnormally;
        var outcome = new ProcessOutcome(end, p.LeftoverProcesses.Count == 0, minutes, p.ExitCode);

        if (end is ProcessEnd.StartFailed or ProcessEnd.TerminationFailed or ProcessEnd.TimedOutAndTerminated || !outcome.ProcessTreeGone)
        {
            var o = TrialEvaluator.Evaluate(outcome, null);
            if (p.StartError is not null) o = o with { Detail = o.Detail + ": " + p.StartError };
            return new StressRunResult(o, configPath, logPath, null, 0, [], p.ExitCode, p.ElapsedSeconds);
        }

        var log = _reader.Read(logPath, _interpreter);
        var passed = 0;
        IReadOnlyList<int> allocated = [];
        if (log.Status == LogReadStatus.Complete)
        {
            string text;
            try
            {
                text = File.ReadAllText(logPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new StressRunResult(new Observation(OutcomeKind.ToolError, minutes, Detail: "Dateizugriffsfehler: " + ex.Message),
                    configPath, logPath, log, 0, [], p.ExitCode, p.ElapsedSeconds);
            }
            passed = YCruncherStressLogInterpreter.CountPassed(text);
            allocated = YCruncherStressConfig.ParseAllocatedCpus(text).ToList();
            // Ein Rechenfehler wird nie durch die Bindungsprüfung verdeckt; "bestanden" gilt nur mit richtiger Bindung.
            if (log.Verdict == LogVerdict.Passed && !allocated.SequenceEqual(request.LogicalCpus.OrderBy(c => c)))
                return new StressRunResult(new Observation(OutcomeKind.ToolError, minutes,
                        Detail: $"Programmfehler: y-cruncher rechnete auf [{string.Join(" ", allocated)}] statt auf [{string.Join(" ", request.LogicalCpus.OrderBy(c => c))}]"),
                    configPath, logPath, log, passed, allocated, p.ExitCode, p.ElapsedSeconds);
        }
        return new StressRunResult(TrialEvaluator.Evaluate(outcome, log), configPath, logPath, log, passed, allocated, p.ExitCode, p.ElapsedSeconds);

        StressRunResult Fail(string detail, string config = "", string logFile = "") =>
            new(new Observation(OutcomeKind.ToolError, 0, Detail: detail), config, logFile, null, 0, [], null, 0);
    }

    private static void SaveOutput(string logPath, string suffix, string content)
    {
        if (content.Length == 0) return;
        try
        {
            File.WriteAllText(Path.ChangeExtension(logPath, null) + suffix, content);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Zusatzausgabe ist nicht entscheidend; das eigentliche Protokoll wird gesondert gelesen.
        }
    }
}
