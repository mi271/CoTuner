using System.Globalization;
using CoTuner.Core;
using CoTuner.Preflight;

namespace CoTuner.Cli;

/// <summary>Ein Stück Text mit fester Bedeutung. Die Farbe folgt allein aus der Bedeutung, nie aus dem Wortlaut.</summary>
public readonly record struct Span(string Text, Tone Tone = Tone.None);

/// <summary>
/// Bausteine aller Ansichten des Menüs: Jede Ansicht beginnt auf geleertem Fenster mit einer Titelzeile, erklärt in
/// wenigen Zeilen, was sie tut, zeigt den Inhalt und nennt unten den nächsten Schritt. Die Farbe wird hier ausdrücklich
/// vergeben; die Schlüsselworterkennung für Fließtext (LineTone.Classify) ist an diesen Ausgaben nicht beteiligt.
/// </summary>
public static partial class Ui
{
    /// <summary>Breite des Fensters in Zeichen. Jede Zeile bleibt mindestens ein Zeichen darunter, damit die Konsole nicht umbricht.</summary>
    public const int Width = 102;
    public const int Rows = 36;
    private const int LabelWidth = 18;

    public static string Rule(int width = Width - 2) => new('\u2500', width);

    public static void Line(params Span[] spans)
    {
        foreach (var s in spans) ColorConsole.Write(s.Text, s.Tone);
        ColorConsole.Write(Environment.NewLine, Tone.None);
    }

    public static void Blank() => Line();

    /// <summary>Leert das Fenster und schreibt die Titelzeile: links Programm und Ansicht, rechts ein kurzer Zusatz.</summary>
    public static void Title(string view, string right = "")
    {
        Screen.Reset();
        foreach (var line in TitleLines(view, right)) Line(line);
    }

    public static IEnumerable<Span[]> TitleLines(string view, string right = "")
    {
        var left = $" CoTuner {Program.Version}  \u2502  ";
        var gap = Math.Max(1, Width - 1 - left.Length - view.Length - right.Length);
        yield return [new(left, Tone.Heading), new(view, Tone.Strong), new(new string(' ', gap)), new(right, Tone.Dim)];
        yield return [new(" " + Rule(), Tone.Heading)];
    }

    public static void Section(string text) => Line(new Span(" " + text, Tone.Heading));

    /// <summary>Fließtext, eingerückt; zu lange Zeilen werden an Wortgrenzen umbrochen, damit die Konsole es nicht mitten im Wort tut.</summary>
    public static void Text(string text, Tone tone = Tone.None)
    {
        foreach (var line in Wrap(text, Width - 5)) Line(new Span("   " + line, tone));
    }

    public static IEnumerable<string> Wrap(string text, int width)
    {
        var line = new System.Text.StringBuilder();
        foreach (var word in text.Split(' '))
        {
            if (line.Length > 0 && line.Length + 1 + word.Length > width) { yield return line.ToString(); line.Clear(); }
            if (line.Length > 0) line.Append(' ');
            line.Append(word);
        }
        yield return line.ToString();
    }

    /// <summary>Zeile "Bezeichnung  Wert": Die Bezeichnung tritt zurück, der Wert trägt die Bedeutung.</summary>
    public static void Pair(string label, string value, Tone tone = Tone.None) =>
        Line(new Span("   " + label.PadRight(LabelWidth), Tone.Dim), new Span(value, tone));

    /// <summary>Unterer Rand mit den möglichen Eingaben, zum Beispiel ("ja", "starten"), ("Esc", "zurück").</summary>
    public static void Keys(params (string Key, string What)[] keys)
    {
        Line(new Span(" " + Rule(), Tone.Dim));
        var spans = new List<Span> { new("  ") };
        foreach (var (key, what) in keys)
        {
            spans.Add(new("[" + key + "]", Tone.Strong));
            spans.Add(new(" " + what + "    "));
        }
        Line([.. spans]);
    }

    public static string Bar(double fraction, int width)
    {
        var filled = (int)Math.Round(Math.Clamp(fraction, 0, 1) * width);
        return new string('\u2588', filled) + new string('\u2591', width - filled);
    }

    public static string Clock(double seconds)
    {
        var s = (int)Math.Max(0, Math.Round(seconds));
        return s >= 3600 ? string.Create(CultureInfo.InvariantCulture, $"{s / 3600}:{s % 3600 / 60:00}:{s % 60:00} h") : string.Create(CultureInfo.InvariantCulture, $"{s / 60:00}:{s % 60:00} min");
    }

