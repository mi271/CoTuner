using System.Globalization;
using System.Text.Json;
using CoTuner.Core;
using CoTuner.Preflight;

namespace CoTuner.Cli;

/// <summary>Menü, Ansichten und die Anzeige des Suchlaufs. Die Befehle selbst stehen in Program.cs.</summary>
public static partial class Program
{
    /// <summary>Kerne je CCD für die Anzeige, aus dem erkannten Aufbau des Prozessors.</summary>
    private static int CoresPerCcd => Cpu.CoresPerCcd;

    /// <summary>Ordner und Zustand des zuletzt in diesem Prozess beendeten Suchlaufs, für die Ergebnisansicht.</summary>
    private static (string RunDir, bool? CoRestored, bool? PlatformRestored)? LastTune;

    /// <summary>
    /// Suchlauf. Mit "--anzeige tafel" (so ruft ihn das Menü auf) erscheint statt des durchlaufenden Texts die feste
    /// Anzeige; der vollständige Text geht dann in die Mitschrift des Menüs oder, ohne Menü, in eine eigene Datei unter
    /// runs\menue-ausgaben. Beide Dateien werden zeilenweise ohne Zwischenpuffer geschrieben.
    /// </summary>
    private static int TuneCommand(Dictionary<string, string> opt) =>
        WithBoard(opt, opt.ContainsKey("abschliessen") ? "4" : opt.ContainsKey("resume") ? "3" : "2", opt.ContainsKey("resume") ? "Suchlauf, fortgesetzt" : "Suchlauf", readOnly: false, TuneInner,
            (code, tail, logPath) => ShowTuneResult(code == 0, tail, logPath));

    private static int StabilityTestCommand(Dictionary<string, string> opt) =>
        WithBoard(opt, "5", "Stabilitätstest", readOnly: true, StabilityTestInner, (code, tail, logPath) =>
        {
            Ui.Title("Ergebnis des Stabilitätstests");
            Ui.Blank();
            foreach (var line in Ui.TextResultLines(code == 0, "Der Stabilitätstest ist bestanden.", "Der Stabilitätstest ist NICHT bestanden oder wurde nicht regulär beendet.", tail, logPath)) Ui.Line(line);
        });

    private static int BurstCheckCommand(Dictionary<string, string> opt) =>
        WithBoard(opt, "8", "Probelauf", readOnly: true, BurstCheckInner, (code, tail, logPath) =>
        {
            Ui.Title("Ergebnis des Probelaufs");
            Ui.Blank();
            if (LastBurst is { } burst)
            {
                foreach (var line in Ui.BurstResultLines(burst, CoresPerCcd, logPath)) Ui.Line(line);
                return;
            }
            foreach (var line in Ui.TextResultLines(code == 0, "Der Probelauf ist vollständig durchgelaufen.", "Der Probelauf ist NICHT in Ordnung oder wurde nicht regulär beendet.", tail, logPath)) Ui.Line(line);
        });

    /// <summary>
    /// Führt einen Befehl mit der festen Anzeige aus, wenn er mit "--start ja --anzeige tafel" aufgerufen ist und ein Fenster
    /// hat; sonst unverändert mit durchlaufendem Text. Mit Anzeige geht der vollständige Text in die Mitschrift des Menüs
    /// oder, ohne Menü, in eine eigene Datei unter runs\menue-ausgaben; beide werden zeilenweise ohne Zwischenpuffer geschrieben.
    /// </summary>
    private static int WithBoard(Dictionary<string, string> opt, string choice, string title, bool readOnly,
        Func<Dictionary<string, string>, Func<double, string, string, IRunView>?, int> inner, Action<int, IReadOnlyList<string>, string> showResult)
    {
        var board = opt.GetValueOrDefault("anzeige") == "tafel" && opt.GetValueOrDefault("start") == "ja" && !Console.IsOutputRedirected;
        if (!board) return inner(opt, null);
        Action stopOwn = () => { };
        if (ColorConsole.Transcript is null) (_, _, stopOwn) = StartTranscript(Path.Combine(Layout(opt).Root, "runs"), choice);
        var logPath = TranscriptPath ?? "(Protokoll konnte nicht angelegt werden)";
        var (screen, screenError) = (Console.Out, Console.Error);
        var tail = new TailWriter(ColorConsole.Transcript ?? TextWriter.Null, keep: 14);
        LiveRunView? live = null;
        LastTune = null;
        int code;
        Console.SetOut(tail);
        Console.SetError(tail);
        try
        {
            code = inner(opt, (limit, runDir, planned) =>
            {
                Screen.Reset();
                live = new LiveRunView(title, CoresPerCcd, limit, logPath, () => tail.Last, readOnly: readOnly);
                live.StartTicker();
                return live;
            });
        }
        catch (Exception ex) when (ex is TunerStartException or GuardViolationException or ArgumentException or PlatformNotSupportedException or InvalidOperationException
                                       or IOException or JsonException or FormatException)
        {
            tail.WriteLine("Fehler: " + ex.Message);
            code = 2;
        }
        finally
        {
            Console.SetOut(screen);
            Console.SetError(screenError);
            live?.Close();
        }
        showResult(code, tail.Lines, logPath);
        stopOwn();
        return code;
    }

