using System.Globalization;
using CoTuner.Core;
using CoTuner.Preflight;

namespace CoTuner.Cli;

/// <summary>Was ein Probelauf ergeben hat, für seine Ergebnisansicht.</summary>
public sealed record BurstResult(bool Ok, IReadOnlyList<(string Name, bool? Passed)> Steps, double?[] HeavyMHz, double?[] LightMHz,
    double? MaxTemperatureC, double LimitC, bool? CoUnchanged, string RunDir);

/// <summary>Ansichten der Menüpunkte 5 bis 9. Jede liefert Zeilen mit fester Farbvergabe und hat keine Nebenwirkung.</summary>
public static partial class Ui
{
    private static string Signed(int v) => v.ToString("+0;-0;0", CultureInfo.InvariantCulture);

    /// <summary>Befund einer Ansicht: ein farbiger Balken und ein Satz, immer in der ersten Zeile.</summary>
    private static Span[] Verdict(string text, Tone tone) => [new("   \u2588 ", tone), new(text, tone)];

    private static Span[] Head(string text, string note = "") => [new(" " + text, Tone.Heading), new(note.Length > 0 ? "   " + note : "", Tone.Dim)];

    /// <summary>Tabelle Curve Shaper und Taktgrenze: eine Spalte je Taktbereich, zuletzt die Taktgrenze.</summary>
    private static IEnumerable<Span[]> ShaperTable(params (string Label, Func<int, Span> Shaper, Span Boost)[] rows)
    {
        const int cell = 11;
        var head = new List<Span> { new("".PadRight(20)) };
        head.AddRange(ZenReadout.Tiers.Select(t => new Span(t.PadLeft(cell), Tone.Dim)));
        head.Add(new("Taktgrenze".PadLeft(16), Tone.Dim));
        yield return [.. head];
        foreach (var (label, shaper, boost) in rows)
        {
            var line = new List<Span> { new("        "), new(label.PadRight(12), Tone.Dim) };
            for (var i = 0; i < ZenReadout.Tiers.Length; i++) { var s = shaper(i); line.Add(s with { Text = s.Text.PadLeft(cell) }); }
            line.Add(boost with { Text = boost.Text.PadLeft(16) });
            yield return [.. line];
        }
    }