    /// <summary>Zahl mit einer Nachkommastelle und Komma, wie in allen Ansichten.</summary>
    public static string One(double value) => value.ToString("0.0", CultureInfo.InvariantCulture).Replace('.', ',');

    public static string Hours(double hours) => hours.ToString("0.0", CultureInfo.InvariantCulture).Replace('.', ',');

    /// <summary>
    /// Erklärungsseite aus dem Text der Programmkonstanten. Die Gliederung des Texts bestimmt die Farbe: erste Zeile =
    /// Titel der Ansicht, Zeile in Großbuchstaben am Zeilenanfang = Blocküberschrift, "Stichwort:" am Zeilenanfang oder
    /// nach einem Spiegelstrich = hervorgehobenes Stichwort. Der Rest bleibt neutral.
    /// </summary>
    public static IEnumerable<Span[]> ExplanationLines(string page)
    {
        var lines = page.TrimEnd().Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        var block = Tone.Strong;
        foreach (var l in lines.Skip(1))
        {
            if (l.Length == 0) { yield return []; continue; }
            if (!char.IsWhiteSpace(l[0]) && l.TakeWhile(c => c != '(').All(c => !char.IsLower(c)))
            {
                block = l.StartsWith("EINSTELLUNGEN", StringComparison.Ordinal) ? Tone.Setting : l.StartsWith("INSTALLIERT", StringComparison.Ordinal) ? Tone.Installed : Tone.Strong;
                yield return [new(" " + l, block)];
                continue;
            }
            var trimmed = l.TrimStart();
            var indent = l.Length - trimmed.Length;
            if (trimmed.StartsWith("- ", StringComparison.Ordinal))
            {
                var colon = trimmed.IndexOf(':');
                var head = colon > 0 && colon < 40 ? trimmed[2..(colon + 1)] : "";
                yield return [new(new string(' ', indent + 1)), new("\u25aa ", block), new(head, Tone.Strong), new(trimmed[(2 + head.Length)..])];
                continue;
            }
            var label = l.IndexOf(':');
            if (indent == 0 && label is > 0 and < 13)
            {
                yield return [new(" " + l[..(label + 1)], Tone.Heading), new(l[(label + 1)..])];
                continue;
            }
            yield return [new(" " + l)];
        }
    }

    public static string ExplanationTitle(string page) => page.TrimStart().Split('\n')[0].Trim();

    /// <summary>Übersicht des Plans für Menüpunkt 2: Was geschieht in welcher Reihenfolge, wie lange, und was wird geschrieben.</summary>
    public static IEnumerable<Span[]> PlanLines(SearchPlan plan, string runFolderHint)
    {
        var inv = CultureInfo.InvariantCulture;
        var o = plan.Overview();
        yield return [new(" DEINE EINGABEN", Tone.Heading)];
        yield return Row("Umfang", plan.PlatformPhases ? "alle Schritte: CO-Suche, Endprüfung, Stabilisieren" : "nur CO-Suche", Tone.Strong);
        yield return Row("CO-Startwert", string.Join("     ", plan.StartPerCcd.Select((v, ccd) => $"CCD{ccd}  {v.ToString(inv)}")), Tone.Strong);
        yield return Row("Ohne Taktgewinn", plan.StopAtNoGain ? "aufhören: der Kern sinkt dann nicht weiter" : "weitersuchen bis zur Fehlergrenze (mehr Freezes, längere Dauer)", Tone.Strong);
        yield return Row("Temperaturgrenze", string.Create(inv, $"{plan.TemperatureLimitC:0.#} \u00b0C, darüber wird der Test unterbrochen (kein Stabilitätsergebnis)"));
        yield return [];
        // Ohne Dauerschätzung: sie beruhte auf Beispielannahmen (Punkte Abstieg, keine Fehlersuche, kein Einfrieren) und war geraten.
        yield return [new(" ABLAUF", Tone.Heading)];
        var n = 1;
        foreach (var step in o.Steps)
            yield return
            [
                new(string.Create(inv, $"   {n++}  ")), new(step.Name.PadRight(23), Tone.Strong),
                new(step.Writes ? "schreibt   " : "liest nur  ", step.Writes ? Tone.Writes : Tone.ReadOnly),
                new((step.What.Length > 41 ? step.What[..40] + "…" : step.What)),
            ];
        yield return [new(string.Create(inv, $"   Je Test {plan.Minutes:0.#} min. Wie lange der ganze Lauf dauert, hängt von der Zahl der Schritte und Fehler ab."), Tone.Dim)];
        yield return [];
        yield return [new(" WAS GESCHRIEBEN WIRD", Tone.Heading)];
        yield return [new("   CO je Kern bis "), new(plan.Floor.ToString(inv), Tone.Strong), new(plan.PlatformPhases ? "; Curve Shaper nur angehoben (unten bis +15, Maximum bis +6)." : ". Curve Shaper und Taktgrenze bleiben unberührt.")];
        yield return [new("   Nur flüchtig über die SMU, nichts im UEFI. Am Ende und bei Abbruch wird zurückgestellt.")];
        yield return [];
        yield return [new(" RISIKO", Tone.Warn)];
        yield return [new("   Der Rechner kann einfrieren oder neu starten. "), new("Offene Arbeit vorher speichern.", Tone.Warn)];
        yield return [new("   Nach einem Einfrieren: ausschalten, einschalten, CoTuner starten, "), new("Menüpunkt 3", Tone.Strong), new(" (Fortsetzen).")];
        yield return [new("   Der Test zählt dann als nicht bestanden, die Suche geht mit dem gespeicherten Stand weiter.")];
        yield return [new("   Strg+C beendet den laufenden Test und stellt alle Werte zurück.")];
        yield return [new("   Ablage: " + runFolderHint, Tone.Dim)];

        static Span[] Row(string label, string value, Tone tone = Tone.None) => [new("   " + label.PadRight(LabelWidth + 2), Tone.Dim), new(value, tone)];
    }

