using CoTuner.Core;

namespace CoTuner.Preflight;

/// <summary>
/// Schreibtest an einem Kern, fester Umfang: Ausgangszustand CO 0 auf allen Kernen,
/// ein Kern auf -1, zurücklesen, wieder auf 0, zurücklesen. Ohne Last, ohne Sensorabfrage.
///
/// Geprüft wird, ob (1) die Schreibform der CLI funktioniert, (2) der Wert wirksam wird (Exit-Code 0
/// allein beweist das laut Quelltext der CLI nicht), (3) genau der angesprochene Kern sich ändert und
/// (4) das Zurückstellen funktioniert. Nicht geprüft wird, welcher physische Kern das ist.
///
/// Am Ende wird immer versucht, den Ausgangszustand herzustellen. Steht danach ein Kern nicht auf 0,
/// wird er einzeln auf 0 gestellt; auch das ist nur das Zurückstellen auf den Ausgangswert.
/// </summary>
public sealed class SmuWriteTest(ICommandRunner reader, ISmuSingleCoreWriter writer, string cliExe, int coreCount = 16)
{
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);

    /// <returns>true nur, wenn alle vier Prüfungen bestanden sind und am Ende alle Kerne auf 0 stehen.</returns>
    public bool Run(int core, TextWriter output)
    {
        if (core < 0 || core >= coreCount || core > SmuSingleCoreWriter.MaxCore)
        {
            output.WriteLine($"Abbruch: Kern {core} existiert nicht.");
            return false;
        }

        // 1. Ausgangszustand: Version wie geprüft, alle Kerne lesbar und auf 0. Sonst wird nichts geschrieben.
        var version = reader.Run(cliExe, ["--version"], ReadTimeout);
        if (version.ExitCode != 0 || version.StdOut.Trim() != RyzenSmuCliContract.VerifiedVersion)
        {
            output.WriteLine("Abbruch ohne Schreibzugriff: Die CLI meldet nicht die geprüfte Version " + RyzenSmuCliContract.VerifiedVersion + ".");
            return false;
        }
        var before = Read();
        output.WriteLine("1. Ausgangszustand (gelesen):      " + Show(before));
        if (before is null || before.Any(v => v != 0))
        {
            output.WriteLine("Abbruch ohne Schreibzugriff: Der Test ist nur für den Ausgangszustand CO 0 auf allen Kernen vorgesehen.");
            return false;
        }

        // 2. Schreiben: genau ein Kern auf -1.
        var ok = true;
        var set = Write(core, -1);
        output.WriteLine($"2. Kern {core} auf -1 gesetzt:          {Describe(set)}");
        if (set.ExitCode != 0) ok = false;

        // 3. Zurücklesen und einordnen.
        var after = Read();
        output.WriteLine("3. Zurückgelesen:                  " + Show(after));
        var expected = Enumerable.Repeat(0, coreCount).ToArray();
        expected[core] = -1;
        if (after is null)
        {
            ok = false;
            output.WriteLine("   FEHLER: Werte nach dem Schreiben nicht lesbar.");
        }
        else if (after.SequenceEqual(expected))
            output.WriteLine($"   In Ordnung: Genau Kern {core} steht auf -1, alle anderen auf 0.");
        else
        {
            ok = false;
            var changed = Enumerable.Range(0, coreCount).Where(i => after[i] != 0).ToList();
            output.WriteLine(changed.Count == 0
                ? "   FEHLER: Kein Kern hat sich geändert. Der Schreibvorgang war nicht wirksam, obwohl die CLI ihn " + (set.ExitCode == 0 ? "ohne Fehler beendet hat." : "gemeldet hat.")
                : $"   FEHLER: Geändert haben sich Kern(e) {string.Join(", ", changed)} auf {string.Join(", ", changed.Select(i => after[i]))}; erwartet war nur Kern {core} auf -1.");
        }

        // 4. Zurückstellen, unabhängig vom bisherigen Ergebnis.
        var reset = Write(core, 0);
        output.WriteLine($"4. Kern {core} auf 0 zurückgestellt:    {Describe(reset)}");
        if (reset.ExitCode != 0) ok = false;
        var final = Read();
        if (final is not null && final.Any(v => v != 0))
        {
            // Ein anderer Kern steht nicht auf 0: einzeln auf den Ausgangswert zurückstellen.
            foreach (var other in Enumerable.Range(0, coreCount).Where(i => final[i] != 0).ToList())
            {
                var r = Write(other, 0);
                output.WriteLine($"   Kern {other} zusätzlich auf 0 zurückgestellt: {Describe(r)}");
            }
            ok = false;
            final = Read();
        }
        output.WriteLine("5. Endzustand (gelesen):           " + Show(final));
        if (final is null || final.Any(v => v != 0))
        {
            output.WriteLine("   ACHTUNG: Der Endzustand ist nicht nachweislich CO 0 auf allen Kernen.");
            output.WriteLine("   Abhilfe: PC ausschalten und neu starten. Das UEFI steht auf Standard, danach ist wieder 0 aktiv.");
            return false;
        }
        output.WriteLine("   Alle Kerne stehen wieder auf 0.");
        return ok;
    }

    private CommandResult Write(int core, int offset)
    {
        try
        {
            // Der Schreibtest selbst benutzt ausschliesslich -1 und 0, unabhängig davon, was der Schreibweg sonst zulässt.
            if (offset is not (0 or -1)) throw new GuardViolationException($"Wert {offset} gehört nicht zum Schreibtest.");
            return writer.SetSingleCore(cliExe, core, offset);
        }
        catch (GuardViolationException ex)
        {
            return new CommandResult(null, "", "", StartError: "verweigert: " + ex.Message);
        }
    }

    private static string Describe(CommandResult r) =>
        r.StartError is not null ? "NICHT gestartet (" + r.StartError + ")"
        : r.TimedOut ? "ZEITÜBERSCHREITUNG nach 30 s"
        : $"Exit-Code {r.ExitCode}" + (r.StdOut.Trim().Length > 0 ? ", Meldung der CLI: " + r.StdOut.Trim().ReplaceLineEndings(" | ") : "")
          + (r.StdErr.Trim().Length > 0 ? ", Fehlerausgabe: " + r.StdErr.Trim().ReplaceLineEndings(" | ") : "");

    private static string Show(int[]? offsets) => offsets is null ? "nicht lesbar" : string.Join(",", offsets);

    private int[]? Read()
    {
        try
        {
            var r = reader.Run(cliExe, ["--get-offsets-terse"], ReadTimeout);
            if (r.ExitCode != 0 || r.TimedOut || r.StartError is not null) return null;
            return RyzenSmuCliContract.ParseOffsetsTerse(r.StdOut, coreCount);
        }
        catch (Exception ex) when (ex is FormatException or GuardViolationException)
        {
            return null;
        }
    }
}
