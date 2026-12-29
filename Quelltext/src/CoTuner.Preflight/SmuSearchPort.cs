using CoTuner.Core;

namespace CoTuner.Preflight;

/// <summary>
/// CO-Schnittstelle des Suchlaufs auf der echten CPU. Lesen über die lesenden Schalter der CLI, Schreiben
/// ausschliesslich über <see cref="ISmuSingleCoreWriter"/>, also je Kern einzeln und nur im dort fest
/// eingebauten Umfang. Ein Vektor, der irgendwo ausserhalb dieses Umfangs liegt, wird
/// vollständig abgelehnt, bevor der erste Kern geschrieben wird.
/// Ob ein Schreibvorgang gewirkt hat, entscheidet nicht der Exit-Code, sondern das Zurücklesen im Ablauf.
/// </summary>
public sealed class CliSmuPort(ICommandRunner reader, ISmuSingleCoreWriter writer, string cliExe, int coreCount = 16,
    Func<int, int, bool>? allowed = null) : ISmuPort
{
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);
    private readonly Func<int, int, bool> _allowed = allowed ?? SmuSingleCoreWriter.IsAllowed;

    public List<string> WriteProblems { get; } = [];

    public int[] ReadOffsets()
    {
        var r = reader.Run(cliExe, ["--get-offsets-terse"], ReadTimeout);
        if (r.ExitCode != 0 || r.TimedOut || r.StartError is not null)
            throw new SmuUnavailableException("CO-Werte nicht lesbar: " + (r.StartError ?? (r.TimedOut ? "Zeitüberschreitung" : $"Exit-Code {r.ExitCode} {r.StdErr.Trim()}")));
        try
        {
            return RyzenSmuCliContract.ParseOffsetsTerse(r.StdOut, coreCount);
        }
        catch (FormatException ex)
        {
            throw new SmuUnavailableException("CO-Werte nicht auswertbar: " + ex.Message);
        }
    }

    public void WriteOffsets(IReadOnlyList<int> offsets)
    {
        if (offsets.Count != coreCount) throw new GuardViolationException($"Vektor hat {offsets.Count} statt {coreCount} Werte.");
        for (var core = 0; core < coreCount; core++)
            if (!_allowed(core, offsets[core]))
                throw new GuardViolationException($"CO-Wert {offsets[core]} auf Kern {core} liegt ausserhalb des zulässigen Umfangs; es wurde nichts geschrieben.");
        var current = ReadOffsets();
        for (var core = 0; core < coreCount; core++)
        {
            if (current[core] == offsets[core]) continue;
            var r = writer.SetSingleCore(cliExe, core, offsets[core]);
            if (r.ExitCode != 0)
                WriteProblems.Add($"Kern {core} auf {offsets[core]}: " + (r.StartError ?? (r.TimedOut ? "Zeitüberschreitung" : $"Exit-Code {r.ExitCode} {r.StdErr.Trim()}")));
        }
    }
}

public sealed class SmuUnavailableException(string message) : Exception(message);