    /// <summary>Wertetabelle je CCD: eine Spalte je Kern, darunter beliebig viele Zeilen. Gilt für jede Kernzahl.</summary>
    /// <summary>Was ein vorzeitiger Abschluss der CO-Suche je Kern übernimmt, daneben der Wert, der gerade noch in Prüfung war.</summary>
    public static IEnumerable<Span[]> EarlyFinishLines(int[] keep, int[] validated, int[] current, int trials, int crashes, int coresPerCcd)
    {
        var inv = CultureInfo.InvariantCulture;
        yield return [new(" WAS ÜBERNOMMEN WIRD", Tone.Heading), new(string.Create(inv, $"   (Stand nach {trials} Tests, {crashes} Abstürzen)"), Tone.Dim)];
        foreach (var line in CoreTable(keep.Length, coresPerCcd,
                     ("CO übernommen", c => new Span(keep[c].ToString(inv), Tone.Strong)),
                     ("in Prüfung", c => current[c] == keep[c] ? new Span("-", Tone.Dim) : new Span(current[c].ToString(inv), Tone.Warn))))
            yield return line;
        var deeper = Enumerable.Range(0, keep.Length).Where(c => keep[c] < validated[c]).ToArray();
        if (deeper.Length > 0)
            yield return [new("   Kern " + string.Join(", ", deeper) + ": Wert stammt aus einem bestandenen Test der laufenden Eingrenzung.", Tone.Dim)];
        yield return [new("   \"in Prüfung\" nennt Werte, die noch nicht bestanden haben. Sie werden verworfen.", Tone.Dim)];
    }

    public static IEnumerable<Span[]> CoreTable(int coreCount, int coresPerCcd, params (string Label, Func<int, Span> Cell)[] rows)
    {
        const int cell = 10; // breit genug für "bestanden" mit Abstand; 20 + 8 x 10 = 100 Zeichen
        for (var first = 0; first < coreCount; first += coresPerCcd)
        {
            if (first > 0) yield return [];
            var cores = Enumerable.Range(first, Math.Min(coresPerCcd, coreCount - first)).ToArray();
            var head = new List<Span> { new($" CCD{first / coresPerCcd}".PadRight(8), Tone.Heading), new("Kern".PadRight(12), Tone.Dim) };
            head.AddRange(cores.Select(c => new Span(c.ToString(CultureInfo.InvariantCulture).PadLeft(cell), Tone.Dim)));
            yield return [.. head];
            foreach (var (label, cellOf) in rows)
            {
                var line = new List<Span> { new("".PadRight(8)), new(label.PadRight(12), Tone.Dim) };
                line.AddRange(cores.Select(c => { var s = cellOf(c); return new Span(s.Text.PadLeft(cell), s.Tone); }));
                yield return [.. line];
            }
        }
    }