    /// <summary>Menüpunkt 6: aktive Werte neben den Werten des letzten Ergebnisses. Grün = stimmt überein, Gelb = weicht ab.</summary>
    public static IEnumerable<Span[]> ActiveLines(ActiveValues active, TuneResult? result, string? source, int coresPerCcd)
    {
        var inv = CultureInfo.InvariantCulture;
        var co = active.Co;
        var comparable = result is not null && result.Co.Length == co.Length;
        var isA = comparable && co.SequenceEqual(result!.Co);
        var isB = comparable && !isA && co.SequenceEqual(result!.CoReserve);
        var allZero = co.All(v => v == 0);
        // Verglichen wird mit dem Satz, der eingetragen ist; ist keiner vollständig eingetragen, mit Satz A.
        var expected = !comparable ? null : isB ? result!.CoReserve : result!.Co;
        var wrongCores = expected is null ? [] : Enumerable.Range(0, co.Length).Where(c => co[c] != expected[c]).ToArray();
        var hasPlatform = active.Shaper is not null && active.BoostLimitMHz is not null;
        var planned = result?.Shaper is not null && result.BoostLimitMHz is not null;
        var platformOk = !planned || hasPlatform && active.Shaper!.SequenceEqual(result!.Shaper!) && active.BoostLimitMHz == result.BoostLimitMHz;

        yield return Head("VERGLEICH MIT DEM LETZTEN ERGEBNIS", source ?? "");
        if (result is null) yield return Verdict("Es gibt noch kein Ergebnis eines vollständigen Suchlaufs. Gezeigt wird nur, was aktiv ist.", Tone.Warn);
        else if (!comparable) yield return Verdict("Die Kernzahl passt nicht zum Ergebnis; kein Vergleich möglich.", Tone.Warn);
        else if (allZero && result.Co.Any(v => v != 0)) yield return Verdict("Alle CO-Werte stehen auf 0. Das Ergebnis ist nicht im UEFI eingetragen oder nicht aktiv.", Tone.Warn);
        else if (wrongCores.Length > 0) yield return Verdict($"CO weicht von Satz A und Satz B ab: gegenüber Satz A bei {(wrongCores.Length == 1 ? "1 Kern" : wrongCores.Length + " Kernen")}.", Tone.Warn);
        else if (!platformOk) yield return Verdict($"CO entspricht {(isA ? "Satz A" : "Satz B")}, aber Curve Shaper oder Taktgrenze {(hasPlatform ? "weichen ab" : "sind nicht lesbar")}.", Tone.Warn);
        else yield return Verdict($"Die aktiven Werte entsprechen {(isA ? "Satz A (getestet)" : "Satz B (Reserve, nicht getestet)")}.", Tone.Good);
        yield return [];

        yield return Head("CURVE OPTIMIZER JE KERN");
        var rows = new List<(string, Func<int, Span>)>
        {
            ("aktiv", c => new Span(Signed(co[c]), expected is null ? Tone.Strong : co[c] == expected[c] ? Tone.Good : Tone.Warn)),
        };
        if (comparable)
        {
            rows.Add(("Satz A", c => new Span(Signed(result!.Co[c]), Tone.Dim)));
            rows.Add(("Satz B", c => new Span(Signed(result!.CoReserve[c]), Tone.Dim)));
        }
        foreach (var line in CoreTable(co.Length, coresPerCcd, [.. rows])) yield return line;
        yield return [];

        yield return Head("CURVE SHAPER UND TAKTGRENZE", "für alle Kerne gemeinsam");
        if (!hasPlatform)
            foreach (var part in Wrap("Nicht lesbar: " + (active.PlatformNote ?? "ohne Angabe von Gründen"), Width - 5)) yield return [new("   " + part, Tone.Warn)];
        else
        {
            Tone Compare(bool same) => !planned ? Tone.Strong : same ? Tone.Good : Tone.Warn;
            var table = new List<(string, Func<int, Span>, Span)>
            {
                ("aktiv", i => new Span(Signed(active.Shaper![i]), Compare(planned && active.Shaper[i] == result!.Shaper![i])),
                    new Span(active.BoostLimitMHz!.Value.ToString(inv) + " MHz", Compare(planned && active.BoostLimitMHz == result!.BoostLimitMHz))),
            };
            if (planned) table.Add(("Blatt", i => new Span(Signed(result!.Shaper![i]), Tone.Dim), new Span(result!.BoostLimitMHz!.Value.ToString(inv) + " MHz", Tone.Dim)));
            foreach (var line in ShaperTable([.. table])) yield return line;
            if (result is not null && !planned) yield return [new("   Der Suchlauf hat beide nicht verändert; es gibt keinen Vergleichswert.", Tone.Dim)];
        }
        yield return [];
        if (result is not null)
            yield return [new("   "), new("\u25aa ", Tone.Good), new("stimmt mit dem Blatt überein    ", Tone.Dim), new("\u25aa ", Tone.Warn), new("weicht ab", Tone.Dim)];
        yield return [new("   Nur gelesen, nichts verändert. Die Werte gelten jetzt, im laufenden Betrieb.", Tone.Dim)];
    }