    private static void ShowTuneResult(bool ok, IReadOnlyList<string> lastLines, string logPath)
    {
        TuneResult? result = null;
        var failures = 0;
        int? boostStart = null;
        int[]? reached = null;
        string? paused = null;
        IReadOnlyList<FailureRecord> failureList = [];
        var runDir = LastTune?.RunDir ?? "(kein Laufordner angelegt)";
        try
        {
            if (LastTune is { } last)
            {
                var resultPath = Path.Combine(last.RunDir, SearchRun.ResultFileName);
                if (ok && File.Exists(resultPath)) result = JsonSerializer.Deserialize<TuneResult>(File.ReadAllText(resultPath), Json.Options);
                SheetToOffer = result is not null;
                var coPath = Path.Combine(last.RunDir, "checkpoint.json");
                var platformPath = Path.Combine(last.RunDir, "checkpoint-phasen-2-3.json");
                var co = File.Exists(coPath) ? new FileCheckpointStore(coPath).Load() : null;
                var platform = File.Exists(platformPath) ? new FileStateStore<PlatformState>(platformPath).Load() : null;
                if (co is not null) failureList = FailureOverview.Collect(co, platform);
                failures = failureList.Count;
                // Zuletzt bestätigter Stand: in den Phasen 2 und 3 deren CO-Werte, sonst die der CO-Suche.
                reached = platform?.Co is { Length: > 0 } pc ? pc : co?.Validated is { Length: > 0 } cv ? cv : null;
                boostStart = platform?.BoostStartMHz;
                paused = platform?.PausedDetail ?? co?.PausedDetail;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException or TunerStartException)
        {
            // Die Ansicht zeigt dann nur, was sicher bekannt ist; die Dateien des Laufs bleiben unberührt.
        }
        Ui.Title("Ergebnis des Suchlaufs");
        Ui.Blank();
        foreach (var line in Ui.ResultLines(ok, result, CoresPerCcd, failures, LastTune?.CoRestored, LastTune?.PlatformRestored, runDir, logPath, lastLines, boostStart, reached, failureList, paused)) Ui.Line(line);
    }

    /// <summary>Ergebnis des zuletzt in diesem Prozess beendeten Probelaufs; null, wenn er vor der ersten Last endete.</summary>
    private static BurstResult? LastBurst;

    /// <summary>true, wenn gerade ein Suchlauf mit Ergebnis geendet hat und sein Blatt noch zum Speichern anzubieten ist.</summary>
    private static bool SheetToOffer;

    /// <summary>Jüngstes Ergebnis mit dem Startwert der Taktgrenze (aus dem Checkpoint desselben Laufs; null, wenn unbekannt).</summary>
    internal static (TuneResult Result, string RunDir, int? BoostStartMHz)? LatestSheet(string runs)
    {
        var (result, source) = StabilityTest.LatestResult(runs);
        if (result is null) return null;
        var dir = Path.Combine(runs, source!);
        int? start = null;
        try
        {
            var path = Path.Combine(dir, "checkpoint-phasen-2-3.json");
            if (File.Exists(path)) start = new FileStateStore<PlatformState>(path).Load()?.BoostStartMHz;
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException or TunerStartException) { /* ohne Startwert zeigt das Blatt nur den Endwert */ }
        return (result, dir, start);
    }

    /// <summary>
    /// Bietet das Blatt zusätzlich an einem Ort nach Wahl zum Speichern an. Das Blatt im Laufordner ist da schon geschrieben;
    /// Abbrechen und jeder Fehler hier lassen es unberührt und enden mit einer Zeile Text.
    /// </summary>
    internal static void SaveSheetAs((TuneResult Result, string RunDir, int? BoostStartMHz) sheet, Func<string, string, SaveChoice>? ask = null)
    {
        Ui.Line(new Span("   \u25aa ", Tone.Heading), new Span("Speicherdialog geöffnet. Liegt er hinter diesem Fenster, steht er in der Taskleiste."));
        var name = "CoTuner-Uebertragungsblatt-" + sheet.Result.FinishedUtc.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".txt";
        var choice = (ask ?? SaveDialog.Ask)("Übertragungsblatt speichern unter", name);
        if (choice.Path is { Length: > 0 } path)
        {
            try
            {
                File.WriteAllText(path, TransferSheet.Render(sheet.Result, sheet.BoostStartMHz, CoresPerCcd), new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
                Ui.Line(new Span("   \u2588 ", Tone.Good), new Span("Gespeichert: ", Tone.Good), new Span(path));
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
                choice = new SaveChoice(null, ex.Message);
            }
        }
        if (choice.Problem is { } problem) Ui.Line(new Span("   \u2588 ", Tone.Warn), new Span("Nicht zusätzlich gespeichert: ", Tone.Warn), new Span(ViewingEventLog.SingleLine(problem)));
        else Ui.Line(new Span("   \u25aa ", Tone.Heading), new Span("Nicht zusätzlich gespeichert."));
        Ui.Text("Das Blatt im Laufordner bleibt: " + Path.Combine(sheet.RunDir, "uebertragung-uefi.txt"), Tone.Dim);
    }

    private static string? Ask(string prompt, string hint = "")
    {
        ColorConsole.Write("  " + prompt, Tone.Strong);
        if (hint.Length > 0) ColorConsole.Write(" " + hint, Tone.Dim);
        ColorConsole.Write(": ", Tone.Strong);
        Console.Out.Flush();
        var answer = ReadLineOrEscape()?.Trim();
        ColorConsole.Transcript?.WriteLine(answer ?? "[Esc]"); // Eingaben stehen sonst nicht in der Mitschrift
        return answer;
    }

    /// <summary>
    /// Liest eine Zeile Taste für Taste. Esc bricht die Eingabe sofort ab, auch mitten in einer Zahl; das Ergebnis ist dann
    /// null und bedeutet überall "zurück". Bei umgeleiteter Eingabe gilt eine Zeile mit dem Zeichen Esc oder das Ende der Eingabe als Esc.
    /// </summary>
    internal static string? ReadLineOrEscape()
    {
        if (Console.IsInputRedirected) return Console.ReadLine() is { } line && !line.Contains('\u001b') ? line : null;
        var text = new System.Text.StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Escape) { ColorConsole.WriteRaw(Environment.NewLine, Tone.None); return null; }
            if (key.Key == ConsoleKey.Enter) { ColorConsole.WriteRaw(Environment.NewLine, Tone.None); return text.ToString(); }
            if (key.Key == ConsoleKey.Backspace)
            {
                if (text.Length == 0) continue;
                text.Length--;
                ColorConsole.WriteRaw("\b \b", Tone.None);
            }
            else if (!char.IsControl(key.KeyChar) && text.Length < 40)
            {
                text.Append(key.KeyChar);
                ColorConsole.WriteRaw(key.KeyChar.ToString(), Tone.None);
            }
        }
    }

    private static bool IsBack(string? answer) => answer is null;

    /// <summary>
    /// Bestätigung mit vorbelegtem "ja" (Suchlauf starten und fortsetzen): die Eingabetaste allein oder "ja" startet, Esc und
    /// jede andere Eingabe starten nichts. Vorher werden bereits gedrückte Tasten verworfen, damit eine doppelt gedrückte
    /// Eingabetaste aus der Abfrage davor den Lauf nicht ungesehen startet.
    /// </summary>
    private static string? AskStartPreset()
    {
        DiscardPendingKeys();
        return Ask("Eingabe", "[ja]");
    }

    /// <summary>Gilt die Antwort auf eine Abfrage mit vorbelegtem "ja" als Zustimmung? Leer (nur Eingabetaste) oder "ja".</summary>
    public static bool IsPresetYes(string? answer) => answer is not null && (answer.Length == 0 || answer == "ja");

    private static void DiscardPendingKeys()
    {
        if (Console.IsInputRedirected) return;
        try { while (Console.KeyAvailable) Console.ReadKey(intercept: true); }
        catch (InvalidOperationException) { /* keine Konsole: nichts zu verwerfen */ }
    }

    /// <summary>Fragt, bis die Eingabe gültig ist oder Esc gedrückt wird. Eine leere Eingabe nimmt die Vorgabe, falls es eine gibt.</summary>
    private static string? AskValid(string prompt, string hint, string? fallback, Func<string, bool> valid, string error)
    {
        while (true)
        {
            var answer = Ask(prompt, hint);
            if (IsBack(answer)) return null;
            if (answer!.Length == 0 && fallback is not null) return fallback;
            answer = answer.Replace('\u2212', '-');
            if (valid(answer)) return answer;
            Ui.Line(new Span("  \u2588 ", Tone.Bad), new Span("Ungültige Eingabe: ", Tone.Bad), new Span(error));
        }
    }

    /// <summary>
    /// Fragt die Taktregel ab: Antwort ist der Wert der Option --taktregel, null bei Esc. Die Vorgabe ist beim ersten
    /// Start "weitersuchen", beim Fortsetzen die zuletzt für diesen Lauf gewählte Regel.
    /// </summary>
    private static string? AskGainRule(bool stopIsDefault)
    {
        Ui.Section("WENN KEIN TAKTGEWINN MEHR MESSBAR IST");
        Ui.Text("[1] weitersuchen: bis zur Fehlergrenze, effizienter, aber mehr Freezes und längere Dauer");
        Ui.Text("[2] aufhören: der Kern oder Taktbereich sinkt nicht weiter, kürzer und mit mehr Reserve");
        var preset = stopIsDefault ? "2" : "1";
        var answer = AskValid("Taktregel", $"(Eingabetaste = {preset}, Esc = zurück)", preset, a => a is "1" or "2", "Bitte 1 oder 2 eingeben.");
        return answer switch { null => null, "2" => "aufhoeren", _ => "weitersuchen" };
    }