    /// <summary>
    /// Ansicht "Lauf übernehmen": je CCD eine Tabelle mit dem Ende der CO-Suche und dem Startwert des neuen Laufs (abweichende
    /// Werte hervorgehoben), der Curve Shaper als eigener Block, darunter je Änderung ein kurzer Grund.
    /// </summary>
    public static IEnumerable<Span[]> TakeoverLines(TakeoverPlan plan, string source, int coresPerCcd)
    {
        var inv = CultureInfo.InvariantCulture;
        yield return [new(" QUELLE", Tone.Heading), new("   (wird nur gelesen und bleibt unverändert)", Tone.Dim)];
        foreach (var part in Wrap(source, Width - 5)) yield return [new("   " + part)];
        yield return [];
        yield return [new(" CO JE KERN", Tone.Heading), new("   (gelb: Startwert weicht vom Ende der CO-Suche ab)", Tone.Dim)];
        foreach (var line in CoreTable(plan.Start.Length, coresPerCcd,
                     ("Ende Suche", c => new Span(plan.SearchEnd[c].ToString(inv), Tone.Dim)),
                     ("Startwert", c => new Span(plan.Start[c].ToString(inv), plan.Start[c] == plan.SearchEnd[c] ? Tone.Strong : Tone.Warn))))
            yield return line;
        yield return [];
        yield return [new(" CURVE SHAPER BEIM START", Tone.Heading), new("   (gegenüber den Ausgangswerten)", Tone.Dim)];
        yield return
        [
            new("   Maximum ", Tone.Dim), new(plan.TopLift.ToString("+0;-0;0", inv).PadRight(6), plan.TopLift > 0 ? Tone.Warn : Tone.Strong),
            new("Minimum und Niedrig ", Tone.Dim), new(plan.IdleLift.ToString("+0;-0;0", inv).PadRight(6), plan.IdleLift > 0 ? Tone.Warn : Tone.Strong),
            new("Mittel und Hoch ", Tone.Dim), new("0", Tone.Strong),
        ];
        yield return [];
        yield return [new(" WARUM", Tone.Heading)];
        foreach (var reason in plan.Reasons)
        {
            var first = true;
            foreach (var part in Wrap(reason, Width - 7)) { yield return [new(first ? "   - " : "     "), new(part)]; first = false; }
        }
        yield return [];
        yield return [new(" ABLAUF", Tone.Heading)];
        yield return [new("   Neuer Laufordner. Es beginnt sofort die Endprüfung (60 min); scheitert sie, wird stabilisiert.")];
        yield return [new("   Kernzuordnung und CO-Suche laufen nicht noch einmal.")];
    }

    /// <summary>Ergebnisansicht nach Stabilitätstest oder Probelauf: Ausgang und die letzten Zeilen des Protokolls, gefärbt nach ihrem Befund.</summary>
    public static IEnumerable<Span[]> TextResultLines(bool ok, string good, string bad, IReadOnlyList<string> lastLogLines, string logPath)
    {
        yield return ok ? [new("   \u2588 ", Tone.Good), new(good, Tone.Good)] : [new("   \u2588 ", Tone.Bad), new(bad, Tone.Bad)];
        yield return [];
        yield return [new(" ABSCHLUSS LAUT PROTOKOLL", Tone.Heading)];
        foreach (var l in lastLogLines)
            foreach (var part in Wrap(l, Width - 5))
                yield return [new("   " + part, LineTone.Classify(l))];
        yield return [];
        yield return [new("   Vollständiges Protokoll: " + logPath)];
    }