    /// <summary>Menüpunkt 7: die Werte zum Eintragen, in der Reihenfolge, in der sie im UEFI gebraucht werden.</summary>
    public static IEnumerable<Span[]> SheetLines(TuneResult r, int? boostStartMHz, string source, int coresPerCcd)
    {
        var inv = CultureInfo.InvariantCulture;
        yield return [new("   \u2588 ", Tone.Good), new("Endprüfung bestanden", Tone.Good), new($"   {source}, {r.FinishedUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm", inv)}", Tone.Dim)];
        yield return [];
        yield return Head("1  CURVE OPTIMIZER JE KERN");
        foreach (var line in CoreTable(r.Co.Length, coresPerCcd,
                     ("Satz A", c => new Span(Signed(r.Co[c]), Tone.Good)),
                     ("Satz B", c => new Span(Signed(r.CoReserve[c]), Tone.Warn)))) yield return line;
        yield return [new("   Satz A ", Tone.Good), new("getestet: alle Werte liefen gemeinsam     "), new("Satz B ", Tone.Warn), new("mehr Reserve, als Ganzes nicht getestet")];
        yield return [];
        if (r.Shaper is { } shaper && r.BoostLimitMHz is { } boost)
        {
            yield return Head("2  CURVE SHAPER", "für beide Sätze gleich; je Bereich derselbe Wert in allen 3 Temperaturstufen");
            var head = new List<Span> { new("".PadRight(20)) };
            head.AddRange(shaper.Select((_, i) => new Span((i < ZenReadout.Tiers.Length ? ZenReadout.Tiers[i] : "B" + i).PadLeft(11), Tone.Dim)));
            yield return [.. head];
            var values = new List<Span> { new("        "), new("Wert".PadRight(12), Tone.Dim) };
            values.AddRange(shaper.Select(v => new Span(Signed(v).PadLeft(11), v == 0 ? Tone.None : Tone.Good)));
            yield return [.. values];
            yield return [];
            yield return Head("3  TAKTGRENZE", "Boost Override, für beide Sätze gleich");
            yield return boostStartMHz is { } start
                ? [new("        "), new("Anhebung    ", Tone.Dim), new((Signed(boost - start) + " MHz").PadLeft(11), boost == start ? Tone.None : Tone.Good), new($"     Startwert {start} MHz, Ergebnis {boost} MHz", Tone.Dim)]
                : [new("        "), new("Ergebnis    ", Tone.Dim), new((boost.ToString(inv) + " MHz").PadLeft(11), Tone.Good)];
        }
        else
        {
            yield return Head("2  CURVE SHAPER    3  TAKTGRENZE");
            yield return [new("   In diesem Lauf nicht verändert: im UEFI so lassen, wie sie beim Lauf standen.")];
        }
        yield return [];
        yield return Head("SO ÜBERTRAGEN");
        yield return [new("   \u25aa ", Tone.Heading), new("Entweder Satz A oder Satz B eintragen, "), new("nicht mischen", Tone.Strong), new(". -24 = Negative 24, +2 = Positive 2.")];
        yield return [new("   \u25aa ", Tone.Heading), new("Danach "), new("Menüpunkt 6", Tone.Strong), new(" (stimmt alles?) und "), new("Menüpunkt 5", Tone.Strong), new(" (Stabilitätstest). Besteht er nicht: Satz B.")];
    }

