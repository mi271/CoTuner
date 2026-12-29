using System.Diagnostics;
using CoTuner.Core;

namespace CoTuner.Preflight;

public sealed record CommandResult(int? ExitCode, string StdOut, string StdErr, bool TimedOut = false, string? StartError = null);

public interface ICommandRunner
{
    CommandResult Run(string executable, IReadOnlyList<string> arguments, TimeSpan timeout);
}

/// <summary>Start von y-cruncher für einen Stresstest. Alle Angaben sind typisiert; freie Argumente gibt es nicht.</summary>
/// <param name="AbortReason">Wird während des Laufs regelmässig abgefragt; ein Text ungleich null beendet den Prozessbaum.</param>
/// <param name="AllowSiblings">Lastschichten: Weitere eigene y-cruncher-Läufe dürfen gleichzeitig laufen.</param>
public sealed record YCruncherInvocation(string BinaryPath, string ConfigPath, string LogPath, TimeSpan Timeout, Func<string?>? AbortReason = null,
    bool AllowSiblings = false);

/// <param name="TerminationConfirmed">Nur bei Timeout: Prozessbaum wurde nachweislich beendet.</param>
/// <param name="LeftoverProcesses">Nach dem Ende noch laufende Prozesse aus dem y-cruncher-Ordner.</param>
/// <param name="Aborted">Grund, falls der Lauf auf Anforderung (Übertemperatur) beendet wurde.</param>
public sealed record YCruncherProcessResult(int? ExitCode, bool TimedOut, bool TerminationConfirmed, string? StartError,
    double ElapsedSeconds, string StdOut, string StdErr, IReadOnlyList<string> LeftoverProcesses, string? Aborted = null);

public interface IYCruncherLauncher
{
    YCruncherProcessResult Run(YCruncherInvocation invocation);
    /// <summary>Bereits laufende Prozesse aus dem y-cruncher-Ordner (konkurrierende Lasttests).</summary>
    IReadOnlyList<string> RunningInstances();
}

/// <summary>
/// DIESE DATEI ist die einzige Stelle im gesamten Quelltext, die Prozesse startet oder beendet (ein Test
/// erzwingt das). Es gibt genau vier Eingänge, alle mit eigener Prüfung vor dem Start:
///  1. <see cref="ProcessCommandRunner"/>: ryzen-smu-cli, ausschliesslich mit lesenden Schaltern.
///  2. <see cref="YCruncherLauncher"/>: eine y-cruncher-Binary aus dem mitgelieferten Ordner, mit fest
///     vorgegebener Argumentliste (Konfigurations- und Protokolldatei).
///  3. <see cref="EventLogQueryRunner"/>: das Windows-eigene wevtutil.exe, ausschliesslich mit dem
///     lesenden Befehl "qe" auf das Protokoll "System".
///  4. <see cref="SmuSingleCoreWriter"/>: ryzen-smu-cli mit "--offset {Kern}:{Wert}" für genau einen Kern
///     und nur für die dort fest eingebauten Kombinationen.
/// Keine Shell, keine Argumentverkettung. Start-, Zeit- und Ausgabeprobleme werden im Ergebnis gemeldet,
/// nicht als Ausnahme.
/// </summary>
internal static class ProcessHost
{
    internal sealed record Result(int? ExitCode, string StdOut, string StdErr, bool TimedOut, bool TerminationConfirmed,
        string? StartError, double ElapsedSeconds, string? Aborted = null);

    internal static Result Run(ProcessStartInfo psi, TimeSpan timeout, Func<string?>? abortReason = null)
    {
        psi.UseShellExecute = false;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.CreateNoWindow = true;
        var watch = Stopwatch.StartNew();

        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new InvalidOperationException("Process.Start lieferte null");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return new Result(null, "", "", false, false, ex.Message, watch.Elapsed.TotalSeconds);
        }

