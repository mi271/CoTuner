using System.Globalization;
using CoTuner.Core;

namespace CoTuner.Cli;

/// <summary>
/// CO-Startwert je CCD: aus den Optionen --start-ccd0/--start-ccd1, sonst per Abfrage beim Start.
/// Es werden nur Konfigurationswerte gebildet; geschrieben wird hier nichts.
/// </summary>
public static class StartValues
{
    public const int MaxAttempts = 3;

    /// <param name="input">null = keine Abfrage möglich (Eingabe umgeleitet).</param>
    /// <returns>true, wenn Startwerte aus Optionen oder Abfrage übernommen wurden.</returns>
    public static bool Resolve(ref TunerConfig cfg, IReadOnlyDictionary<string, string> opt, TextReader? input, TextWriter output)
    {
        if (cfg.CoreCount % cfg.CoresPerCcd != 0)
            throw new ArgumentException("CoreCount ist kein Vielfaches von CoresPerCcd.");
        var ccds = cfg.CoreCount / cfg.CoresPerCcd;
        var given = Enumerable.Range(0, ccds).Where(i => opt.ContainsKey($"start-ccd{i}")).ToList();
        if (opt.Keys.Any(k => k.StartsWith("start-ccd", StringComparison.Ordinal) && !given.Contains(int.Parse(k[9..], CultureInfo.InvariantCulture))))
            throw new ArgumentException($"Die Konfiguration hat nur {ccds} CCD.");

        int[] values;
        var c = cfg; // ref-Parameter sind in Lambdas nicht verwendbar
        if (given.Count > 0)
        {
            if (given.Count != ccds) throw new ArgumentException("Bitte für jedes CCD einen Startwert angeben (--start-ccd0 und --start-ccd1).");
            values = Enumerable.Range(0, ccds).Select(i => Parse(opt[$"start-ccd{i}"], c)
                ?? throw new ArgumentException($"--start-ccd{i}: ganze Zahl zwischen {c.FloorOffset} und {c.ReferenceOffset} erwartet.")).ToArray();
        }
        else
        {
            // Eine Konfiguration mit eigenem Startwert wird nicht überfragt.
            if (input is null || cfg.StartOffset is not null || cfg.StartOffsetPerCcd.Length != 0) return false;
            values = new int[ccds];
            output.WriteLine($"CO-Startwert der Suche je CCD. Erlaubt: {cfg.FloorOffset} bis {cfg.ReferenceOffset}. Leere Eingabe = {cfg.ReferenceOffset}.");
            output.WriteLine("Die Werte müssen den aktuell aktiven CO-Werten entsprechen; dieses Programm schreibt keine.");
            for (var i = 0; i < ccds; i++) values[i] = Ask(i, cfg, input, output);
        }
        cfg = cfg with { StartOffset = null, StartOffsetPerCcd = values };
        var errors = cfg.Validate();
        if (errors.Count > 0) throw new ArgumentException("Ungültige Startwerte: " + string.Join(" ", errors));
        return true;
    }

    private static int Ask(int ccd, TunerConfig cfg, TextReader input, TextWriter output)
    {
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            output.Write($"CCD{ccd} (Kerne {ccd * cfg.CoresPerCcd} bis {(ccd + 1) * cfg.CoresPerCcd - 1}): ");
            var line = input.ReadLine();
            if (line is null) throw new ArgumentException("Eingabe beendet, bevor alle Startwerte angegeben waren.");
            if (line.Trim().Length == 0) return cfg.ReferenceOffset;
            if (Parse(line, cfg) is { } v) return v;
            output.WriteLine($"  Ungültig: ganze Zahl zwischen {cfg.FloorOffset} und {cfg.ReferenceOffset} erwartet.");
        }
        throw new ArgumentException($"Kein gültiger Startwert für CCD{ccd} nach {MaxAttempts} Versuchen.");
    }

    private static int? Parse(string text, TunerConfig cfg) =>
        int.TryParse(text.Trim().Replace('\u2212', '-'), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v)
        && v >= cfg.FloorOffset && v <= cfg.ReferenceOffset ? v : null;
}