    /// <summary>Ergebnisansicht nach einem Suchlauf.</summary>
    public static IEnumerable<Span[]> ResultLines(bool ok, TuneResult? result, int coresPerCcd, int failures, bool? coRestored, bool? platformRestored,
        string runDir, string logPath, IReadOnlyList<string> lastLogLines, int? boostStartMHz = null, int[]? reached = null, IReadOnlyList<FailureRecord>? failureList = null, string? paused = null)
    {
        var inv = CultureInfo.InvariantCulture;
        failureList ??= [];
        // Fehler je Kern: nur Fehler, bei denen der fehlgeschlagene Lastprozess an bestimmte Kerne gebunden war.
        Span Errors(int core)
        {
            var n = failureList.Count(f => f.SuspectCores is { } s && s.Contains(core));
            return n == 0 ? new Span("-", Tone.Dim) : new Span(n.ToString(inv), Tone.Warn);
        }
        var unassigned = failureList.Count(f => f.SuspectCores is not { Length: > 0 });
        yield return ok
            ? [new("   \u2588 ", Tone.Good), new("Der Suchlauf ist vollständig durchgelaufen.", Tone.Good)]
            : paused is not null
            ? [new("   \u2588 ", Tone.Warn), new("Der Suchlauf ist unterbrochen und lässt sich fortsetzen.", Tone.Warn)]
            : [new("   \u2588 ", Tone.Bad), new("Der Suchlauf wurde NICHT regulär beendet.", Tone.Bad)];
        yield return [];
        yield return [new(" ZUSTAND DER CPU JETZT", Tone.Heading)];
        yield return coRestored == true
            ? [new("   CO:                    "), new("alle Kerne stehen wieder auf 0 (geprüft)", Tone.Good)]
            : [new("   CO:                    "), new("NICHT nachgewiesen auf 0. Abhilfe: PC ausschalten und neu starten.", Tone.Bad)];
        if (platformRestored is { } p)
        {
            yield return p
                ? [new("   Curve Shaper, Takt:    "), new("wieder auf den Werten vom Start (geprüft)", Tone.Good)]
                : [new("   Curve Shaper, Takt:    "), new("NICHT nachgewiesen auf Startwerten.", Tone.Bad)];
            if (!p) yield return [new("                          "), new("Keinen Lasttest starten; PC ausschalten und wieder einschalten.", Tone.Bad)];
        }
        yield return [];
        if (result is not null)
        {
            yield return [new(" WERTE ZUM EINTRAGEN INS UEFI", Tone.Heading), new("   Satz A = Suchergebnis, Satz B = mit 2 Punkten Reserve", Tone.Dim)];
            foreach (var line in CoreTable(result.Co.Length, coresPerCcd,
                         ("CO Satz A", c => new Span(result.Co[c].ToString(inv), Tone.Strong)),
                         ("CO Satz B", c => new Span(result.CoReserve[c].ToString(inv))),
                         ("Fehler", Errors)))
                yield return line;
            if (result.Shaper is not null || result.BoostLimitMHz is not null) yield return [];
            if (result.Shaper is { } shaper)
                yield return [new("   Curve Shaper        ", Tone.Dim), new(string.Join("   ", shaper.Select((v, i) => (i < ZenReadout.Tiers.Length ? ZenReadout.Tiers[i] : "Bereich " + i) + " " + Signed(v))), Tone.Strong)];
            if (result.BoostLimitMHz is { } boost)
                yield return [new("   Taktgrenze          ", Tone.Dim), new(boost.ToString(inv) + " MHz", Tone.Strong), new(boostStartMHz is { } b0 ? string.Create(inv, $"   (Start {b0} MHz, also Boost Override +{boost - b0} MHz)") : "")];
            yield return [];
            yield return failures == 0
                ? [new("   Fehler während der Suche: "), new("keine")]
                : [new("   Fehler während der Suche: "), new(failures.ToString(inv), Tone.Warn), new(unassigned > 0 ? $", davon {unassigned} ohne zuordenbaren Kern" : ""), new("   (Einzelheiten im Blatt)", Tone.Dim)];
            yield return [];
            yield return [new(" NÄCHSTER SCHRITT", Tone.Heading)];
            yield return [new("   1. Werte aus Satz A von Hand ins UEFI eintragen (Blatt: "), new("Menüpunkt 7", Tone.Strong), new(").")];
            yield return [new("   2. Mit "), new("Menüpunkt 6", Tone.Strong), new(" vergleichen, dann "), new("Menüpunkt 5", Tone.Strong), new(" (Stabilitätstest). Besteht er nicht: Satz B.")];
            yield return [new("   Ein bestandener Lauf beweist keine dauerhafte Stabilität.", Tone.Dim)];
        }
        else
        {
            if (reached is { Length: > 0 })
            {
                yield return [new(" STAND DER SUCHE BEI ABBRUCH", Tone.Heading), new("   zuletzt bestätigte CO-Werte; auf der CPU steht jetzt wieder 0", Tone.Dim)];
                foreach (var line in CoreTable(reached.Length, coresPerCcd, ("CO bestätigt", c => new Span(reached[c].ToString(inv), Tone.Strong)), ("Fehler", Errors)))
                    yield return line;
                yield return failureList.Count == 0
                    ? [new("   Fehler bisher: keine")]
                    : [new("   Fehler bisher: "), new(failureList.Count.ToString(inv), Tone.Warn), new(unassigned > 0 ? $", davon {unassigned} ohne zuordenbaren Kern" : ""),
                        new("   Zeile \"Fehler\": Zahl je Kern", Tone.Dim)];
                if (failureList.Count > 0)
                {
                    var f = failureList[^1];
                    var text = $"Test {f.Trial}, {LiveRunView.Kind(f.Outcome)}" + (f.SuspectCores is { Length: > 0 } sc ? ", Kern " + string.Join(", ", sc) : ", kein Kern zuordenbar") + ": " + f.Consequence;
                    yield return [new("   Letzter Fehler: "), new(text.Length <= Width - 22 ? text : text[..(Width - 25)] + "...", Tone.Warn)];
                }
                yield return [];
                lastLogLines = [.. lastLogLines.TakeLast(5)];
            }
            if (paused is not null)
            {
                yield return [new(" GRUND", Tone.Heading)];
                foreach (var l in Wrap(ViewingEventLog.SingleLine(paused), Width - 6)) yield return [new("   " + l)];
                yield return [];
                yield return [new(" NÄCHSTER SCHRITT", Tone.Heading)];
                yield return [new("   "), new("Menüpunkt 3", Tone.Strong), new(" setzt den Lauf mit dem gespeicherten Stand fort.")];
                yield return [];
                yield return [new("   Ordner des Laufs: ", Tone.Dim), new(runDir, Tone.Dim)];
                yield return [new("   Protokoll:        ", Tone.Dim), new(logPath, Tone.Dim)];
                yield break;
            }
            yield return [new(" WAS ZULETZT GESCHAH", Tone.Heading), new("   (letzte Zeilen des Protokolls)", Tone.Dim)];
            foreach (var l in lastLogLines) yield return [new("   " + (l.Length <= Width - 5 ? l : l[..(Width - 8)] + "..."))];
            yield return [];
            yield return [new(" NÄCHSTER SCHRITT", Tone.Heading)];
            yield return [new("   Nach Einfrieren oder Abbruch: "), new("Menüpunkt 3", Tone.Strong), new(" setzt den Lauf mit dem gespeicherten Stand fort.")];
            yield return [new("   Beginnt der Lauf gar nicht, steht der Grund in den Zeilen oben und vollständig im Protokoll.")];
        }
        yield return [];
        yield return [new("   Ordner des Laufs: ", Tone.Dim), new(runDir, Tone.Dim)];
        yield return [new("   Protokoll:        ", Tone.Dim), new(logPath, Tone.Dim)];
    }
}