        using (process)
        {
            try
            {
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                // In kurzen Abschnitten warten, damit eine Abbruchanforderung (Übertemperatur) zeitnah wirkt.
                string? aborted = null;
                var exited = false;
                while (!exited && aborted is null && watch.Elapsed < timeout)
                {
                    var slice = TimeSpan.FromMilliseconds(Math.Clamp((timeout - watch.Elapsed).TotalMilliseconds, 1, 250));
                    exited = process.WaitForExit(slice);
                    if (!exited) aborted = abortReason?.Invoke();
                }
                if (!exited)
                {
                    var confirmed = false;
                    try
                    {
                        process.Kill(entireProcessTree: true);
                        confirmed = process.WaitForExit(TimeSpan.FromSeconds(10));
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                    {
                        // Prozess war bereits beendet oder liess sich nicht beenden; "confirmed" bleibt falsch.
                    }
                    return new Result(null, Completed(stdout), Completed(stderr), aborted is null, confirmed, null, watch.Elapsed.TotalSeconds, aborted);
                }
                process.WaitForExit(); // Ausgabeströme vollständig leeren
                return new Result(process.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult(),
                    false, true, null, watch.Elapsed.TotalSeconds);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or AggregateException)
            {
                return new Result(null, "", "", false, false, "Ausgabe nicht lesbar: " + ex.Message, watch.Elapsed.TotalSeconds);
            }
        }
    }

    private static string Completed(Task<string> task) =>
        task.Wait(TimeSpan.FromSeconds(2)) && task.IsCompletedSuccessfully ? task.Result : "";

    /// <summary>Laufende Prozesse, deren Programmdatei unterhalb des Ordners liegt. Nicht lesbare Prozesse werden übergangen.</summary>
    internal static List<string> ProcessesUnder(string directory)
    {
        var prefix = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var found = new List<string>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try
                {
                    var file = p.MainModule?.FileName;
                    if (file is not null && Path.GetFullPath(file).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        found.Add($"{Path.GetFileName(file)} (PID {p.Id})");
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
                {
                    // Systemprozess oder inzwischen beendet.
                }
            }
        }
        return found;
    }
}

/// <summary>Eingang 1: ryzen-smu-cli, nur lesende Schalter.</summary>
public sealed class ProcessCommandRunner : ICommandRunner
{
    public CommandResult Run(string executable, IReadOnlyList<string> arguments, TimeSpan timeout)
    {
        RyzenSmuCliContract.EnsureReadOnly(arguments); // wirft GuardViolationException, bevor irgendetwas startet

        var psi = new ProcessStartInfo(executable);
        foreach (var a in arguments) psi.ArgumentList.Add(a);
        // Die CLI ist für .NET 8 gebaut, installiert ist Runtime 11 (Übergabe Abschnitt 5). Gilt nur für diesen Kindprozess.
        psi.Environment["DOTNET_ROLL_FORWARD"] = "Major";

        var r = ProcessHost.Run(psi, timeout);
        return r.TimedOut
            ? new CommandResult(null, "", "", TimedOut: true)
            : new CommandResult(r.ExitCode, r.StdOut, r.StdErr, StartError: r.StartError);
    }
}

/// <summary>
/// Eingang 2: y-cruncher. Gestartet wird nur eine Datei aus "{y-cruncher-Ordner}/Binaries", und zwar mit
/// den Startoptionen aus "Command Lines.txt" der mitgelieferten Version:
///   skip-warnings pause:-2 priority:-1 colors:0 status:none logfile:{Protokoll} config {Konfiguration}
/// Die Binary wird direkt gestartet (wie in CoreCycler), nicht über den Verteiler y-cruncher.exe, damit
/// kein unbeaufsichtigter Kindprozess entsteht.
/// </summary>
public sealed class YCruncherLauncher(string yCruncherDirectory) : IYCruncherLauncher
{
    private readonly string _dir = Path.GetFullPath(yCruncherDirectory);
    private readonly object _gate = new();
    private int _active; // eigene, gerade laufende y-cruncher-Läufe (Lastschichten laufen gleichzeitig)