    /// <summary>Menüpunkt 8 vor dem Start: was läuft, wie lange, womit.</summary>
    public static IEnumerable<Span[]> BurstPlanLines(IReadOnlyList<LoadStage> all, IReadOnlyList<LoadStage> single, int core, double limitC)
    {
        var inv = CultureInfo.InvariantCulture;
        Span[] Step(int n, string name, int seconds, string what) =>
            [new($"   {n}  ", Tone.Heading), new(name.PadRight(30), Tone.Strong), new((seconds.ToString(inv) + " s").PadLeft(6) + "   "), new(what, Tone.Dim)];
        yield return Head("ABLAUF", "liest nur, ändert keinen Wert der CPU");
        yield return Step(1, "Lastwechsel, alle Kerne", LoadChangeProfile.NominalSeconds(all), "mit Taktmessung je Kern");
        yield return Step(2, $"Lastwechsel um Kern {core}", LoadChangeProfile.NominalSeconds(single), "ein Kern unter Last, die anderen kommen und gehen");
        yield return Step(3, "Leerlauf", LoadChangeProfile.NominalSeconds(LoadChangeProfile.IdleStages(60)), "alle 15 s wird ein Kern kurz geweckt");
        yield return [];
        yield return Head("LASTFOLGEN IN SCHRITT 1", "Zahl der belasteten Kerne im Zeitverlauf");
        foreach (var st in all.GroupBy(s => s.Label).Select(g => g.First()))
        {
            var light = st.Layers.All(l => l.Light);
            yield return [new("   " + st.Label.PadRight(33), Tone.Strong), new((light ? "leicht" : "schwer").PadRight(9), light ? Tone.Good : Tone.Warn),
                new(st.Levels().Replace(">", " \u2192 ").PadRight(40)), new($"{st.Seconds,3} s", Tone.Dim)];
        }
        yield return [];
        yield return Head("LASTARTEN");
        yield return [new("   schwer   ", Tone.Warn), new("y-cruncher mit AVX-512 auf beiden Threads des Kerns: viel Strom, viel Wärme")];
        yield return [new("   leicht   ", Tone.Good), new("y-cruncher ohne AVX auf einem Thread des Kerns: wenig Strom, hoher Takt")];
        yield return [];
        yield return Head("GUT ZU WISSEN");
        yield return [new("   \u25aa ", Tone.Heading), new(string.Create(inv, $"Ab {limitC:0.#} \u00b0C bricht der Probelauf ab. Strg+C beendet ihn jederzeit."))];
        yield return [new("   \u25aa ", Tone.Heading), new("Danach siehst du je Kern den Takt unter schwerer und leichter Last und die Höchsttemperatur.")];
        yield return [new("   \u25aa ", Tone.Heading), new("Das Ergebnis sagt nichts über die Stabilität; dafür ist Menüpunkt 5 da.")];
    }

    /// <summary>Menüpunkt 8 nach dem Lauf.</summary>
    public static IEnumerable<Span[]> BurstResultLines(BurstResult r, int coresPerCcd, string logPath)
    {
        var inv = CultureInfo.InvariantCulture;
        yield return r.Ok ? Verdict("Der Probelauf ist vollständig durchgelaufen.", Tone.Good) : Verdict("Der Probelauf ist NICHT in Ordnung oder wurde nicht regulär beendet.", Tone.Bad);
        yield return [];
        yield return Head("SCHRITTE");
        var n = 0;
        foreach (var (name, passed) in r.Steps)
            yield return [new($"   {++n}  ", Tone.Heading), new(name.PadRight(30), Tone.Strong),
                passed switch { true => new("bestanden", Tone.Good), false => new("nicht bestanden", Tone.Bad), _ => new("nicht gelaufen", Tone.Dim) }];
        yield return [];
        if (r.HeavyMHz.Any(v => v is not null) || r.LightMHz.Any(v => v is not null))
        {
            Span Clock(double? v, Tone tone) => v is { } m ? new Span(m.ToString("F0", inv), tone) : new Span("-", Tone.Dim);
            yield return Head("TAKT JE KERN IN MHZ", "Kernpaare, nur eingeschwungene Messpunkte");
            foreach (var line in CoreTable(r.HeavyMHz.Length, coresPerCcd,
                         ("schwer", c => Clock(r.HeavyMHz[c], Tone.Warn)), ("leicht", c => Clock(r.LightMHz[c], Tone.Good)))) yield return line;
            if (r.HeavyMHz.Concat(r.LightMHz).Any(v => v is null)) yield return [new("   \"-\" heißt: zu wenige gültige Messpunkte.", Tone.Dim)];
            yield return [];
        }
        yield return Head("ZUSTAND");
        if (r.MaxTemperatureC is { } t)
            yield return [new("   Höchsttemperatur    ", Tone.Dim), new(One(t) + " \u00b0C", t >= r.LimitC - 3 ? Tone.Bad : t >= r.LimitC - 8 ? Tone.Warn : Tone.Good), new(string.Create(inv, $"   Grenze {r.LimitC:0.#} \u00b0C"), Tone.Dim)];
        yield return r.CoUnchanged switch
        {
            true => [new("   CO-Werte            ", Tone.Dim), new("vorher und nachher gleich", Tone.Good)],
            false => [new("   CO-Werte            ", Tone.Dim), new("nachher ANDERS als vorher; dieses Programm hat nichts geschrieben", Tone.Bad)],
            _ => [new("   CO-Werte            ", Tone.Dim), new("nicht verglichen", Tone.Warn)],
        };
        yield return [];
        yield return [new("   Ordner:    " + r.RunDir, Tone.Dim)];
        yield return [new("   Protokoll: " + logPath, Tone.Dim)];
    }