/// <summary>Merkt sich die letzten Zeilen eines Textstroms und reicht alles unverändert weiter.</summary>
public sealed class TailWriter(TextWriter inner, int keep = 12) : TextWriter
{
    private readonly Queue<string> _lines = new();
    private readonly System.Text.StringBuilder _open = new();
    public override System.Text.Encoding Encoding => inner.Encoding;
    public IReadOnlyList<string> Lines { get { lock (_lines) return [.. _lines]; } }
    public string Last { get { lock (_lines) return _lines.Count > 0 ? _lines.Last() : ""; } }
    public override void Write(char value) => Write(value.ToString());
    public override void Write(string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        inner.Write(value);
        Track(value);
    }

    private void Track(string value)
    {
        lock (_lines)
        {
            foreach (var c in value)
            {
                if (c == '\r') continue;
                if (c != '\n') { _open.Append(c); continue; }
                if (_open.ToString().Trim().Length > 0)
                {
                    _lines.Enqueue(_open.ToString().Trim());
                    while (_lines.Count > keep) _lines.Dequeue();
                }
                _open.Clear();
            }
        }
    }
    public override void WriteLine(string? value) { inner.WriteLine(value); Track((value ?? "") + "\n"); }
    public override void WriteLine() { inner.WriteLine(); Track("\n"); }
    public override void Flush() => inner.Flush();
}