    public IReadOnlyList<string> RunningInstances() => ProcessHost.ProcessesUnder(_dir);

    public YCruncherProcessResult Run(YCruncherInvocation inv)
    {
        var binary = Path.GetFullPath(inv.BinaryPath);
        var binaries = Path.Combine(_dir, "Binaries") + Path.DirectorySeparatorChar;
        if (!binary.StartsWith(binaries, StringComparison.OrdinalIgnoreCase) || !File.Exists(binary))
            throw new GuardViolationException($"'{inv.BinaryPath}' ist keine vorhandene Datei im mitgelieferten y-cruncher-Ordner.");
        if (!File.Exists(inv.ConfigPath)) throw new GuardViolationException("Konfigurationsdatei fehlt.");
        if (File.Exists(inv.LogPath)) throw new GuardViolationException("Protokolldatei existiert bereits; sie wird nicht überschrieben.");
        if (inv.Timeout <= TimeSpan.Zero || inv.Timeout > TimeSpan.FromHours(5)) throw new GuardViolationException("Ungültiges Zeitlimit.");

        // Arbeitsverzeichnis ist der Ablageordner des Tests, damit y-cruncher nichts in den geprüften Programmordner schreibt.
        var psi = new ProcessStartInfo(binary) { WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(inv.LogPath))! };
        foreach (var a in new[]
                 {
                     "skip-warnings", "pause:-2", "priority:-1", "colors:0", "status:none",
                     "logfile:" + Path.GetFullPath(inv.LogPath), "config", Path.GetFullPath(inv.ConfigPath),
                 })
            psi.ArgumentList.Add(a);

        lock (_gate)
        {
            if (_active > 0 && !inv.AllowSiblings) throw new GuardViolationException("Es läuft bereits ein eigener Lasttest; gleichzeitige Läufe sind nur als Lastschichten zulässig.");
            _active++;
        }
        ProcessHost.Result r;
        try
        {
            r = ProcessHost.Run(psi, inv.Timeout, inv.AbortReason);
        }
        finally
        {
            lock (_gate) _active--;
        }
        // Nach dem Ende kurz warten, ob noch Prozesse aus dem Ordner laufen (zum Beispiel Hilfsprozesse).
        // Solange andere eigene Lastschichten laufen, lässt sich das nicht unterscheiden; dann prüft es die
        // Schicht, die als letzte endet. Die Sperre verhindert, dass währenddessen eine neue Schicht startet.
        IReadOnlyList<string> leftovers = [];
        lock (_gate)
        {
            if (_active == 0)
            {
                leftovers = ProcessHost.ProcessesUnder(_dir);
                for (var i = 0; i < 20 && leftovers.Count > 0; i++)
                {
                    Thread.Sleep(250);
                    leftovers = ProcessHost.ProcessesUnder(_dir);
                }
            }
        }
        return new YCruncherProcessResult(r.ExitCode, r.TimedOut, r.TerminationConfirmed, r.StartError,
            r.ElapsedSeconds, r.StdOut, r.StdErr, leftovers, r.Aborted);
    }
}

public interface IEventLogQuery
{
    /// <summary>Ereignisse des Protokolls "System" seit dem Zeitpunkt, neueste zuerst. Wirft nicht; Fehler stehen im Ergebnis.</summary>
    CommandResult Query(bool wheaOnly, DateTime sinceUtc, int maxEvents);
}