    /// <summary>Menüpunkt 5 vor dem Start.</summary>
    public static IEnumerable<Span[]> StabilityPlanLines(double minutes, int cycleSeconds, double limitC, string? unfinished)
    {
        var inv = CultureInfo.InvariantCulture;
        var (steady, change, idle) = StabilityTest.CycleParts(cycleSeconds);
        var cycles = Math.Max(1, (int)Math.Ceiling(minutes * 60 / cycleSeconds));
        if (unfinished is not null)
        {
            foreach (var (part, i) in Wrap(unfinished, Width - 7).Select((p, i) => (p, i))) yield return [new(i == 0 ? "   \u2588 " : "     ", Tone.Bad), new(part, Tone.Bad)];
            yield return [new("     War der Rechner eingefroren: im UEFI auf Satz B wechseln und erneut prüfen.")];
            yield return [];
        }
        yield return Head("ABLAUF", "liest nur, ändert keinen Wert der CPU");
        yield return [new("   1  ", Tone.Heading), new("Werte lesen".PadRight(18), Tone.Strong), new("CO, Curve Shaper, Taktgrenze; Vergleich mit dem letzten Ergebnis")];
        yield return [new("   2  ", Tone.Heading), new("Belasten".PadRight(18), Tone.Strong), new(string.Create(inv, $"{cycles} {(cycles == 1 ? "Zyklus" : "Zyklen")} zu {cycleSeconds / 60} min, zusammen {cycles * cycleSeconds / 60} min"))];
        yield return [new("   3  ", Tone.Heading), new("Werte lesen".PadRight(18), Tone.Strong), new("unverändert gegenüber dem Anfang?")];
        yield return [];
        yield return Head("EIN ZYKLUS");
        Span[] Part(string name, int seconds, Tone tone, string what) =>
            [new("   " + name.PadRight(15), Tone.Strong), new(Bar(seconds / (double)cycleSeconds, 24).Replace('\u2591', ' '), tone), new($"{seconds / 60.0,5:0.#} min   ".Replace(',', '.')), new(what, Tone.Dim)];
        yield return Part("Volllast", steady, Tone.Bad, "alle Kerne, schwere Last");
        yield return Part("Lastwechsel", change, Tone.Warn, "Kernpaare, Treppen, Sprünge");
        yield return Part("Leerlauf", idle, Tone.Good, "alle 15 s wird ein Kern geweckt");
        yield return [];
        yield return Head("GUT ZU WISSEN");
        yield return [new("   \u25aa ", Tone.Heading), new("Beim ersten Fehler endet der Test und nennt Zyklus, Testteil und, wenn möglich, den Kern.")];
        yield return [new("   \u25aa ", Tone.Heading), new(string.Create(inv, $"Ab {limitC:0.#} \u00b0C wird abgebrochen. Das ist kein Stabilitätsfehler. Strg+C beendet jederzeit."))];
        yield return [new("   \u25aa ", Tone.Heading), new("Friert der Rechner ein, zeigt der nächste Start, in welchem Testteil das geschah.")];
        yield return [new("   \u25aa ", Tone.Warn), new("Offene Arbeit vorher speichern.", Tone.Warn)];
    }

