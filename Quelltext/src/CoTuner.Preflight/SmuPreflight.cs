using System.Globalization;
using System.Text;
using CoTuner.Core;

namespace CoTuner.Preflight;

public enum Severity { Blocker, Warning }

public sealed record Finding(Severity Severity, string Check, string Message);

public sealed record PreflightReport
{
    public string? Version { get; init; }
    public bool[]? EnabledCores { get; init; }
    public int? PboScalar { get; init; }
    public int[]? Offsets { get; init; }
    public List<Finding> Findings { get; init; } = [];
    /// <summary>Jeder ausgeführte Aufruf mit Exit-Code, zur Nachvollziehbarkeit.</summary>
    public List<string> Calls { get; init; } = [];

    public bool Ok => Findings.All(f => f.Severity != Severity.Blocker);

    public string Text()
    {
        var sb = new StringBuilder();
        sb.AppendLine("Read-only Preflight (es wurde nichts geschrieben)");
        sb.AppendLine($"CLI-Version:     {Version ?? "nicht ermittelt"}");
        sb.AppendLine($"Aktive Kerne:    {(EnabledCores is null ? "nicht ermittelt" : $"{EnabledCores.Count(e => e)} von {EnabledCores.Length}")}");
        sb.AppendLine($"PBO Scalar:      {PboScalar?.ToString(CultureInfo.InvariantCulture) ?? "nicht ermittelt"}");
        sb.AppendLine($"CO-Werte:        {(Offsets is null ? "nicht ermittelt" : string.Join(",", Offsets))}");
        sb.AppendLine();
        foreach (var c in Calls) sb.AppendLine("Aufruf: " + c);
        sb.AppendLine();
        if (Findings.Count == 0) sb.AppendLine("Keine Befunde.");
        foreach (var f in Findings) sb.AppendLine($"[{(f.Severity == Severity.Blocker ? "STOPP" : "Hinweis")}] {f.Check}: {f.Message}");
        sb.AppendLine();
        sb.AppendLine(Ok ? "Ergebnis: Ausgangszustand entspricht der Konfiguration." : "Ergebnis: NICHT startbereit.");
        return sb.ToString();
    }
}

/// <summary>
/// Liest den Ist-Zustand über ryzen-smu-cli und vergleicht ihn mit der Konfiguration. Jeder Schalter
/// wird einzeln aufgerufen. Es werden ausschließlich die fünf lesenden Schalter verwendet.
/// Hinweis: Auch lesende Aufrufe sprechen die SMU über den Treiber an (die CLI liest beim Start die
/// CO-Werte aller Kerne, um die Kernzuordnung zu bilden). "Read-only" heißt: kein Schreibkommando.
/// </summary>
public sealed class SmuPreflight(ICommandRunner runner, string cliPath, TimeSpan? timeoutPerCall = null)
{
    private readonly TimeSpan _timeout = timeoutPerCall ?? TimeSpan.FromSeconds(30);

    public PreflightReport Run(TunerConfig cfg, int expectedPboScalar = 1)
    {
        var report = new PreflightReport();
        var findings = report.Findings;

        var version = Call(report, "--version");
        string? versionText = null;
        if (version is not null)
        {
            versionText = version.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);
            if (versionText != RyzenSmuCliContract.VerifiedVersion)
                findings.Add(new(Severity.Blocker, "Version",
                    $"'{versionText}' ist nicht die geprüfte Version {RyzenSmuCliContract.VerifiedVersion}. Schnittstelle zuerst neu prüfen."));
        }

        bool[]? enabled = null;
        if (Call(report, "--get-enabled-cores") is { } enabledOut)
            enabled = Parse(findings, "Kerne", () => RyzenSmuCliContract.ParseEnabledCores(enabledOut));
        // Prozessoren mit 6 Kernen je CCD haben 8 Kernplätze je CCD, von denen 2 ab Werk abgeschaltet sind: Es zählt die Zahl der aktiven.
        if (enabled is not null && enabled.Count(e => e) != cfg.CoreCount)
            findings.Add(new(Severity.Blocker, "Kerne",
                $"{enabled.Count(e => e)} von {enabled.Length} Kernplätzen aktiv, erwartet {cfg.CoreCount} aktive Kerne."));

        int? scalar = null;
        if (Call(report, "--get-pbo-scalar") is { } scalarOut)
            scalar = Parse(findings, "PBO Scalar", () => (int?)RyzenSmuCliContract.ParsePboScalar(scalarOut));
        if (scalar is not null && scalar != expectedPboScalar)
            findings.Add(new(Severity.Blocker, "PBO Scalar", $"Scalar {scalar}, erwartet {expectedPboScalar}."));

        int[]? offsets = null;
        if (Call(report, "--get-offsets-terse") is { } offsetsOut)
            offsets = Parse(findings, "CO-Werte", () => RyzenSmuCliContract.ParseOffsetsTerse(offsetsOut, cfg.CoreCount));
        if (offsets is not null && !offsets.SequenceEqual(cfg.StartVector()))
            findings.Add(new(Severity.Blocker, "CO-Werte",
                $"Aktive Werte {string.Join(",", offsets)} entsprechen nicht dem konfigurierten Startwert {cfg.DescribeStart()}. Es wird nichts korrigiert."));

        return report with { Version = versionText, EnabledCores = enabled, PboScalar = scalar, Offsets = offsets };
    }

    /// <summary>Liefert die Standardausgabe oder null; im Fehlerfall wird ein Befund eingetragen.</summary>
    private string? Call(PreflightReport report, string sw)
    {
        CommandResult r;
        try
        {
            r = runner.Run(cliPath, [sw], _timeout);
        }
        catch (GuardViolationException ex)
        {
            report.Calls.Add($"{sw} -> nicht gestartet");
            report.Findings.Add(new(Severity.Blocker, sw, ex.Message));
            return null;
        }

        if (r.StartError is not null)
        {
            report.Calls.Add($"{sw} -> Start fehlgeschlagen");
            report.Findings.Add(new(Severity.Blocker, sw, "CLI konnte nicht gestartet werden: " + r.StartError));
            return null;
        }
        if (r.TimedOut)
        {
            report.Calls.Add($"{sw} -> Timeout");
            report.Findings.Add(new(Severity.Blocker, sw, $"Keine Antwort innerhalb von {_timeout.TotalSeconds:F0} s; Prozess beendet."));
            return null;
        }
        report.Calls.Add($"{sw} -> Exit-Code {r.ExitCode}");
        if (r.ExitCode != 0)
        {
            var meaning = r.ExitCode is { } code && RyzenSmuCliContract.ExitCodes.TryGetValue(code, out var m) ? m : "unbekannt";
            report.Findings.Add(new(Severity.Blocker, sw,
                $"Exit-Code {r.ExitCode} ({meaning}). Fehlerausgabe: {r.StdErr.Trim()}"));
            return null;
        }
        if (r.StdErr.Trim().Length > 0)
            report.Findings.Add(new(Severity.Warning, sw, "Fehlerausgabe trotz Exit-Code 0: " + r.StdErr.Trim()));
        return r.StdOut;
    }

    private static T? Parse<T>(List<Finding> findings, string check, Func<T?> parse)
    {
        try
        {
            return parse();
        }
        catch (FormatException ex)
        {
            findings.Add(new(Severity.Blocker, check, "Ausgabe nicht auswertbar: " + ex.Message));
            return default;
        }
    }
}
