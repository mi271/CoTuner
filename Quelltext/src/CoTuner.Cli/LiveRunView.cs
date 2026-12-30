using System.Globalization;
using CoTuner.Core;
using CoTuner.Preflight;

namespace CoTuner.Cli;

/// <summary>
/// Anzeige während eines Suchlaufs: fester Kopf (Abschnitt, Test, Fortschritt, Temperatur gegen die Grenze, letztes
/// Ergebnis), darunter die Werte je Kern nach CCD und die letzten Entscheidungen. Das Fenster wird an Ort und Stelle
/// überschrieben, nichts läuft durch. Das vollständige Protokoll steht unabhängig davon in der Datei.
/// Die Anzeige liest und zeigt nur; sie schreibt nichts auf die CPU und entscheidet nichts.
/// </summary>
public sealed class LiveRunView(string title, int coresPerCcd, double temperatureLimitC, string logPath, Func<string> lastLogLine,
    Func<DateTime>? utcNow = null, Action<IReadOnlyList<Span[]>>? draw = null, bool readOnly = false) : IRunView
{
    private readonly Func<DateTime> _now = utcNow ?? (() => DateTime.UtcNow);
    /// <summary>Zeichen des Lebenszeichens; reine ASCII-Zeichen, damit jede Konsolenschrift sie darstellt.</summary>
    public const string Alive = "|/-\\";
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
    private int _passed, _failed, _drawnRows;
    private int[]? _confirmed, _platformCo, _shaper;
    private CoreStatus[]? _status;
    private HashSet<int> _loaded = [];
    private int? _boost;
    private int _coTrials, _platformTrials;
    private bool _hasState;

    public void Stage(string stage) { lock (_sync) { _stage = stage; _trial = null; } Redraw(force: true); }

    public void TestStarted(TrialSpec trial, string description, int totalSeconds)
    {
        lock (_sync) { _trial = trial; _description = description; _totalSeconds = totalSeconds; _trialStart = _now(); _peak = null; _part = ""; }
        Redraw(force: true);
    }

    public void Loaded(IReadOnlyCollection<int> cores) { lock (_sync) _loaded = [.. cores]; Redraw(force: true); }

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
            if (o.IsPass)
            {
                _passed++;
                _last = (string.Create(inv, $"Test {trial.Id}: BESTANDEN{(o.PerformanceMHz is { } mhz ? $", Takt unter Volllast im Mittel {mhz:F0} MHz" : "")}"), Tone.Good);
            }
            else if (o.IsInfrastructure)
            {
                _last = ($"Test {trial.Id}: ohne Stabilitätsergebnis ({Kind(o.Kind)})", Tone.Warn);
                Add($"Test {trial.Id} ohne Stabilitätsergebnis: {o.Detail}", Tone.Warn);
            }
            else
            {
                _failed++;
                var where = o.SuspectCores is { Length: > 0 } s ? ", Kern " + string.Join(", ", s) : "";
                _last = ($"Test {trial.Id}: NICHT BESTANDEN, {Kind(o.Kind)}{(o.Part is null ? "" : " im Testteil " + o.Part)}{where}", Tone.Bad);
                Add(_last.Text, Tone.Bad);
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
            _coTrials = state.TrialsRun;
            _hasState = true;
        }
    }

    public void PlatformState(PlatformState state)
    {
        lock (_sync) { _platformCo = [.. state.Co]; _shaper = [.. state.Shaper]; _boost = state.BoostLimitMHz; _platformTrials = state.TrialsRun; _hasState = true; }
    }

    private void Add(string text, Tone tone)
    {
        _messages.Add((_now(), ViewingEventLog.SingleLine(text), tone));
        if (_messages.Count > 4) _messages.RemoveAt(0);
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
            var stageRoom = Math.Max(10, Ui.Width - 1 - 19);
            lines.Add([new("   Abschnitt       ", Tone.Dim), new(_stage.Length <= stageRoom ? _stage : _stage[..(stageRoom - 3)] + "...", Tone.Strong)]);
            if (_trial is { } t)
            {
                var elapsed = Math.Min((now - _trialStart).TotalSeconds, _totalSeconds);
                lines.Add(Fit([new("   Test            ", Tone.Dim), new(string.Create(inv, $"{t.Id}  "), Tone.Strong), new(_description), new(_part.Length > 0 ? "   Teil: " : "", Tone.Dim), new(_part, Tone.Strong)], 2));
                lines.Add([new("   Fortschritt     ", Tone.Dim), new(Ui.Bar(elapsed / Math.Max(1, _totalSeconds), 28), Tone.Heading),
                    new(string.Create(inv, $"  {Ui.Clock(elapsed)} von {Ui.Clock(_totalSeconds)}")), new("   Rest rund " + Ui.Clock(_totalSeconds - elapsed), Tone.Dim)]);
            }
            else
            {
                lines.Add([new("   Test            ", Tone.Dim), new("gerade keiner", Tone.Dim)]);
                var text = lastLogLine();
                lines.Add([new("   Aktuell         ", Tone.Dim), new(text.Length <= Ui.Width - 21 ? text : text[..(Ui.Width - 24)] + "...")]);
            }
            if (_sample?.MaxTemperatureC is { } temp)
            {
                // Aktueller Wert und Höchstwert dieses Tests, jeder nach seiner eigenen Höhe gefärbt: ab 8 Grad unter der Grenze gelb, ab 3 Grad rot.
                Tone ToneOf(double t) => t >= temperatureLimitC - 3 ? Tone.Bad : t >= temperatureLimitC - 8 ? Tone.Warn : Tone.Good;
                var peak = _peak ?? temp;
                lines.Add([new("   Temperatur      ", Tone.Dim), new(Ui.One(temp) + " \u00b0C", ToneOf(temp)),
                    new("   Max ", Tone.Dim), new(Ui.One(peak) + " \u00b0C", ToneOf(peak)),
                    new(string.Create(inv, $"   Grenze {temperatureLimitC:0.#} \u00b0C"), Tone.Dim),
                    new(_sample.PackageW is { } w ? string.Create(inv, $"      Leistung {w:F0} W") : "", Tone.Dim)]);
            }
            else lines.Add([new("   Temperatur      ", Tone.Dim), new("noch kein Messwert", Tone.Dim)]);
            lines.Add(Fit([new("   Letztes Ergebnis", Tone.Dim), new(" " + _last.Text, _last.Tone)], 1));
            // Die Zähler gelten seit diesem Programmstart; die Zahl der im Lauf abgeschlossenen Tests kommt aus dem gespeicherten
            // Stand und stimmt deshalb auch nach dem Fortsetzen.
            lines.Add([new("   Bisher          ", Tone.Dim),
                new(_hasState ? string.Create(inv, $"im Lauf {_coTrials + _platformTrials} Tests fertig; ") : ""), new("seit diesem Start: "),
                new(string.Create(inv, $"{_passed} bestanden"), _passed > 0 ? Tone.Good : Tone.Dim), new(", "),
                new(string.Create(inv, $"{_failed} nicht bestanden"), _failed > 0 ? Tone.Warn : Tone.Dim)]);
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
                    // zeigt die Zeile nur, ob auf dem Kern gerade Last läuft.
                    var platform = _shaper is not null;
                    var loaded = _trial is null ? [] : _loaded;
                    rows.Add(("Stand", c =>
                        !platform && st[c] == CoreStatus.FloorReached ? new Span("Grenze", Tone.Good)
                        : !platform && st[c] != CoreStatus.Active ? new Span("fertig", Tone.Good)
                        : loaded.Contains(c) ? new Span("testet", Tone.Writes)
                        : new Span("idle", Tone.Dim)));
                }
                if (_sample is { } smp)
                {
                    rows.Add(("Takt MHz", c => smp.CoreEffectiveMHz.TryGetValue(c, out var mhz) ? new Span(mhz.ToString("F0", inv)) : new Span("-", Tone.Dim)));
                    rows.Add(("Last %", c => smp.CoreLoadPct.TryGetValue(c, out var load) ? new Span(load.ToString("F0", inv), load >= 50 ? Tone.None : Tone.Dim) : new Span("-", Tone.Dim)));
                }
                lines.AddRange(Ui.CoreTable(count, coresPerCcd, [.. rows]));
                if (_shaper is { } sh)
                    lines.Add([new(" Phase 2/3", Tone.Heading), new("  Curve Shaper ", Tone.Dim), new(string.Join("  ", sh.Select((x, i) => (i < ZenReadout.Tiers.Length ? ZenReadout.Tiers[i] : "B" + i) + " " + x.ToString(inv))), Tone.Strong),
                        new("    Taktgrenze ", Tone.Dim), new(_boost is { } b ? b.ToString(inv) + " MHz" : "-", Tone.Strong)]);
                lines.Add([new(" " + Ui.Rule(), Tone.Dim)]);
            }
            lines.Add([new(" ENTSCHEIDUNGEN UND FEHLER", Tone.Heading), new("   (neueste unten; alles Weitere im Protokoll)", Tone.Dim)]);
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