    /// <summary>Kopf einer Ansicht: Titel auf geleertem Fenster und wenige Zeilen, was dieser Menüpunkt tut.</summary>
    private static void OpenView(string title, bool writes, params string[] explanation)
    {
        _ = writes;
        Ui.Title(title);
        Ui.Text(string.Join(" ", explanation));
        Ui.Blank();
    }

    internal static void DrawHome(ToolLayout layout)
    {
        var runs = Path.Combine(layout.Root, "runs");
        Ui.Title("Hauptmenü");
        foreach (var l in HomeIntro.TrimEnd().Split('\n')) Ui.Text(l.TrimEnd('\r'));
        Ui.Blank();
        var (latest, source) = StabilityTest.LatestResult(runs);
        Ui.Pair("Letztes Ergebnis", latest is null ? "noch kein vollständiger Suchlauf" : $"{source}, Übertragungsblatt vorhanden", latest is null ? Tone.None : Tone.Good);
        if (OperatingSystem.IsWindows())
            foreach (var problem in SystemProblems()) Ui.Line(new Span("   \u2588 ACHTUNG  ", Tone.Bad), new Span(problem));
        foreach (var note in new[] { OpenRunNote(layout.Root), StabilityTest.UnfinishedNote(runs) })
            if (note is not null) Ui.Line(new Span("   \u2588 HINWEIS  ", Tone.Warn), new Span(note.Length <= Ui.Width - 16 ? note : note[..(Ui.Width - 19)] + "..."));
        Ui.Blank();
        void Group(string name, string hint, Tone tone) => Ui.Line(new Span(" " + name.PadRight(24), tone), new Span(hint, Tone.Dim));
        void Item(string key, string name, string what, Tone tone) =>
            Ui.Line(new Span("   [" + key + "]  ", tone), new Span(name.PadRight(26), Tone.Strong), new Span(what));
        Group("ERKLÄRUNG", "", Tone.Heading);
        Item("1", "Erklärung", "was das Programm tut, wie und warum; Voraussetzungen und Bedienung", Tone.Heading);
        Ui.Blank();
        Group("SUCHE", "", Tone.Writes);
        Item("2", "Suchlauf starten", "CO je Kern, Endprüfung, bei Bedarf Stabilisieren", Tone.Writes);
        Item("3", "Suchlauf fortsetzen", "nach Einfrieren oder Abbruch; Folgeschritte; Lauf übernehmen", Tone.Writes);
        Item("4", "Lauf abschließen", "wenn weitere Absenkungen nur noch Freezes und kaum Takt bringen", Tone.Writes);
        Ui.Blank();
        Group("PRÜFEN UND ANZEIGEN", "", Tone.ReadOnly);
        Item("5", "Stabilitätstest", "prüft die im UEFI eingetragenen Werte unter Last", Tone.ReadOnly);
        Item("6", "Aktive Werte", "CO, Curve Shaper, Taktgrenze lesen und mit dem Ergebnis vergleichen", Tone.ReadOnly);
        Item("7", "Übertragungsblatt", "Werte für das UEFI anzeigen und an einem Ort nach Wahl speichern", Tone.ReadOnly);
        Item("8", "Probelauf", "Lasten ausprobieren, Takt und Temperatur sehen, rund 9 Minuten", Tone.ReadOnly);
        Item("9", "Programme prüfen", "mitgelieferte Programme gegen ihre Prüfsummen prüfen", Tone.ReadOnly);
        Ui.Blank();
        Item("0", "Beenden", "", Tone.None);
        Ui.Line(new Span(" " + Ui.Rule(), Tone.Dim));
        Ui.Line(new Span("  " + LicenseNotice, Tone.Dim));
    }

    internal static void DrawExplanation(int page)
    {
        Ui.Title($"Erklärung {page + 1} von {ExplanationPages.Length}: {Ui.ExplanationTitle(ExplanationPages[page])}");
        foreach (var line in Ui.ExplanationLines(ExplanationPages[page])) Ui.Line(line);
        if (page == 0)
            Ui.Line(new Span("   Farben: ", Tone.Dim), new Span("\u25aa selbst einzustellen", Tone.Setting), new Span("   "), new Span("\u25aa muss installiert sein", Tone.Installed));
        Ui.Keys(page + 1 < ExplanationPages.Length ? ("Eingabetaste", "nächste Seite") : ("Eingabetaste", "zurück zum Menü"), ($"1 bis {ExplanationPages.Length}", "Seite wählen"), ("Esc", "zurück zum Menü"));
    }

