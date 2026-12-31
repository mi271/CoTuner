using System.Globalization;
using CoTuner.Core;
using CoTuner.Preflight;

namespace CoTuner.Cli;

/// <summary>
/// Anzeige während eines Suchlaufs: fester Kopf (Abschnitt, Test, Fortschritt, Temperatur gegen die Grenze, letztes
/// Ergebnis), darunter die Werte je Kern nach CCD und die letzten Ereignisse. Das Fenster wird an Ort und Stelle
/// überschrieben, nichts läuft durch. Das vollständige Protokoll steht unabhängig davon in der Datei.
/// Die Anzeige liest und zeigt nur; sie schreibt nichts auf die CPU und entscheidet nichts.
/// </summary>
public sealed class LiveRunView(string title, int coresPerCcd, double temperatureLimitC, string logPath, Func<string> lastLogLine,
    Func<DateTime>? utcNow = null, Action<IReadOnlyList<Span[]>>? draw = null, bool readOnly = false) : IRunView
{
    private readonly Func<DateTime> _now = utcNow ?? (() => DateTime.UtcNow);
    /// <summary>Zeichen des Lebenszeichens; reine ASCII-Zeichen, damit jede Konsolenschrift sie darstellt.</summary>
    public const string Alive = "|/-\\";
    /// <summary>So viele Einträge zeigt "Letzte Ereignisse" höchstens; ältere stehen nur noch im Protokoll.</summary>
    public const int MaxEvents = 5;
    private readonly object _sync = new();
    private Timer? _ticker;
    private bool _closed;
    private readonly List<(DateTime At, string Text, Tone Tone)> _messages = [];
    private readonly DateTime _started = (utcNow ?? (() => DateTime.UtcNow))();
    private string _stage = "Vorprüfung";
    private TrialSpec? _trial;
    private string _description = "", _part = "";
    private int _totalSeconds;
    private DateTime _trialStart, _lastDraw;
    private SensorSample? _sample;
    private double? _peak;
    private (string Text, Tone Tone) _last = ("noch kein Test abgeschlossen", Tone.Dim);
    private int _drawnRows;
    /// <summary>Kerne, die der laufende Test prüft: Ihr Wert weicht vom bestätigten ab. Mitbelastete Kerne gehören nicht dazu.</summary>
    private int[] _tested = [];
    /// <summary>Letztes Ergebnis je geprüftem Kern; bleibt stehen, bis derselbe Kern mit einem anderen Wert geprüft wird.</summary>
    private readonly Dictionary<int, (int Value, bool Passed)> _results = [];
    private int[]? _confirmed, _platformCo, _shaper, _shaperTest, _coTest;
    private int? _boostTest;
    private CoreStatus[]? _status;
    private HashSet<int> _loaded = [];
    private int? _boost;

    public void Stage(string stage) { lock (_sync) { _stage = stage; _trial = null; } Redraw(force: true); }

    public void TestStarted(TrialSpec trial, string description, int totalSeconds)
    {
        lock (_sync)
        {
            _trial = trial; _description = description; _totalSeconds = totalSeconds; _trialStart = _now(); _peak = null; _part = "";
            // Nur in Phase 1 gibt es geprüfte Einzelkerne: dort weicht der Testwert vom bestätigten Wert ab.
            _tested = _shaper is null && !readOnly && _confirmed is { } conf && trial.Vector is { } v && v.Length == conf.Length
                ? [.. Enumerable.Range(0, v.Length).Where(c => v[c] != conf[c])] : [];
            foreach (var c in _tested)
                if (_results.TryGetValue(c, out var old) && old.Value != trial.Vector[c]) _results.Remove(c);
        }
        Redraw(force: true);
    }

    public void Loaded(IReadOnlyCollection<int> cores) { lock (_sync) _loaded = [.. cores]; Redraw(force: true); }

    public void CoreFailed(int core, int value) { lock (_sync) _results[core] = (value, false); Redraw(force: true); }

    /// <summary>Kernliste in Worten, aufsteigend; drei oder mehr aufeinanderfolgende Kerne als Bereich: "3", "0 bis 7", "0 bis 2, 4 bis 15", "8, 9, 12".</summary>
    public static string CoreList(IReadOnlyList<int> cores)
    {
        var parts = new List<string>();
        for (var i = 0; i < cores.Count;)
        {
            var j = i;
            while (j + 1 < cores.Count && cores[j + 1] == cores[j] + 1) j++;
            if (j - i >= 2) parts.Add($"{cores[i]} bis {cores[j]}");
            else for (var k = i; k <= j; k++) parts.Add(cores[k].ToString(CultureInfo.InvariantCulture));
            i = j + 1;
        }
        return string.Join(", ", parts);
    }

    /// <summary>Wer und was geprüft wurde, ohne Testnummer: "Kern 3: Vortest mit -30", "Kern 0 bis 7: voller Test", sonst die Beschreibung des Tests.</summary>
    private string Subject(TrialSpec trial)
    {
        if (_tested.Length == 0) return _description.Length > 0 ? _description : "Test";
        var what = trial.Kind == TrialKind.PreTest ? "Vortest" : "voller Test";
        var values = _tested.Select(c => trial.Vector[c]).Distinct().ToList();
        return $"{Who()}: {what}{(values.Count == 1 ? " mit " + values[0].ToString(CultureInfo.InvariantCulture) : "")}";
    }

    /// <summary>"Kern 3", "Kern 0 bis 7"; eine lange, lückenhafte Liste wird zur Zahl ("12 Kerne"), welche es sind, zeigt die Zeile "CO im Test".</summary>
    private string Who() => CoreList(_tested) is { Length: <= 16 } list ? "Kern " + list : $"{_tested.Length} Kerne";

    public void Part(string part) { lock (_sync) _part = part; Redraw(force: true); }

    public void Sample(SensorSample sample)
    {
        lock (_sync)
        {
            _sample = sample;
            if (sample.MaxTemperatureC is { } t && (_peak is null || t > _peak)) _peak = t;
        }
        Redraw(force: false);
    }

    public void TestFinished(TrialSpec trial, Observation o)
    {
        var inv = CultureInfo.InvariantCulture;
        lock (_sync)
        {
            var subject = Subject(trial);
            if (o.IsPass)
            {
                foreach (var c in _tested) _results[c] = (trial.Vector[c], true);
                _last = (string.Create(inv, $"{subject} bestanden{(o.PerformanceMHz is { } mhz ? $", Volllast-Takt {mhz:F0} MHz" : "")}"), Tone.Good);
                Add($"{subject} bestanden", Tone.Good);
            }
            else if (o.IsInfrastructure)
            {
                // Kein Stabilitätsergebnis: weder bestanden noch Fehler, bei keinem Kern.
                _last = ($"{subject} ohne Ergebnis ({Kind(o.Kind)})", Tone.Warn);
                Add($"{subject} ohne Stabilitätsergebnis: {o.Detail}", Tone.Warn);
            }
            else
            {
                // "Fehler" bekommt nur ein Kern, dem das Suchverfahren den Fehler zuordnet (CoreFailed). Hier steht nur der Text:
                // bei mehreren geprüften Kernen ist der Auslöser noch offen.
                var cause = $"{Kind(o.Kind)}{(o.Part is null ? "" : " im Testteil " + o.Part)}";
                _last = (_tested.Length > 1 ? $"{subject} NICHT BESTANDEN, Auslöser noch offen" : $"{subject} NICHT BESTANDEN, {cause}", Tone.Bad);
                // In der Liste knapper, damit Ursache und zuletzt belastete Kerne in die Zeile passen.
                var where = o.SuspectCores is { Length: > 0 } s ? ", Last auf Kern " + string.Join(", ", s) : "";
                var values = _tested.Select(c => trial.Vector[c]).Distinct().ToList();
                var who = _tested.Length == 0 ? subject : $"{Who()}{(values.Count == 1 ? " mit " + values[0].ToString(inv) : "")}";
                Add($"{who} NICHT BESTANDEN: {Kind(o.Kind)}{(o.Part is null ? "" : " im " + o.Part)}{where}", Tone.Bad);
            }
        }
        Redraw(force: true);
    }

    public void Message(string text, Tone tone) { lock (_sync) Add(text, tone); Redraw(force: true); }

    public void CoState(TunerState state)
    {
        lock (_sync)
        {
            _confirmed = [.. state.Validated];
            _status = [.. state.Cores.Select(c => c.Status)];
        }
    }

    /// <summary>
    /// Zusatz zum Testnamen in Endprüfung und Folgeschritten: was dieser Test gegenüber dem bestätigten Stand anders setzt,
    /// etwa " mit Maximum +1". Leer, wenn der Test die bestätigten Werte prüft.
    /// </summary>
    private string TestedChange()
    {
        var inv = CultureInfo.InvariantCulture;
        if (_shaper is not { } sh || _shaperTest is not { } test || test.Length != sh.Length) return "";
        var parts = new List<string>();
        for (var i = 0; i < sh.Length; i++)
            if (test[i] != sh[i]) parts.Add((i < ZenReadout.Tiers.Length ? ZenReadout.Tiers[i] : "B" + i) + " " + test[i].ToString("+0;-0;0", inv));
        if (_boostTest is { } b && _boost is { } confirmed && b != confirmed) parts.Add("Taktgrenze " + b.ToString(inv) + " MHz");
        if (_coTest is { } co && _platformCo is { } now && co.Length == now.Length)
        {
            var deltas = Enumerable.Range(0, co.Length).Select(i => co[i] - now[i]).Where(d => d != 0).Distinct().ToList();
            if (deltas.Count == 1) parts.Add($"CO {Math.Abs(deltas[0]).ToString(inv)} {(deltas[0] < 0 ? "tiefer" : "höher")}");
            else if (deltas.Count > 1) parts.Add("geänderten CO-Werten");
        }
        return parts.Count == 0 ? "" : " mit " + string.Join(", ", parts);
    }

    public void PlatformState(PlatformState state)
    {
        lock (_sync)
        {
            _platformCo = [.. state.Co]; _shaper = [.. state.Shaper]; _boost = state.BoostLimitMHz;
            // Der laufende Test kann andere Werte prüfen als die bestätigten: Beides wird getrennt gezeigt.
            _shaperTest = state.InFlight is { } t ? [.. t.Shaper] : null;
            _boostTest = state.InFlight?.BoostLimitMHz;
            _coTest = state.InFlight is { } u ? [.. u.Co] : null;
        }
    }

    private void Add(string text, Tone tone)
    {
        _messages.Add((_now(), ViewingEventLog.SingleLine(text), tone));
        if (_messages.Count > MaxEvents) _messages.RemoveAt(0);
    }

    public static string Kind(OutcomeKind kind) => kind switch
    {
        OutcomeKind.ComputeError => "Rechenfehler",
        OutcomeKind.WheaError => "WHEA-Fehler",
        OutcomeKind.ProcessCrash => "Lastprogramm abgestürzt",
        OutcomeKind.Hang => "Lastprogramm reagiert nicht",
        OutcomeKind.SystemCrash => "Einfrieren oder Neustart",
        OutcomeKind.ThermalAbort => "Temperaturgrenze erreicht",
        OutcomeKind.ToolError => "Fehler eines Hilfsprogramms",
        _ => kind.ToString(),
    };

    /// <summary>Der Inhalt des Fensters als Zeilen. Ohne Nebenwirkung, damit er prüfbar ist.</summary>
    public IReadOnlyList<Span[]> Render()
    {
        var inv = CultureInfo.InvariantCulture;
        lock (_sync)
        {
            var now = _now();
            var lines = new List<Span[]>();
            // Lebenszeichen: Das Zeichen wechselt jede Sekunde, daneben steht die Uhrzeit mit Sekunden. Beides zeichnet das
            // Programm selbst; bleibt es stehen, arbeitet das Programm nicht mehr.
            var local = now.ToLocalTime();
            var alive = Alive[(int)(local.Ticks / TimeSpan.TicksPerSecond % Alive.Length)] + " " + local.ToString("HH:mm:ss", inv);
            lines.AddRange(Ui.TitleLines(title, alive + "   läuft seit " + Ui.Clock((now - _started).TotalSeconds)));
            // Ist die Zeile zu lang, wird der Abschnittstext gekürzt. Eine Dauer laut Plan steht hier bewusst nicht: sie galt
            // dem ganzen Lauf und las sich neben dem Abschnitt wie dessen Dauer.
            var stageRoom = Math.Max(10, Ui.Width - 1 - LabelWidth);
            lines.Add([Label("Abschnitt"), new(_stage.Length <= stageRoom ? _stage : _stage[..(stageRoom - 3)] + "...", Tone.Strong)]);
            if (_trial is { } t)
            {
                var elapsed = Math.Min((now - _trialStart).TotalSeconds, _totalSeconds);
                lines.Add(Fit([Label("Test"), new(_description + TestedChange(), Tone.Strong), new(_part.Length > 0 ? "   Teil: " : "", Tone.Dim), new(_part, Tone.Strong)], 1));
                lines.Add([Label("Fortschritt"), new(Ui.Bar(elapsed / Math.Max(1, _totalSeconds), 28), Tone.Heading),
                    new(string.Create(inv, $"  {Ui.Clock(elapsed)} von {Ui.Clock(_totalSeconds)}")), new("   Rest rund " + Ui.Clock(_totalSeconds - elapsed), Tone.Dim)]);
            }
            else
            {
                lines.Add([Label("Test"), new("gerade keiner", Tone.Dim)]);
                var text = lastLogLine();
                lines.Add([Label("Aktuell"), new(text.Length <= Ui.Width - 2 - LabelWidth ? text : text[..(Ui.Width - 5 - LabelWidth)] + "...")]);
            }
            if (_sample?.MaxTemperatureC is { } temp)
            {
                // Aktueller Wert und Höchstwert dieses Tests, jeder nach seiner eigenen Höhe gefärbt: ab 8 Grad unter der Grenze gelb, ab 3 Grad rot.
                Tone ToneOf(double t) => t >= temperatureLimitC - 3 ? Tone.Bad : t >= temperatureLimitC - 8 ? Tone.Warn : Tone.Good;
                var peak = _peak ?? temp;
                lines.Add([Label("Temperatur"), new(Ui.One(temp) + " \u00b0C", ToneOf(temp)),
                    new("   Max ", Tone.Dim), new(Ui.One(peak) + " \u00b0C", ToneOf(peak)),
                    new(string.Create(inv, $"   Grenze {temperatureLimitC:0.#} \u00b0C"), Tone.Dim),
                    new(_sample.PackageW is { } w ? string.Create(inv, $"      Leistung {w:F0} W") : "", Tone.Dim)]);
            }
            else lines.Add([Label("Temperatur"), new("noch kein Messwert", Tone.Dim)]);
            lines.Add(Fit([Label("Letztes Ergebnis"), new(_last.Text, _last.Tone)], 1));
            lines.Add([new(" " + Ui.Rule(), Tone.Dim)]);

            var vector = _trial?.Vector is { Length: > 0 } v ? v : _platformCo ?? _confirmed;
            var count = vector?.Length ?? _confirmed?.Length ?? _sample?.CoreEffectiveMHz.Count ?? 0;
            if (count > 0)
            {
                var rows = new List<(string, Func<int, Span>)>();
                if (_confirmed is { } conf && conf.Length == count)
                    rows.Add(("CO bestätigt", c => new Span(conf[c].ToString(inv), Tone.Strong)));
                if (_trial?.Vector is { Length: > 0 } test && test.Length == count)
                    rows.Add((readOnly ? "CO aktiv" : "CO im Test", c => new Span(test[c].ToString(inv),
                        readOnly ? Tone.Strong : _confirmed is { } cf && cf.Length == count && cf[c] == test[c] ? Tone.None : Tone.Writes)));
                if (_status is { } st && st.Length == count)
                {
                    // Augenblicklicher Zustand je Kern. In Phase 1 hat "fertig" Vorrang (der CO-Wert dieses Kerns steht fest, auch
                    // wenn er gerade mitbelastet wird). In den Phasen 2 und 3 wird an allen Kernen gemeinsam weitergesucht: dort
                    // zeigt die Zeile nur, ob auf dem Kern gerade Last läuft. Läuft keine Last, steht beim zuletzt geprüften Kern
                    // sein Ergebnis: "bestanden" oder, wenn ihm das Suchverfahren einen Fehler zugeordnet hat, "Fehler".
                    var platform = _shaper is not null;
                    var loaded = _trial is null ? [] : _loaded;
                    rows.Add(("Stand", c =>
                        !platform && st[c] == CoreStatus.FloorReached ? new Span("Grenze", Tone.Good)
                        : !platform && st[c] != CoreStatus.Active ? new Span("fertig", Tone.Good)
                        : loaded.Contains(c) ? new Span("testet", Tone.Writes)
                        : !platform && _results.TryGetValue(c, out var r) ? r.Passed ? new Span("bestanden", Tone.Good) : new Span("Fehler", Tone.Bad)
                        : new Span("idle", Tone.Dim)));
                }
                if (_sample is { } smp)
                {
                    rows.Add(("Takt MHz", c => smp.CoreEffectiveMHz.TryGetValue(c, out var mhz) ? new Span(mhz.ToString("F0", inv)) : new Span("-", Tone.Dim)));
                    rows.Add(("Last %", c => smp.CoreLoadPct.TryGetValue(c, out var load) ? new Span(load.ToString("F0", inv), load >= 50 ? Tone.None : Tone.Dim) : new Span("-", Tone.Dim)));
                }
                lines.AddRange(Ui.CoreTable(count, coresPerCcd, [.. rows]));
                if (_shaper is { } sh)
                {
                    // Wie beim CO: bestätigter Stand und Werte des laufenden Tests untereinander; im Test abweichende Werte hervorgehoben.
                    var testing = _trial is not null && _shaperTest is { } st2 && st2.Length == sh.Length ? st2 : null;
                    Span[] Row(string label, int[] values, int? boost, int[]? reference, int? referenceBoost)
                    {
                        var row = new List<Span> { new(" Curve Shaper", Tone.Heading), new(" " + label.PadRight(10), Tone.Dim) };
                        for (var i = 0; i < values.Length; i++)
                        {
                            row.Add(new((i < ZenReadout.Tiers.Length ? ZenReadout.Tiers[i] : "B" + i) + " ", Tone.Dim));
                            row.Add(new(values[i].ToString("+0;-0;0", inv) + "  ", reference is not null && reference[i] != values[i] ? Tone.Writes : Tone.Strong));
                        }
                        row.Add(new(" Taktgrenze ", Tone.Dim));
                        row.Add(new(boost is { } b ? b.ToString(inv) + " MHz" : "-", referenceBoost is not null && referenceBoost != boost ? Tone.Writes : Tone.Strong));
                        return [.. row];
                    }
                    lines.Add(Row("bestätigt", sh, _boost, null, null));
                    lines.Add(testing is null
                        ? [new(" Curve Shaper", Tone.Heading), new(" im Test   ", Tone.Dim), new("gerade kein Test", Tone.Dim)]
                        : Row("im Test", testing, _boostTest ?? _boost, sh, _boost));
                }
                lines.Add([new(" " + Ui.Rule(), Tone.Dim)]);
            }
            lines.Add([new(" LETZTE EREIGNISSE", Tone.Heading), new("   (neueste unten; alles Weitere im Protokoll)", Tone.Dim)]);
            if (_messages.Count == 0) lines.Add([new("   noch keine", Tone.Dim)]);
            foreach (var (at, text, tone) in _messages)
            {
                var shown = text.Length <= Ui.Width - 14 ? text : text[..(Ui.Width - 17)] + "...";
                lines.Add([new("   " + at.ToLocalTime().ToString("HH:mm", inv) + "  ", Tone.Dim), new(tone == Tone.Bad ? "\u2588 " : "", Tone.Bad), new(shown, tone)]);
            }
            lines.Add([new(" " + Ui.Rule(), Tone.Dim)]);
            lines.Add([new("  "), new("[Strg+C]", Tone.Strong), new(readOnly ? " Test beenden (dieser Test ändert keine Werte)" : " laufenden Test beenden und alle Werte zurückstellen")]);
            lines.Add([new("  Vollständiges Protokoll: " + ShortPath(logPath), Tone.Dim)]);
            // Jede Zeile der Tafel ist genau eine Zeile im Fenster, gleich was ein Ereignis oder ein Programm an Text liefert.
            return [.. lines.Select(l => l.Select(x => x with { Text = OneLine(x.Text) }).ToArray())];
        }
    }

    /// <summary>
    /// Kürzt genau einen Teil einer Zeile (den frei formulierten Text) so, dass die ganze Zeile ins Fenster passt. Was rechts
    /// davon steht, bleibt vollständig sichtbar.
    /// </summary>
    /// <summary>Breite des Beschriftungsfelds im Kopf: drei Zeichen Einzug, die längste Beschriftung ("Letztes Ergebnis") und ein Leerzeichen.</summary>
    public const int LabelWidth = 20;

    /// <summary>Beschriftung einer Kopfzeile, immer gleich breit, damit die Werte aller Zeilen in derselben Spalte beginnen.</summary>
    private static Span Label(string name) => new(("   " + name).PadRight(LabelWidth), Tone.Dim);

    public static Span[] Fit(Span[] line, int flexible)
    {
        var over = line.Sum(s => s.Text.Length) - (Ui.Width - 1);
        if (over <= 0) return line;
        var text = line[flexible].Text;
        var keep = Math.Max(0, text.Length - over - 3);
        var result = (Span[])line.Clone();
        result[flexible] = line[flexible] with { Text = text[..keep] + "..." };
        return result;
    }

    /// <summary>Ersetzt Steuerzeichen durch Leerzeichen, ohne die Länge zu ändern (Spalten bleiben stehen).</summary>
    public static string OneLine(string text) => text.Any(char.IsControl) ? string.Concat(text.Select(ch => char.IsControl(ch) ? ' ' : ch)) : text;

    private static string ShortPath(string path)
    {
        var parts = path.Split('/', '\\');
        return parts.Length <= 3 ? path : string.Join(Path.DirectorySeparatorChar, parts[^3..]);
    }

    /// <summary>Zeichnet höchstens einmal je Sekunde neu, ausser ein Ereignis verlangt es sofort.</summary>
    public void Redraw(bool force)
    {
        IReadOnlyList<Span[]> lines;
        lock (_sync)
        {
            var now = _now();
            if (!force && (now - _lastDraw).TotalSeconds < 1) return;
            _lastDraw = now;
        }
        lines = Render();
        if (draw is not null) { draw(lines); return; }
        lock (_sync)
        {
            if (_closed) return; // nach dem Ende zeichnet das Lebenszeichen nicht mehr über die Ergebnisansicht
            try
            {
                Console.CursorVisible = false;
                Console.SetCursorPosition(0, 0);
                var width = Math.Max(20, Math.Min(Ui.Width, Console.WindowWidth - 1));
                var rows = Math.Max(lines.Count, _drawnRows);
                for (var i = 0; i < rows; i++)
                {
                    var used = 0;
                    if (i < lines.Count)
                        foreach (var span in lines[i])
                        {
                            // Kein Zeilenumbruch und kein Steuerzeichen erreicht das Fenster: Jede Zeile der Tafel bleibt eine Zeile.
                            var clean = OneLine(span.Text);
                            var text = clean.Length <= width - used ? clean : clean[..Math.Max(0, width - used)];
                            ColorConsole.WriteRaw(text, span.Tone);
                            used += text.Length;
                        }
                    ColorConsole.WriteRaw(new string(' ', Math.Max(0, width - used)) + Environment.NewLine, Tone.None);
                }
                _drawnRows = lines.Count;
            }
            catch (Exception ex) when (ex is IOException or ArgumentOutOfRangeException or PlatformNotSupportedException or System.Security.SecurityException)
            {
                // Fenster zu klein oder Konsole nicht steuerbar: Der Lauf geht weiter, das Protokoll bleibt vollständig.
            }
        }
    }

    /// <summary>
    /// Zeichnet ab jetzt jede Sekunde neu, auch wenn kein Messwert und kein Ereignis eintrifft. Daran ist auf einen Blick
    /// zu erkennen, dass das Programm arbeitet. Liest und schreibt nichts ausser dem Fensterinhalt.
    /// </summary>
    public void StartTicker()
    {
        lock (_sync) _ticker ??= new Timer(_ => { try { Redraw(force: true); } catch (Exception ex) when (ex is not OutOfMemoryException) { /* Anzeige darf den Lauf nie stören */ } }, null, 1000, 1000);
    }

    public void Close()
    {
        Timer? ticker;
        lock (_sync) { ticker = _ticker; _ticker = null; _closed = true; }
        ticker?.Dispose();
        try { Console.CursorVisible = true; } catch (Exception ex) when (ex is IOException or PlatformNotSupportedException) { /* ohne Folgen */ }
    }
}