    /// <summary>Menüpunkt 9: Ergebnis der Prüfsummen, erst der Befund, dann eine Tabelle, dann je Programm die Herkunft.</summary>
    public static IEnumerable<Span[]> ToolLines(IReadOnlyList<(ToolEntry Tool, ToolCheck Check)> checks)
    {
        var inv = CultureInfo.InvariantCulture;
        var bad = checks.Count(c => !c.Check.Ok);
        yield return bad == 0
            ? Verdict("Alle mitgelieferten Programme sind vollständig und unverändert.", Tone.Good)
            : Verdict($"{bad} von {checks.Count} Programmen weichen ab. Abweichende Programme startet CoTuner nicht.", Tone.Bad);
        yield return [];
        yield return Head("PRÜFSUMMEN", "SHA-256 jeder Datei gegen tools-manifest.json");
        string[] columns = ["erwartet", "fehlen", "verändert", "zusätzlich", "unlesbar"];
        yield return [new("   " + "Programm".PadRight(18), Tone.Dim), .. columns.Select(c => new Span(c.PadLeft(13), Tone.Dim)), new("   Ergebnis", Tone.Dim)];
        foreach (var (tool, check) in checks)
        {
            Span Count(int n) => new(n.ToString(inv).PadLeft(13), n == 0 ? Tone.Dim : Tone.Bad);
            yield return [new("   " + tool.Name.PadRight(18), Tone.Strong), new(check.FilesExpected.ToString(inv).PadLeft(13)),
                Count(check.Missing.Count), Count(check.Changed.Count), Count(check.Unexpected.Count), Count(check.Unreadable.Count),
                check.Ok ? new("   in Ordnung", Tone.Good) : new("   ABWEICHUNG", Tone.Bad)];
        }
        foreach (var (tool, check) in checks.Where(c => !c.Check.Ok))
        {
            yield return [];
            yield return [new(" ABWEICHUNGEN: " + tool.Name, Tone.Bad)];
            foreach (var (label, list) in new[] { ("fehlt", check.Missing), ("verändert", check.Changed), ("zusätzlich", check.Unexpected), ("nicht lesbar", check.Unreadable) })
            {
                foreach (var f in list.Take(6))
                {
                    var first = true;
                    foreach (var part in Wrap(f.Length > Width - 21 ? "…" + f[^(Width - 22)..] : f, Width - 21)) { yield return [new("   " + (first ? label : "").PadRight(15), Tone.Bad), new(part)]; first = false; }
                }
                if (list.Count > 6) yield return [new($"                  und {list.Count - 6} weitere", Tone.Dim)];
            }
            if (check.Unreadable.Count > 0) yield return [new("   Nicht lesbare Dateien sind gesperrt oder wurden vom Virenschutz blockiert.", Tone.Dim)];
        }
        foreach (var (tool, _) in checks)
        {
            yield return [];
            yield return [new(" " + tool.Name, Tone.Heading), new("   " + Purpose(tool.Name), Tone.None)];
            foreach (var (label, value) in new[] { ("Version", tool.Version), ("Ordner", tool.Folder + Path.DirectorySeparatorChar), ("Quelle", tool.Source), ("Lizenz", tool.License) }.Concat(tool.Removed.Select(x => ("Weggelassen", x))))
            {
                var first = true;
                foreach (var part in Wrap(value, Width - 19)) { yield return [new("   " + (first ? label : "").PadRight(13), Tone.Dim), new(part)]; first = false; }
            }
        }
    }

    private static string Purpose(string tool) => tool switch
    {
        "ryzen-smu-cli" => "liest und setzt die CO-Werte je Kern",
        "y-cruncher" => "erzeugt die Last und meldet Rechenfehler",
        _ => "",
    };
}