    /// <summary>Nächste Seite der Erklärung nach einer Eingabe: eine Seitenzahl springt dorthin, sonst die folgende Seite.</summary>
    public static int NextExplanationPage(int page, string answer) =>
        int.TryParse(answer, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= 1 && n <= ExplanationPages.Length ? n - 1 : page + 1;

    internal static void DrawPlan(SearchPlan plan, string root)
    {
        Ui.Title("Suchlauf starten: Plan");
        foreach (var line in Ui.PlanLines(plan, Path.Combine(root, "runs", "tune-<Datum-Uhrzeit>"))) Ui.Line(line);
        Ui.Keys(("Eingabetaste", "Suchlauf starten"), ("d", "Einzelheiten zum Ablauf"), ("Esc", "zurück zum Menü"));
    }

    /// <summary>
    /// Auswahlmenü ohne Parameter. Jeder Punkt öffnet eine eigene Ansicht auf geleertem Fenster. Was auf die CPU schreibt
    /// oder Last erzeugt, zeigt zuerst seinen Plan und beginnt erst nach der Eingabe von "ja".
    /// </summary>
    private static int MenuCommand(string[] rest)
    {
        var opt = ParseOptions(rest);
        var layout = Layout(opt);
        if (Console.IsInputRedirected) return Fail("Das Menü braucht eine Tastatureingabe. Einzelne Befehle: cotuner help");
        string[] Root(params string[] a) => opt.TryGetValue("root", out var r) ? [.. a, "--root", r] : a;
        var inv = CultureInfo.InvariantCulture;
        bool ConfirmStart(string what, bool preset = false)
        {
            Ui.Keys((preset ? "Eingabetaste" : "ja", what), ("Esc", "zurück zum Menü, nichts starten"));
            if (preset ? IsPresetYes(AskStartPreset()) : Ask("Eingabe") == "ja") return true;
            Ui.Text("Es wurde nichts gestartet.", Tone.Dim);
            return false;
        }
        FitWindow(Ui.Width, Ui.Rows);
        try { Console.Title = "CoTuner " + Version; } catch (Exception ex) when (ex is IOException or PlatformNotSupportedException) { /* Fenstertitel ist nur Zierde */ }
        string? error = null;
        while (true)
        {
            var runs = Path.Combine(layout.Root, "runs");
            // Entwurfsvorgabe: Bei jeder Rückkehr ins Hauptmenü wird das Fenster neu aufgebaut, ohne Verlauf.
            DrawHome(layout);
            if (error is not null) Ui.Line(new Span("  \u2588 ", Tone.Bad), new Span(error, Tone.Bad));
            error = null;
            var choice = Ask("Auswahl", "(Ziffer und Eingabetaste)");
            if (choice is null) continue; // Esc auf der Startseite beendet nichts; beendet wird mit 0
            if (choice == "0") return 0;
            if (choice == "1")
            {
                for (var page = 0; page < ExplanationPages.Length;)
                {
                    DrawExplanation(page);
                    if (Ask("Eingabe") is not { } answer) break;
                    page = NextExplanationPage(page, answer);
                }
                continue;
            }
            if (choice is not ("2" or "3" or "4" or "5" or "6" or "7" or "8" or "9"))
            {
                error = $"\"{choice}\" ist keine gültige Auswahl. Bitte eine Ziffer von 0 bis 9 eingeben.";
                continue;
            }
            // Alles, was ein Menüpunkt ausgibt, wird mitgeschrieben: Das Fenster wird danach geleert, und Meldungen
            // (vor allem Fehler) müssen weitergegeben werden können.
            var (transcriptPath, transcriptNote, stop) = StartTranscript(runs, choice);
            var leftEarly = false;
            try
            {
                switch (choice)
                {
                    case "2":
                    {
                        OpenView("Suchlauf starten", true,
                            "Sucht je Kern den tiefsten stabilen CO-Wert und prüft das Ergebnis 60 Minuten. Besteht die Prüfung nicht,",
                            Cpu.CcdCount == 1 ? "wird mit dem Curve Shaper stabilisiert. Du gibst Umfang und CO-Startwert an. Danach erscheint der Plan."
                                : "wird mit dem Curve Shaper stabilisiert. Du gibst Umfang und CO-Startwert je CCD an. Danach erscheint der Plan.",
                            "Gestartet wird erst, wenn du ihn dort bestätigst. Mit Esc geht es jederzeit zurück zum Menü.");
                        Ui.Section("UMFANG");
                        Ui.Text("[1] alle Schritte: CO-Suche, Endprüfung, bei Bedarf Stabilisieren mit dem Curve Shaper");
                        Ui.Text("[2] nur die CO-Suche");
                        var scope = AskValid("Umfang", "(Eingabetaste = 1, Esc = zurück)", "1", a => a is "1" or "2", "Bitte 1 oder 2 eingeben.");
                        if (scope is null) { leftEarly = true; break; }
                        Ui.Blank();
                        Ui.Section(Cpu.CcdCount == 1 ? "CO-STARTWERT" : "CO-STARTWERT JE CCD");
                        Ui.Text("Erkannter Prozessor: " + CpuLine());
                        Ui.Text("Die Suche beginnt bei diesem Wert und geht von dort tiefer. Ein Wert nahe an der bekannten Grenze spart " +
                                "Zeit; 0 ist immer möglich, dauert aber am längsten. Erlaubt: ganze Zahl von -50 bis 0.");
                        bool Start(string a) => int.TryParse(a, NumberStyles.AllowLeadingSign, inv, out var v) && v is >= SmuSingleCoreWriter.HardFloor and <= 0;
                        var error2 = $"Bitte eine ganze Zahl von {SmuSingleCoreWriter.HardFloor} bis 0 eingeben, zum Beispiel -15.";
                        var startArgs = new List<string>();
                        string? firstStart = null;
                        for (var ccd = 0; ccd < Cpu.CcdCount; ccd++)
                        {
                            var label = Cpu.CcdCount == 1 ? $"Startwert, Kerne 0 bis {Cpu.LastCoreOf(0)}" : $"Startwert CCD{ccd}, Kerne {Cpu.FirstCoreOf(ccd)} bis {Cpu.LastCoreOf(ccd)}";
                            var given = AskValid(label, firstStart is null ? "(Esc = zurück)" : $"(Eingabetaste = {firstStart}, Esc = zurück)", firstStart, Start, error2);
                            if (given is null) { startArgs.Clear(); break; }
                            firstStart ??= given;
                            startArgs.Add($"--start-ccd{ccd}"); startArgs.Add(given);
                        }
                        if (startArgs.Count == 0) { leftEarly = true; break; }
                        Ui.Blank();
                        var rule = AskGainRule(stopIsDefault: false);
                        if (rule is null) { leftEarly = true; break; }
                        Ui.Blank();
                        Ui.Section("VORPRÜFUNG BEI CO 0");
                        Ui.Text("10 Minuten Lastwechsel und Leerlauf mit den Werten, die jetzt aktiv sind, ohne Schreibzugriff. Stürzt der Rechner " +
                                "schon dabei ab, liegt die Ursache nicht am Curve Optimizer, und der Suchlauf beginnt nicht.");
                        Ui.Text("[1] Vorprüfung durchführen");
                        Ui.Text("[2] überspringen");
                        var pre = AskValid("Vorprüfung", "(Eingabetaste = 1, Esc = zurück)", "1", a => a is "1" or "2", "Bitte 1 oder 2 eingeben.");
                        if (pre is null) { leftEarly = true; break; }
                        string[] command = Root(["tune", .. startArgs, "--phasen", scope == "2" ? "co" : "alle", "--taktregel", rule, "--vorpruefung", pre == "1" ? "ja" : "nein"]);
                        var plan = BuildTunePlan(ParseOptions(command[1..]));
                        while (true)
                        {
                            DrawPlan(plan, layout.Root);
                            var answer = AskStartPreset();
                            if (IsPresetYes(answer)) { Main([.. command, "--start", "ja", "--anzeige", "tafel"]); break; }
                            if (answer is "d" or "D")
                            {
                                Ui.Title("Suchlauf starten: Einzelheiten zum Ablauf");
                                Console.Write(plan.Describe());
                                Ui.Keys(("Eingabetaste oder Esc", "zurück zum Plan"));
                                Ask("Eingabe");
                                continue;
                            }
                            if (IsBack(answer)) { leftEarly = true; break; }
                            // Jede andere Eingabe startet nichts; der Plan bleibt stehen.
                        }
                        break;
                    }
                    case "3":
                    {
                        var latestRun = LatestRunDirectory(layout.Root);
                        var situation = latestRun is null ? SearchRun.RunSituation.Unreadable : SearchRun.Inspect(latestRun);
                        if (situation == SearchRun.RunSituation.NeedsTakeover)
                        {
                            OpenView("Suchlauf fortsetzen: Lauf übernehmen", true,
                                "Der jüngste Lauf stammt aus dem früheren Verfahren. Ein neuer Lauf übernimmt sein CO-Ergebnis.");
                            if (SearchRun.PlanTakeover(latestRun!, out var refusal) is not { } taken)
                            {
                                Ui.Text("Übernahme nicht möglich: " + refusal + " Es wurde nichts gestartet.");
                                break;
                            }
                            foreach (var line in Ui.TakeoverLines(taken, latestRun!, CoresPerCcd)) Ui.Line(line);
                            if (ConfirmStart("übernehmen und Endprüfung starten", preset: true)) Main(Root("tune", "--uebernehmen", "letzter", "--start", "ja", "--anzeige", "tafel"));
                            else leftEarly = true;
                            break;
                        }
                        if (situation == SearchRun.RunSituation.Finished && SearchRun.FollowUpPossible(latestRun!))
                        {
                            OpenView("Suchlauf fortsetzen: Folgeschritt", true,
                                "Der jüngste Suchlauf ist abgeschlossen; sein Ergebnis hat die Endprüfung bestanden und bleibt gespeichert.",
                                "Ein Folgeschritt versucht mehr. Scheitert er, bleibt der letzte bestandene Stand das Ergebnis.");
                            Ui.Text("[1] CO tiefer versuchen: Taktbereich Maximum des Curve Shapers anheben und CO aller Kerne schrittweise senken, " +
                                    "je Stufe eine Endprüfung von 60 Minuten, bis eine scheitert");
                            Ui.Text("[2] Taktgrenze anheben: in 25-MHz-Schritten, danach eine Endprüfung von 60 Minuten");
                            var step = AskValid("Folgeschritt", "(Esc = zurück)", null, a => a is "1" or "2", "Bitte 1 oder 2 eingeben.");
                            if (step is null) { leftEarly = true; break; }
                            Ui.Blank();
                            if (ConfirmStart("Folgeschritt starten", preset: true)) Main(Root("tune", "--resume", "letzter", "--folge", step == "1" ? "tiefer" : "takt", "--start", "ja", "--anzeige", "tafel"));
                            else leftEarly = true;
                            break;
                        }
                        OpenView("Suchlauf fortsetzen", true,
                            "Setzt den jüngsten unterbrochenen Suchlauf mit seinem gespeicherten Stand fort, zum Beispiel nach",
                            "einem Einfrieren. Zuerst liest das Programm CO, Taktgrenze und Curve Shaper und setzt nur fort, wenn",
                            "jeder Wert der Ausgangswert oder ein Wert dieses Laufs ist. Ein Test, in dem der Rechner einfror,",
                            "zählt als nicht bestanden.");
                        if (OpenRunNote(layout.Root) is { } open) Ui.Line(new Span("   \u2588 ", Tone.Warn), new Span(open.Length <= Ui.Width - 7 ? open : open[..(Ui.Width - 10)] + "..."));
                        else Ui.Text("Es ist kein unterbrochener Suchlauf vermerkt. Ein Versuch schadet nicht: Ohne offenen Lauf beginnt nichts.", Tone.Dim);
                        Ui.Blank();
                        var resumeRule = AskGainRule(latestRun is not null && SearchRun.StoredStopAtNoGain(latestRun));
                        if (resumeRule is null) { leftEarly = true; break; }
                        Ui.Blank();
                        if (ConfirmStart("Suchlauf fortsetzen", preset: true)) Main(Root("tune", "--resume", "letzter", "--taktregel", resumeRule, "--start", "ja", "--anzeige", "tafel"));
                        else leftEarly = true;
                        break;
                    }
                    case "4":
                    {
                        OpenView("Lauf abschließen", true,
                            "Beendet die Suche nach tieferen CO-Werten im jüngsten unterbrochenen Suchlauf. Übernommen wird der beste",
                            "Stand, der als Ganzes einen Test bestanden hat. Danach läuft die Endprüfung mit Stabilisieren",
                            "wie im normalen Ablauf. Sinnvoll, wenn weitere Absenkungen nur noch Freezes und kaum Takt bringen.",
                            "Werte, die noch nicht fertig geprüft sind, werden verworfen. Das lässt sich nicht rückgängig machen.");
                        var early = LatestRunDirectory(layout.Root) is { } latest ? SearchRun.EarlyFinishPreview(latest) : null;
                        if (early is null)
                        {
                            Ui.Text(OpenRunNote(layout.Root) is null
                                ? "Es gibt keinen unterbrochenen Suchlauf, der sich abschließen lässt. Es wurde nichts gestartet."
                                : "Im jüngsten Suchlauf ist die CO-Suche nicht mehr offen (sie ist beendet, angehalten oder hat noch nicht begonnen). Zum Weiterführen dient Menüpunkt 3. Es wurde nichts gestartet.");
                            break;
                        }
                        foreach (var line in Ui.EarlyFinishLines(early.Value.Keep, early.Value.Validated, early.Value.Current, early.Value.Trials, early.Value.Crashes, CoresPerCcd)) Ui.Line(line);
                        Ui.Blank();
                        if (ConfirmStart("diese Werte übernehmen und abschließen")) Main(Root("tune", "--resume", "letzter", "--abschliessen", "ja", "--start", "ja", "--anzeige", "tafel"));
                        else leftEarly = true;
                        break;
                    }
                    case "5":
                    {
                        OpenView("Stabilitätstest", false,
                            StabilityIntro);
                        var minutes = AskValid("Dauer in Minuten, 20 bis 1440", "(Eingabetaste = 120, Esc = zurück)", "120",
                            a => int.TryParse(a, NumberStyles.None, inv, out var v) && v is >= 20 and <= 1440, "Bitte eine ganze Zahl von 20 bis 1440 eingeben.");
                        if (minutes is null) { leftEarly = true; break; }
                        Ui.Blank();
                        if (Main(Root("stability-test", "--minutes", minutes, "--anzeige", "tafel")) != 0) break;
                        if (ConfirmStart("Stabilitätstest starten")) { Ui.Blank(); Main(Root("stability-test", "--minutes", minutes, "--start", "ja", "--anzeige", "tafel")); }
                        break;
                    }
                    case "6":
                        OpenView("Aktive Werte", false, ActiveIntro);
                        Main(Root("show", "--start", "ja"));
                        break;
                    case "7":
                    {
                        Ui.Title("Übertragungsblatt");
                        if (LatestSheet(runs) is not { } sheet)
                        {
                            Ui.Blank();
                            Ui.Line(new Span("   \u2588 ", Tone.Warn), new Span("Es gibt noch kein Übertragungsblatt.", Tone.Warn));
                            Ui.Text("Es entsteht, sobald ein Suchlauf seine Endprüfung bestanden hat." + (LatestRunDirectory(layout.Root) is null ? " Einen Suchlauf startet Menüpunkt 2." : " Einen offenen Lauf setzt Menüpunkt 3 fort."));
                            break;
                        }
                        foreach (var line in Ui.SheetLines(sheet.Result, sheet.BoostStartMHz, Path.GetFileName(sheet.RunDir), CoresPerCcd)) Ui.Line(line);
                        Ui.Keys(("s", "speichern unter ..."), ("Eingabetaste oder Esc", "zurück zum Menü"));
                        leftEarly = true; // die Ansicht hat ihre eigene Tastenzeile
                        while (Ask("Eingabe") is { } key && key.Equals("s", StringComparison.OrdinalIgnoreCase)) SaveSheetAs(sheet);
                        break;
                    }
                    case "8":
                        OpenView("Probelauf", false,
                            BurstIntro);
                        if (Main(Root("burst-check", "--anzeige", "tafel")) != 0) break;
                        if (ConfirmStart("Probelauf starten")) { Ui.Blank(); Main(Root("burst-check", "--start", "ja", "--anzeige", "tafel")); }
                        break;
                    case "9":
                        OpenView("Programme prüfen", false, ToolsIntro);
                        Main(Root("tools"));
                        break;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Das Menü bleibt bei jedem Fehler offen, damit die Meldung lesbar bleibt.
                Ui.Line(new Span("  \u2588 Fehler: ", Tone.Bad), new Span(ex.GetType().Name + ": " + ex.Message));
            }
            finally
            {
                stop();
            }
            if (leftEarly) continue;
            // Erst wenn der Lauf ganz beendet ist und alle Werte zurückgestellt sind: Der Dialog kann dann nichts mehr aufhalten.
            if (SheetToOffer)
            {
                SheetToOffer = false;
                Ui.Blank();
                if (LatestSheet(runs) is { } finished) SaveSheetAs(finished);
            }
            Ui.Blank();
            if (transcriptPath is not null) Ui.Pair("Gespeichert in", transcriptPath);
            else Ui.Line(new Span("   \u2588 ACHTUNG  ", Tone.Bad), new Span("Diese Ausgabe konnte nicht gespeichert werden (" + transcriptNote + "). Bitte vor dem Weitergehen kopieren."));
            Ui.Keys(("Eingabetaste oder Esc", "zurück zum Menü (das Fenster wird dann geleert)"));
            Ask("Eingabe");
        }
    }

    /// <summary>Rechnet die Kernzuordnung eines vorhandenen Laufordners aus seinen Sensordateien nach. Liest nur Dateien.</summary>
    private static int MappingRecheckCommand(Dictionary<string, string> opt)
    {
        var dir = opt.GetValueOrDefault("dir") ?? throw new ArgumentException("Bitte --dir <Laufordner> angeben.");
        var plan = ReadPlan(dir);
        Console.WriteLine($"Zuordnung nachgerechnet aus den Sensordateien in {Path.GetFullPath(dir)} (nur gelesen):");
        var verdicts = CoreMappingCheck.Recheck(dir, plan.Cores);
        foreach (var v in verdicts) Console.WriteLine("  " + v.Text);
        return verdicts.All(v => v.Confirmed) ? 0 : 3;
    }

    private const string ActiveIntro = "Liest CO, Curve Shaper und Taktgrenze, wie sie jetzt wirken, und vergleicht sie mit dem letzten Ergebnis.";
    private const string StabilityIntro = "Prüft unter Last die Werte, die du ins UEFI eingetragen hast. Das Programm setzt dabei selbst nichts.";
    private const string BurstIntro = "Probiert die Lasten und die Taktmessung aus, rund 9 Minuten. Geeignet, um vor dem ersten Suchlauf zu sehen, ob Kühlung und Messung mitspielen.";
    private const string ToolsIntro = "Vergleicht die mitgelieferten Hilfsprogramme Datei für Datei mit ihren Prüfsummen. Gestartet wird nichts.";

    /// <summary>Frei gewählte Werte für die Vorschau; keine Messergebnisse.</summary>
    private static readonly int[] DemoCo = [-24, -25, -22, -25, -25, -21, -24, -25, -24, -24, -24, -24, -20, -24, -24, -24];
    private static TuneResult DemoResult => new(new DateTime(2000, 1, 12, 9, 30, 0, DateTimeKind.Utc), Version, DemoCo, [.. DemoCo.Select(v => v + 2)], [0, 0, 0, 0, 2], 5750);
    private const string DemoRun = "tune-20000110-000000";

    /// <summary>
    /// Zeigt die Ansichten mit künstlichen, frei gewählten Werten, um die Darstellung zu beurteilen. Startet nichts, liest
    /// nichts von der CPU und schreibt nichts. Die Werte sind keine Messwerte; jede Ansicht sagt das im Titel.
    /// </summary>
    private static int UiDemoCommand(Dictionary<string, string> opt)
    {
        // Die Vorschau zeigt künstliche Werte eines Prozessors mit 2 CCDs zu je 8 Kernen, gleich auf welchem Rechner sie läuft.
        UseCpu(CpuLayout.Default);
        var inv = CultureInfo.InvariantCulture;
        var which = opt.GetValueOrDefault("ansicht", "start");
        var plan = SearchPlan.ForDescent(-18, -18, SmuSingleCoreWriter.HardFloor) with
        {
            Minutes = 12, FinalMinutes = 60, Step = 2, MinGainMHz = 5, MeasureScatter = true, TemperatureLimitC = 95, LoadStyle = LoadStyle.Mixed, PlatformPhases = true,
        };
        switch (which)
        {
            case "start": DrawHome(Layout(opt)); ColorConsole.Write("  Auswahl (Ziffer und Eingabetaste): ", Tone.Strong); break;
            case "erklaerung": DrawExplanation(int.Parse(opt.GetValueOrDefault("seite", "1"), inv) - 1); break;
            case "plan": DrawPlan(plan, Layout(opt).Root); break;
            case "uebernahme":
            {
                int[] end = [-24, -24, -22, -24, -24, -21, -24, -24, -23, -23, -23, -29, -20, -23, -23, -23];
                int[] start = [.. end.Select((v, c) => c == 11 ? -25 : v)];
                var taken = new TakeoverPlan("tune-20000109-200000", end, start, 2, 2, 0,
                [
                    "Maximum +2: Die Endprüfung der CO-Suche ist dort 2 mal abgestürzt (Test 61 und 62), ohne Anhebung.",
                    "Kern 11: in Test 70 und 84 im Leerlauf eingefroren, als nur er geweckt war (CO -26). Startwert deshalb -25 statt -29.",
                ]);
                Ui.Title("Suchlauf fortsetzen: Lauf übernehmen (Vorschau mit künstlichen Werten)");
                Ui.Text("Der jüngste Lauf stammt aus dem früheren Verfahren. Ein neuer Lauf übernimmt sein CO-Ergebnis.");
                Ui.Blank();
                foreach (var line in Ui.TakeoverLines(taken, Path.Combine("C:", "Tools", "CoTuner-" + Version, "runs", taken.Source).Replace('/', '\\'), CoresPerCcd)) Ui.Line(line);
                Ui.Keys(("Eingabetaste", "übernehmen und Endprüfung starten"), ("Esc", "zurück zum Menü, nichts starten"));
                ColorConsole.Write("  Eingabe [ja]: ", Tone.Strong);
                break;
            }
            case "test":
            case "fehler":
            {
                var fail = which == "fehler";
                var now = new DateTime(2000, 1, 10, 3, 12, 0, DateTimeKind.Utc);
                var clock = now;
                var view = new LiveRunView("Suchlauf (Vorschau mit künstlichen Werten)", CoresPerCcd, 95, Path.Combine("runs", "menue-ausgaben", "20000110-000000-suchlauf.txt"),
                    () => "", () => clock, draw: null);
                int[] confirmed = [-24, -24, -22, -24, -24, -21, -24, -24, -23, -23, -23, -23, -20, -23, -23, -23];
                var state = new TunerState { Validated = confirmed, Round = 7, TrialsRun = 40 };
                for (var c = 0; c < 16; c++) state.Cores.Add(new CoreState { Core = c, Current = confirmed[c], Status = c is 2 or 5 or 12 ? CoreStatus.Converged : CoreStatus.Active });
                view.CoState(state);
                // Stimmiger Verlauf: 42 Minuten Vorlauf, dann 41 Tests zu 12 Minuten, davon einer (Test 38) nicht bestanden.
                view.Stage("Schritt 1: CO-Suche je Kern");
                for (var n = 1; n <= 41; n++)
                {
                    clock = now.AddMinutes(42 + 12 * n);
                    var done = new TrialSpec { Id = n, Kind = TrialKind.Combo, Vector = confirmed, Minutes = 12 };
                    view.TestStarted(done, "Rundentest aller Kerne mit den neuen Werten", 720);
                    if (n == 38)
                    {
                        view.TestFinished(done, new Observation(OutcomeKind.ComputeError, 9.1) { Part = "Lastwechsel", SuspectCores = [5], LoadKind = "schwere Last" });
                        view.Message("Kern 5: -22 nicht bestanden, zurück auf -21", Tone.Warn);
                        view.Message("Kern 5 ist fertig: tiefster bestandener Wert liegt direkt über dem ersten Fehler", Tone.Strong);
                    }
                    else view.TestFinished(done, new Observation(OutcomeKind.Pass, 12) { PerformanceMHz = 4931 });
                }
                state.TrialsRun = 41;
                view.CoState(state);
                int[] vector = [.. confirmed.Select((v, c) => c is 2 or 5 or 12 ? v : v - 1)];
                // Davor liefen die Vortests: Kern 0 bis 3 haben ihren neuen Wert einzeln bestanden.
                foreach (var pre in new[] { 0, 1, 3 })
                {
                    var preTest = new TrialSpec { Id = 41, Kind = TrialKind.PreTest, Core = pre, Candidate = vector[pre], Minutes = 2, Vector = [.. confirmed.Select((v, c) => c == pre ? vector[pre] : v)] };
                    view.TestStarted(preTest, $"Vortest, nur Kern {pre} auf {vector[pre]}", 104);
                    view.TestFinished(preTest, new Observation(OutcomeKind.Pass, 1.7));
                }
                var trial = new TrialSpec { Id = 42, Kind = TrialKind.Combo, Vector = vector, Minutes = 12 };
                view.TestStarted(trial, "Rundentest aller Kerne mit den neuen Werten", 720);
                view.Part("Lastwechsel"); view.Loaded([6, 7]);
                clock = clock.AddSeconds(432);
                var busy = new[] { 6, 7 };
                view.Sample(new SensorSample(clock, 78.4, new SortedDictionary<int, double> { [0] = 76.9, [1] = 71.2 }, 142,
                    new SortedDictionary<int, double>(Enumerable.Range(0, 16).ToDictionary(c => c, c => busy.Contains(c) ? 5150.0 : 3600.0)),
                    new SortedDictionary<int, double>(Enumerable.Range(0, 16).ToDictionary(c => c, c => busy.Contains(c) ? 5140.0 + c : 310.0 + 7 * c)),
                    new SortedDictionary<int, double>(Enumerable.Range(0, 16).ToDictionary(c => c, c => busy.Contains(c) ? 100.0 : 2.0 + c % 3)),
                    new SortedDictionary<int, double>()));
                if (fail)
                {
                    view.TestFinished(trial, new Observation(OutcomeKind.ComputeError, 7.2, Detail: "Testteil Lastwechsel") { Part = "Lastwechsel", SuspectCores = [6], LoadKind = "schwere Last" });
                    view.Message("Kern 6: -25 nicht bestanden, zurück auf -24", Tone.Warn);
                    view.Message("Kern 6 ist fertig: tiefster bestandener Wert liegt direkt über dem ersten Fehler", Tone.Strong);
                    state.Cores[6].Status = CoreStatus.Converged;
                    state.TrialsRun = 42;
                    view.CoState(state);
                    int[] next = [.. vector.Select((v, c) => c == 6 ? confirmed[c] : v)];
                    clock = clock.AddSeconds(20);
                    view.TestStarted(new TrialSpec { Id = 43, Kind = TrialKind.Combo, Vector = next, Minutes = 12 }, "Rundentest aller Kerne mit den neuen Werten", 720);
                    view.Part("Volllast"); view.Loaded([.. Enumerable.Range(0, 16)]);
                }
                view.Redraw(force: true);
                view.Close();
                break;
            }
            case "endpruefung":
            {
                // Endprüfung, in der ein anderer Curve-Shaper-Wert geprüft wird als der bestätigte.
                var clock = new DateTime(2000, 1, 10, 3, 12, 0, DateTimeKind.Utc);
                var view = new LiveRunView("Suchlauf (Vorschau mit künstlichen Werten)", CoresPerCcd, 95, Path.Combine("runs", "menue-ausgaben", "20000110-000000-suchlauf.txt"),
                    () => "", () => clock, draw: null);
                int[] co = [-24, -24, -22, -24, -24, -21, -24, -24, -23, -23, -23, -25, -20, -23, -23, -23];
                var search = new TunerState { Validated = co, Round = 7, TrialsRun = 60, Phase = Phase.Done };
                for (var c = 0; c < 16; c++) search.Cores.Add(new CoreState { Core = c, Current = co[c], Status = CoreStatus.Converged });
                view.CoState(search);
                view.Stage("Schritt 2 und 3: Endprüfung, bei Bedarf Stabilisieren");
                view.PlatformState(new PlatformState { Co = co, Shaper = [0, 0, 0, 0, 2], BoostLimitMHz = 5750 });
                var passed = new TrialSpec { Id = 61, Kind = TrialKind.FinalValidation, Vector = co, Minutes = 60 };
                view.TestStarted(passed, "Endprüfung", 3600);
                clock = clock.AddMinutes(61);
                view.TestFinished(passed, new Observation(OutcomeKind.Pass, 60) { PerformanceMHz = 4931 });
                view.Message("Endprüfung bestanden; als Nächstes wird Maximum mit +1 geprüft", Tone.Strong);
                view.PlatformState(new PlatformState { Co = co, Shaper = [0, 0, 0, 0, 2], BoostLimitMHz = 5750,
                    InFlight = new PlatformTrial { Id = 62, Kind = PlatformTrialKind.Trim, Co = co, Shaper = [0, 0, 0, 0, 1], BoostLimitMHz = 5750 } });
                view.TestStarted(new TrialSpec { Id = 62, Kind = TrialKind.FinalValidation, Vector = co, Minutes = 60 }, "Endprüfung", 3600);
                view.Part("Lastwechsel"); view.Loaded([1, 9]);
                clock = clock.AddSeconds(338);
                var busy = new[] { 1, 9 };
                view.Sample(new SensorSample(clock, 55.8, new SortedDictionary<int, double> { [0] = 54.9, [1] = 52.2 }, 71,
                    new SortedDictionary<int, double>(Enumerable.Range(0, 16).ToDictionary(c => c, c => busy.Contains(c) ? 5150.0 : 3600.0)),
                    new SortedDictionary<int, double>(Enumerable.Range(0, 16).ToDictionary(c => c, c => busy.Contains(c) ? 2772.0 + c : 4.0 + 7 * c)),
                    new SortedDictionary<int, double>(Enumerable.Range(0, 16).ToDictionary(c => c, c => busy.Contains(c) ? 100.0 : 0.0)),
                    new SortedDictionary<int, double>()));
                view.Redraw(force: true);
                view.Close();
                break;
            }
            case "stabilitaet":
            {
                var now = new DateTime(2000, 1, 10, 3, 12, 0, DateTimeKind.Utc);
                var clock = now;
                var view = new LiveRunView("Stabilitätstest (Vorschau, künstliche Werte)", CoresPerCcd, 95, Path.Combine("runs", "menue-ausgaben", "20000110-000000-stabilitaetstest.txt"),
                    () => "", () => clock, draw: null, readOnly: true);
                int[] active = [-24, -25, -22, -25, -25, -21, -24, -25, -24, -24, -24, -24, -20, -24, -24, -24];
                for (var n = 1; n <= 4; n++)
                {
                    clock = now.AddSeconds(n * 400);
                    var done = new TrialSpec { Id = n, Vector = active };
                    view.TestStarted(done, n % 2 == 1 ? "Testteil Volllast" : "Testteil Lastwechsel", 400);
                    view.TestFinished(done, new Observation(OutcomeKind.Pass, 6.7));
                }
                view.Stage("Stabilitätstest, Zyklus 2 von 6");
                view.TestStarted(new TrialSpec { Id = 5, Vector = active }, "Testteil Lastwechsel", 480);
                view.Part("Lastwechsel");
                clock = clock.AddSeconds(150);
                view.Sample(new SensorSample(clock, 83.6, new SortedDictionary<int, double>(), 171,
                    new SortedDictionary<int, double>(),
                    new SortedDictionary<int, double>(Enumerable.Range(0, 16).ToDictionary(c => c, c => c < 8 ? 4990.0 + 3 * c : 330.0 + 5 * c)),
                    new SortedDictionary<int, double>(Enumerable.Range(0, 16).ToDictionary(c => c, c => c < 8 ? 100.0 : 1.0 + c % 4)),
                    new SortedDictionary<int, double>()));
                view.Redraw(force: true);
                view.Close();
                break;
            }
            case "ergebnis":
            case "ergebnis-fehler":
            {
                var ok = which == "ergebnis";
                Ui.Title("Ergebnis des Suchlaufs (Vorschau mit künstlichen Werten)");
                Ui.Blank();
                int[] co = [-24, -25, -22, -25, -25, -21, -24, -25, -24, -24, -24, -24, -20, -24, -24, -24];
                var result = ok ? DemoResult : null;
                string[] last =
                [
                    "Test 57: Rundentest aller Kerne mit den neuen Werten",
                    "Ergebnis:     NICHT BESTANDEN: ThermalAbort (Temperaturgrenze 95 °C erreicht)",
                    "Der Lauf ist ohne Stabilitätsergebnis unterbrochen. Fortsetzen wiederholt diesen Test.",
                    "CO-Werte am Ende (gelesen):    0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0",
                    "Alle Kerne stehen auf 0.",
                ];
                FailureRecord Demo(int trial, int? core, string consequence) =>
                    new("CO-Suche", trial, "Rundentest", core is null ? OutcomeKind.SystemCrash : OutcomeKind.ComputeError, co, null, null, core is { } k ? [k] : null, null, consequence);
                FailureRecord[] demoFailures = [Demo(38, 5, "Kern 5 zurück auf -21, fertig"), Demo(44, null, "Auslöser gesucht"), Demo(51, 12, "Kern 12 zurück auf -20, fertig")];
                foreach (var line in Ui.ResultLines(ok, result, CoresPerCcd, 3, true, true, Path.Combine("runs", "tune-20000110-000000"),
                             Path.Combine("runs", "menue-ausgaben", "20000110-000000-suchlauf.txt"), last, 5750, ok ? null : co, demoFailures)) Ui.Line(line);
                Ui.Keys(("Eingabetaste oder Esc", "zurück zum Menü (das Fenster wird dann geleert)"));
                break;
            }
            case "blatt":
                Ui.Title("Übertragungsblatt (Vorschau mit künstlichen Werten)");
                foreach (var line in Ui.SheetLines(DemoResult, 5750, DemoRun, CoresPerCcd)) Ui.Line(line);
                Ui.Keys(("s", "speichern unter ..."), ("Eingabetaste oder Esc", "zurück zum Menü"));
                ColorConsole.Write("  Eingabe: ", Tone.Strong);
                break;
            case "blatt-datei":
                Console.Write(TransferSheet.Render(DemoResult, 5750, CoresPerCcd));
                break;
            case "werte":
            case "werte-abweichung":
            {
                int[] active = [.. DemoResult.Co];
                if (which == "werte-abweichung") { active[4] = -20; active[12] = 0; }
                Ui.Title("Aktive Werte (Vorschau mit künstlichen Werten)");
                Ui.Text(ActiveIntro);
                Ui.Blank();
                foreach (var line in Ui.ActiveLines(new ActiveValues(active, 5750, which == "werte" ? [0, 0, 0, 0, 2] : [0, 0, 0, 0, 0], null), DemoResult, DemoRun, CoresPerCcd)) Ui.Line(line);
                Ui.Keys(("Eingabetaste oder Esc", "zurück zum Menü (das Fenster wird dann geleert)"));
                break;
            }
            case "stabilitaet-plan":
                Ui.Title("Stabilitätstest");
                Ui.Text(StabilityIntro);
                Ui.Blank();
                foreach (var line in Ui.StabilityPlanLines(120, StabilityTest.DefaultCycleSeconds, 95, null)) Ui.Line(line);
                Ui.Keys(("ja", "Stabilitätstest starten"), ("Esc", "zurück zum Menü, nichts starten"));
                break;
            case "probelauf-plan":
                Ui.Title("Probelauf");
                Ui.Text(BurstIntro);
                Ui.Blank();
                foreach (var line in Ui.BurstPlanLines(LoadChangeProfile.StagesForAllCores(240), LoadChangeProfile.StagesForCore(0, 120), 0, 95)) Ui.Line(line);
                Ui.Keys(("ja", "Probelauf starten"), ("Esc", "zurück zum Menü, nichts starten"));
                break;
            case "probelauf":
            {
                Ui.Title("Ergebnis des Probelaufs (Vorschau mit künstlichen Werten)");
                Ui.Blank();
                double?[] Clocks(double ccd0, double ccd1) => [.. Enumerable.Range(0, 16).Select(c => (double?)((c < 8 ? ccd0 : ccd1) + c * 7 % 5 * 6))];
                var burst = new BurstResult(true, [("Lastwechsel, alle Kerne", true), ("Lastwechsel um Kern 0", true), ("Leerlauf", true)],
                    Clocks(5000, 5100), Clocks(5200, 5500), 81.3, 95, true, Path.Combine("runs", "burst-check-20000110-000000"));
                foreach (var line in Ui.BurstResultLines(burst, CoresPerCcd, Path.Combine("runs", "menue-ausgaben", "20000110-000000-probelauf.txt"))) Ui.Line(line);
                Ui.Keys(("Eingabetaste oder Esc", "zurück zum Menü (das Fenster wird dann geleert)"));
                break;
            }
            case "programme":
                Ui.Title("Programme prüfen");
                Ui.Text(ToolsIntro);
                Ui.Blank();
                Tools(opt);
                Ui.Keys(("Eingabetaste oder Esc", "zurück zum Menü (das Fenster wird dann geleert)"));
                break;
            default: return Fail("--ansicht erwartet start, erklaerung, plan, uebernahme, test, fehler, endpruefung, ergebnis, ergebnis-fehler, stabilitaet, stabilitaet-plan, werte, werte-abweichung, blatt, blatt-datei, probelauf-plan, probelauf oder programme.");
        }
        Console.Out.Flush();
        return 0;
    }
}