/// <summary>
/// Eingang 3: Windows-Ereignisprotokoll lesen. Gestartet wird nur wevtutil.exe aus dem Windows-Systemordner
/// mit fester Argumentliste: qe System /q:{Abfrage} /f:xml /e:Events /rd:true /c:{Anzahl}.
/// "qe" (query-events) liest nur. Die Abfrage entsteht aus einer Zeit und einem festen Anbieternamen.
/// </summary>
public sealed class EventLogQueryRunner : IEventLogQuery
{
    public CommandResult Query(bool wheaOnly, DateTime sinceUtc, int maxEvents)
    {
        if (maxEvents is < 1 or > 1000) throw new GuardViolationException("Ungültige Anzahl Ereignisse.");
        var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "wevtutil.exe");
        if (!OperatingSystem.IsWindows() || !File.Exists(exe))
            return new CommandResult(null, "", "", StartError: "wevtutil.exe nicht vorhanden (kein Windows?).");
        var psi = new ProcessStartInfo(exe);
        foreach (var a in new[]
                 {
                     "qe", "System", "/q:" + SystemEventLog.BuildQuery(wheaOnly, sinceUtc), "/f:xml", "/e:Events", "/rd:true",
                     "/c:" + maxEvents.ToString(System.Globalization.CultureInfo.InvariantCulture),
                 })
            psi.ArgumentList.Add(a);
        var r = ProcessHost.Run(psi, TimeSpan.FromSeconds(60));
        return r.TimedOut
            ? new CommandResult(null, "", "", TimedOut: true)
            : new CommandResult(r.ExitCode, r.StdOut, r.StdErr, StartError: r.StartError);
    }
}

public interface ISmuSingleCoreWriter
{
    /// <summary>Setzt den CO-Wert genau eines Kerns. Wirft GuardViolationException bei unzulässigem Kern oder Wert.</summary>
    CommandResult SetSingleCore(string executable, int core, int offset);
}

/// <summary>
/// Eingang 4: der EINZIGE Schreibweg zur CPU im gesamten Quelltext. Der Umfang ist hier fest eingebaut.
/// Das Programm soll für JEDEN Kern selbstständig die tiefste stabile Absenkung finden. Deshalb gilt: jeder Kern 0 bis 15, Werte von <see cref="HardFloor"/> bis 0. Positive Werte und Werte ausserhalb
/// des Wertebereichs kann das Programm nicht schreiben.
/// Jede andere Kombination scheitert vor dem Prozessstart. Je Aufruf genau ein Kern.
/// Argumentform laut Quelltext der CLI: --offset {Kern}:{Wert}.
/// </summary>
public sealed class SmuSingleCoreWriter : ISmuSingleCoreWriter
{
    public const int MaxCore = 15;
    /// <summary>
    /// Tiefster Wert, den das Programm schreiben kann. Das ist keine gewählte Sicherheitsgrenze (eine feste Untergrenze gibt es
    /// nach dem Entwurf nicht), sondern der Wertebereich des Curve
    /// Optimizer bei Ryzen 7000/9000 (Betrag bis 50). ANNAHME, auf Hardware nicht geprüft; die CLI selbst
    /// prüft keinen Bereich. Deshalb wird jeder geschriebene Wert zurückgelesen.
    /// </summary>
    public const int HardFloor = -50;

    public static bool IsAllowed(int core, int offset) =>
        core is >= 0 and <= MaxCore && offset is >= HardFloor and <= 0;

    public CommandResult SetSingleCore(string executable, int core, int offset)
    {
        if (!IsAllowed(core, offset)) throw new GuardViolationException($"CO-Wert {offset} auf Kern {core} liegt ausserhalb des zulässigen Umfangs.");
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var psi = new ProcessStartInfo(executable);
        psi.ArgumentList.Add("--offset");
        psi.ArgumentList.Add(core.ToString(inv) + ":" + offset.ToString(inv));
        psi.Environment["DOTNET_ROLL_FORWARD"] = "Major";
        var r = ProcessHost.Run(psi, TimeSpan.FromSeconds(30));
        return r.TimedOut
            ? new CommandResult(null, "", "", TimedOut: true)
            : new CommandResult(r.ExitCode, r.StdOut, r.StdErr, StartError: r.StartError);
    }
}
