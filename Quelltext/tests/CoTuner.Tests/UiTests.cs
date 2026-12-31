using CoTuner.Cli;
using CoTuner.Core;
using CoTuner.Preflight;
using Xunit;

namespace CoTuner.Tests;

/// <summary>Ansichten des Menüs und Anzeige des Suchlaufs: Inhalt, Breite und feste Farbvergabe. Alle Werte sind frei gewählt.</summary>
public class UiTests
{
    private static string Text(IEnumerable<Span[]> lines) => string.Join("\n", lines.Select(l => string.Concat(l.Select(s => s.Text))));

    private static void FitsWindow(IEnumerable<Span[]> lines, int rows)
    {
        var all = lines.ToList();
        Assert.True(all.Count <= rows, $"{all.Count} Zeilen passen nicht in {rows}");
        Assert.All(all, l => Assert.True(string.Concat(l.Select(s => s.Text)).Length <= Ui.Width - 1, string.Concat(l.Select(s => s.Text))));
    }

    private static SearchPlan Plan(bool platform) => SearchPlan.ForDescent(-18, -15, SmuSingleCoreWriter.HardFloor) with
    {
        Minutes = 12, FinalMinutes = 60, Step = 1, MeasureScatter = true, LoadStyle = LoadStyle.Mixed, PlatformPhases = platform,
    };

    [Fact]
    public void Planuebersicht_nennt_Eingaben_Abschnitte_Dauer_Schreibzugriffe_und_Risiko_und_passt_ins_Fenster()
    {
        var lines = Ui.PlanLines(Plan(true), "runs/tune-x").ToList();
        FitsWindow(lines, Ui.Rows - 5); // Titel (2), Tastenzeile (2), Eingabe (1)
        var text = Text(lines);
        foreach (var expected in new[] { "CCD0  -18", "CCD1  -15", "Kernzuordnung", "Messstreuung", "CO-Suche", "Endprüfung", "Stabilisieren", "Danach wählbar",
                     "Je Test 12 min.", "WAS GESCHRIEBEN WIRD", "Offene Arbeit vorher speichern.", "Menüpunkt 3", "Strg+C" })
            Assert.Contains(expected, text);
        // Keine Dauerschätzung mehr, weder in der Planübersicht noch im ausführlichen Plantext: sie beruhte auf Beispielannahmen.
        foreach (var gone in new[] { "Schätzung", "Gesamt  ", "Annahme", " h ", "rund 49 min", "Dauer (" }) Assert.DoesNotContain(gone, text);
        foreach (var gone in new[] { "insgesamt rund", "Stunden", "Zeitbedarf", "Beispielannahmen" }) Assert.DoesNotContain(gone, Plan(true).Describe());
        Assert.Contains("rund 49 Minuten", Plan(true).Describe()); // gemessen: rund 61 s je Schritt, 48 Schritte
        // Schreibende Abschnitte tragen die Bedeutung "schreibt", lesende "liest nur": fest vergeben, nicht aus dem Text erraten.
        Assert.Contains(lines, l => l.Any(s => s.Text.Contains("Vorprüfung")) && l.Any(s => s.Tone == Tone.ReadOnly) && !l.Any(s => s.Tone == Tone.Writes));
        Assert.Contains(lines, l => l.Any(s => s.Text.StartsWith("CO-Suche")) && l.Any(s => s.Tone == Tone.Writes));
        var coOnly = Text(Ui.PlanLines(Plan(false), "runs/tune-x"));
        Assert.DoesNotContain("Stabilisieren", coOnly);
        Assert.Contains("Curve Shaper und Taktgrenze bleiben unberührt.", coOnly);
    }

    [Fact]
    public void Uebernahme_zeigt_je_CCD_eine_Tabelle_hebt_abweichende_Startwerte_hervor_und_bricht_nirgends_um()
    {
        int[] end = [-31, -31, -31, -30, -32, -32, -32, -28, -31, -27, -30, -38, -25, -27, -25, -32];
        int[] start = [.. end.Select((v, c) => c == 11 ? -32 : v)];
        var plan = new TakeoverPlan("tune-20000109-200000", end, start, 4, 2, 0,
        [
            "Maximum +2: Die Endprüfung der CO-Suche ist dort 4 mal abgestürzt (Test 78, 79, 80 und 81), ohne Anhebung.",
            "Kern 11: in Test 88 und 103 im Leerlauf eingefroren, als nur er geweckt war (CO -33). Startwert deshalb -32 statt -38.",
        ]);
        var lines = Ui.TakeoverLines(plan, @"C:\Tools\CoTuner-0.31.1\runs\tune-20000109-200000", 8).ToList();
        FitsWindow(lines, Ui.Rows - 7); // Titel (2), Einleitung und Leerzeile (2), Tastenzeile (2), Eingabe (1)
        // Je CCD ein Kopf mit acht Kernnummern und darunter genau zwei Wertezeilen; nie 16 Werte in einer Zeile.
        var heads = lines.Where(l => l.Length > 0 && l[0].Text.StartsWith(" CCD", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, heads.Count);
        Assert.All(heads, h => Assert.Equal(8, h.Length - 2));
        var startRows = lines.Where(l => l.Length > 1 && l[1].Text.StartsWith("Startwert", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, startRows.Count);
        // Nur Kern 11 weicht ab und ist als einziger Startwert hervorgehoben.
        var warn = startRows.SelectMany(r => r.Skip(2)).Where(s => s.Tone == Tone.Warn).ToList();
        Assert.Equal("-32", Assert.Single(warn).Text.Trim());
        var text = Text(lines);
        Assert.Contains("CURVE SHAPER BEIM START", text);
        Assert.Contains("Maximum +2", text);
        // Jeder Grund steht einmal; zwischen den Blöcken stehen Leerzeilen.
        Assert.Single(lines, l => l.Any(s => s.Text.Contains("Kern 11:")));
        Assert.True(lines.Count(l => l.Length == 0) >= 5);
    }

    [Fact]
    public void Erklaerungsseiten_passen_ins_Fenster_und_faerben_nur_nach_Gliederung()
    {
        foreach (var page in Program.ExplanationPages)
            FitsWindow(Ui.ExplanationLines(page), Ui.Rows - 6);
        var first = Ui.ExplanationLines(Program.ExplanationPages[0]).ToList();
        Assert.Contains(first, l => l.Length == 1 && l[0].Tone == Tone.Setting && l[0].Text.Contains("EINSTELLUNGEN"));
        Assert.Contains(first, l => l.Length == 1 && l[0].Tone == Tone.Installed && l[0].Text.Contains("INSTALLIERT"));
        // Fehler aus 0.21.0: Die Zeile "Abbruch: ..." wurde wegen ihres ersten Worts teilweise gelb. Jetzt nur das Stichwort als Überschrift.
        var third = Program.ExplanationPages.SelectMany(Ui.ExplanationLines).ToList();
        // Jede Seite hat einen Titel; eine Seitenzahl springt, die Eingabetaste blättert weiter, nach der letzten Seite ist Schluss.
        Assert.All(Program.ExplanationPages, p => Assert.InRange(Ui.ExplanationTitle(p).Length, 5, 60));
        Assert.Equal(1, Program.NextExplanationPage(0, ""));
        Assert.Equal(4, Program.NextExplanationPage(0, "5"));
        Assert.Equal(3, Program.NextExplanationPage(2, "99"));
        Assert.Equal(Program.ExplanationPages.Length, Program.NextExplanationPage(Program.ExplanationPages.Length - 1, ""));
        // Die Texte nennen jedes Thema des Suchverfahrens, die gültigen Menünummern und keine Dauer des ganzen Laufs.
        var all = string.Join(" ", string.Join("\n", Program.ExplanationPages).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        foreach (var topic in new[] { "Curve Optimizer", "Curve Shaper", "Taktgrenze", "Kernzuordnung", "Vortest", "Taktregel", "Endprüfung", "Stabilisieren", "FOLGESCHRITTE", "Vorprüfung", "UEFI", "STAND JE KERN",
                     "dritte solche Absturz in Folge", "4 Lauf abschließen", "7 Übertragungsblatt", "9 Programme", "Menüpunkt 5", "beweist keine dauerhafte Stabilität" })
            Assert.Contains(topic, all);
        foreach (var gone in new[] { "Stunden", "geschätzt", "Ryzen Master", "HWiNFO", "RCOAT" }) Assert.DoesNotContain(gone, all);
        var abort = third.Single(l => l.Any(s => s.Text.Contains("Abbruch:")));
        Assert.Equal(Tone.Heading, abort[0].Tone);
        Assert.All(abort.Skip(1), s => Assert.Equal(Tone.None, s.Tone));
        Assert.Equal(Tone.None, LineTone.Classify("Abbruch:   Strg+C beendet den laufenden Test; alle Werte werden zurückgestellt."));
        // Die Palette kommt ohne Blau und Magenta aus.
        foreach (Tone tone in Enum.GetValues<Tone>())
            Assert.DoesNotContain(ColorConsole.ColorOf(tone), new ConsoleColor?[] { ConsoleColor.Blue, ConsoleColor.Magenta, ConsoleColor.DarkBlue, ConsoleColor.DarkMagenta });
    }

    [Fact]
    public void Anzeige_des_Suchlaufs_zeigt_Kopf_Kerntabelle_und_hebt_Fehler_und_Entscheidungen_hervor()
    {
        var clock = new DateTime(2000, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        var drawn = 0;
        var view = new LiveRunView("Suchlauf", 8, 95, "runs/menue-ausgaben/x.txt", () => "letzte Zeile", () => clock, _ => drawn++);
        Assert.Contains("gerade keiner", Text(view.Render()));
        Assert.Contains("letzte Zeile", Text(view.Render()));
        int[] confirmed = [.. Enumerable.Repeat(-20, 16)];
        var state = new TunerState { Validated = confirmed };
        for (var c = 0; c < 16; c++) state.Cores.Add(new CoreState { Core = c, Status = c == 3 ? CoreStatus.Converged : CoreStatus.Active });
        view.CoState(state);
        view.Stage("Phase 1: Curve Optimizer je Kern");
        int[] vector = [.. confirmed.Select((v, c) => c == 3 ? v : v - 1)];
        var trial = new TrialSpec { Id = 7, Kind = TrialKind.Combo, Vector = vector, Minutes = 12 };
        view.TestStarted(trial, "Rundentest aller Kerne mit den neuen Werten", 720);
        view.Part("Lastwechsel");
        clock = clock.AddSeconds(180);
        view.Sample(new SensorSample(clock, 91.5, new SortedDictionary<int, double>(), 180, new SortedDictionary<int, double>(),
            new SortedDictionary<int, double> { [0] = 5001 }, new SortedDictionary<int, double> { [0] = 100 }, new SortedDictionary<int, double>()));
        var lines = view.Render();
        FitsWindow(lines, Ui.Rows - 3);
        var text = Text(lines);
        foreach (var expected in new[] { "Phase 1: Curve Optimizer je Kern", "Rundentest aller Kerne", "Teil: Lastwechsel", "03:00 min von 12:00 min", "Rest rund 09:00 min",
                     "91,5 \u00b0C", "Grenze 95", "CCD0", "CCD1", "CO bestätigt", "CO im Test", "fertig", "5001", "[Strg+C]", "x.txt" })
            Assert.Contains(expected, text);
        // 91,5 °C liegt weniger als 8 Grad unter der Grenze: Achtung, aber kein Fehler.
        Assert.Contains(lines, l => l.Any(s => s.Text == "91,5 \u00b0C" && s.Tone == Tone.Warn));
        // Ein nicht bestandener Test steht rot im Kopf und in der Liste, mit Testteil und Kern.
        view.TestFinished(trial, new Observation(OutcomeKind.ComputeError, 3) { Part = "Lastwechsel", SuspectCores = [5] });
        lines = view.Render();
        // Ohne Testnummer, dafür mit den geprüften Kernen. Bei mehreren geprüften Kernen ist der Auslöser offen: kein Kern zeigt "Fehler".
        Assert.Contains(lines, l => l.Any(s => s.Tone == Tone.Bad && s.Text.Contains("15 Kerne: voller Test mit -21 NICHT BESTANDEN, Auslöser noch offen")));
        Assert.Contains(lines, l => l.Any(s => s.Tone == Tone.Bad && s.Text == "15 Kerne mit -21 NICHT BESTANDEN: Rechenfehler im Lastwechsel, Last auf Kern 5"));
        Assert.Equal("0 bis 2, 4 bis 15", LiveRunView.CoreList([0, 1, 2, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15]));
        Assert.Equal("8, 9, 12", LiveRunView.CoreList([8, 9, 12]));
        Assert.Equal("3", LiveRunView.CoreList([3]));
        Assert.DoesNotContain("Test 7", Text(lines));
        Assert.DoesNotContain(lines, l => l.Any(s => s.Text.Trim() == "Fehler"));
        // Die Zählerzeile gibt es nicht mehr.
        Assert.DoesNotContain("Bisher", Text(lines));
        Assert.DoesNotContain("seit diesem Start", Text(lines));
        view.PlatformState(new PlatformState { TrialsRun = 3, Co = confirmed, Shaper = [0, 0, -2, 0, 0], BoostLimitMHz = 5750 });
        // Zwischen den CCDs steht eine Leerzeile.
        var rendered = view.Render().ToList();
        var ccd1 = rendered.FindIndex(l => l.Any(s => s.Text.StartsWith(" CCD1", StringComparison.Ordinal)));
        Assert.Empty(rendered[ccd1 - 1]);
        // Nebensächliches ist nicht dunkler als normaler Text (Dunkelgrau war zu schwach lesbar).
        Assert.Equal(ConsoleColor.Gray, ColorConsole.ColorOf(Tone.Dim));
        // Eine Unterbrechung wegen der Temperatur ist kein Stabilitätsergebnis und zählt nicht als Fehler.
        view.TestFinished(trial, new Observation(OutcomeKind.ThermalAbort, 1, Detail: "95 °C erreicht"));
        Assert.Contains("voller Test mit -21 ohne Ergebnis (Temperaturgrenze", Text(view.Render()));
        Assert.Contains("ohne Stabilitätsergebnis: 95 °C erreicht", Text(view.Render()));
        Assert.DoesNotContain(view.Render(), l => l.Any(s => s.Text.Trim() is "Fehler" or "bestanden"));
        // Die Werte aller Kopfzeilen beginnen in derselben Spalte: jede Beschriftung ist gleich breit, auch die längste.
        var labels = view.Render().Where(l => l.Length > 1 && new[] { "Abschnitt", "Test", "Fortschritt", "Temperatur", "Letztes Ergebnis", "Aktuell" }.Contains(l[0].Text.Trim())).ToList();
        Assert.True(labels.Count >= 5);
        Assert.All(labels, l => { Assert.Equal(LiveRunView.LabelWidth, l[0].Text.Length); Assert.EndsWith(" ", l[0].Text); Assert.False(l[1].Text.StartsWith(' ')); });
        // Auch voll belegt (Phasen 2 und 3, fünf Meldungen) bleibt die Anzeige unter der Fensterhöhe; ältere Meldungen stehen im Protokoll.
        for (var n = 0; n < 9; n++) view.Message("Meldung " + n, Tone.None);
        // Die Liste zeigt bestandene Tests, Fehler und Entscheidungen; ihre Überschrift ist neutral.
        Assert.Contains(view.Render(), l => l.Length > 0 && l[0].Text == " LETZTE EREIGNISSE");
        Assert.DoesNotContain("ENTSCHEIDUNGEN UND FEHLER", Text(view.Render()));
        FitsWindow(view.Render(), Ui.Rows - 3);
        Assert.DoesNotContain("Meldung 3", Text(view.Render()));
        for (var n = 4; n < 9; n++) Assert.Contains("Meldung " + n, Text(view.Render()));
        // Die laufende Anzeige nennt keine Dauer laut Plan: die Angabe galt dem ganzen Lauf und war neben dem Abschnitt missverständlich.
        Assert.DoesNotContain("laut Plan", Text(view.Render()));
        // Fehler aus 0.22.0: Bei langem Abschnittstext wurde die Dauer rechts abgeschnitten. Lange Texte werden jetzt selbst
        // gekürzt; was rechts davon steht (Dauer, Testteil), bleibt ganz sichtbar, und keine Zeile ist breiter als das Fenster.
        view.Stage("Vorlauf: ein sehr langer Abschnittstext, der allein schon fast die ganze Zeile füllen würde, und noch etwas mehr");
        view.TestStarted(trial, "Zuordnung, Phase B für Kern 10: Last auf Kern 10, 30 s, SMU-Kern 10 auf -10, und noch eine längere Ergänzung dazu", 61);
        view.Part("Lastwechsel");
        view.TestFinished(trial, new Observation(OutcomeKind.ComputeError, 1, Detail: new string('x', 150)));
        view.TestStarted(trial, "Zuordnung, Phase B für Kern 10: Last auf Kern 10, 30 s, SMU-Kern 10 auf -10, und noch eine längere Ergänzung dazu", 61);
        view.Part("Lastwechsel");
        var wide = view.Render();
        Assert.All(wide, l => Assert.True(l.Sum(s => s.Text.Length) <= Ui.Width - 1, string.Concat(l.Select(s => s.Text))));
        Assert.Contains("Abschnitt        Vorlauf: ein sehr langer Abschnittstext", Text(wide));
        Assert.DoesNotContain("laut Plan", Text(wide));
        Assert.Contains("...   Teil: Lastwechsel", Text(wide));
        Assert.True(drawn > 0);
    }

    [Fact]
    public void Anzeige_zeigt_Lebenszeichen_mit_Uhrzeit_und_CO_im_Test_immer_als_Zahl()
    {
        var clock = new DateTime(2000, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        var view = new LiveRunView("Suchlauf", 8, 95, "x.txt", () => "", () => clock, _ => { });
        int[] confirmed = [.. Enumerable.Repeat(-20, 16)];
        var state = new TunerState { Validated = confirmed };
        for (var c = 0; c < 16; c++) state.Cores.Add(new CoreState { Core = c, Status = CoreStatus.Active });
        view.CoState(state);
        int[] test = [.. confirmed];
        test[5] = -22;
        view.TestStarted(new TrialSpec { Id = 3, Vector = test }, "Testteil Volllast", 360);
        var first = view.Render();
        FitsWindow(first, Ui.Rows - 1);
        var head = string.Concat(first[0].Select(s => s.Text));
        Assert.Contains(clock.ToLocalTime().ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture), head);
        // Die Zeile "CO im Test" nennt für jeden Kern die Zahl, auch wenn sie dem bestätigten Wert entspricht.
        var row = first.Where(l => l.Any(s => s.Text.Contains("CO im Test"))).SelectMany(l => l).ToArray();
        Assert.DoesNotContain(row, s => s.Text.Trim() == "=");
        Assert.Equal(15, row.Count(s => s.Text.Trim() == "-20"));
        Assert.Single(row, s => s.Text.Trim() == "-22" && s.Tone == Tone.Writes);
        // Eine Sekunde später steht ein anderes Zeichen und eine andere Uhrzeit im Kopf.
        clock = clock.AddSeconds(1);
        var later = string.Concat(view.Render()[0].Select(s => s.Text));
        Assert.NotEqual(head, later);
        var marks = new HashSet<char>();
        for (var i = 0; i < 4; i++) { clock = clock.AddSeconds(1); var h = string.Concat(view.Render()[0].Select(s => s.Text)); marks.Add(h[h.IndexOf(':') - 4]); }
        Assert.Equal(4, marks.Count);
    }

    [Fact]
    public void Stabilitaetstest_zeigt_in_der_Anzeige_aktive_Werte_ohne_die_Farbe_fuer_Schreibzugriffe()
    {
        var clock = new DateTime(2000, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        var view = new LiveRunView("Stabilitätstest", 8, 95, "x.txt", () => "", () => clock, _ => { }, readOnly: true);
        view.Stage("Stabilitätstest, Zyklus 1 von 6");
        view.TestStarted(new TrialSpec { Id = 1, Vector = [.. Enumerable.Repeat(-20, 16)] }, "Testteil Volllast", 360);
        var lines = view.Render();
        FitsWindow(lines, Ui.Rows - 1);
        var text = Text(lines);
        Assert.Contains("CO aktiv", text);
        Assert.DoesNotContain("CO im Test", text);
        Assert.Contains("dieser Test ändert keine Werte", text);
        Assert.DoesNotContain("im Lauf", text); // ohne gespeicherten Suchstand keine Laufzählung
        Assert.DoesNotContain(lines, l => l.Any(s => s.Tone == Tone.Writes));
    }

    [Fact]
    public void Entscheidungen_des_Suchverfahrens_erreichen_die_Anzeige_und_das_Protokoll_bleibt_vollstaendig()
    {
        var inner = new MemoryLog();
        var view = new LiveRunView("Suchlauf", 8, 95, "x.txt", () => "", () => new DateTime(2000, 1, 10, 0, 0, 0, DateTimeKind.Utc), _ => { });
        var log = new ViewingEventLog(inner, view);
        log.Write("candidate_failed", new { core = 5, value = -22, basis = "x", detail = "y", fallback = -21 });
        log.Write("trial_started", new { trial = 1 });
        log.Write("halted", new { reason = HaltReason.None, detail = "gelesene Werte weichen ab" });
        Assert.Equal(["candidate_failed", "trial_started", "halted"], inner.Types);
        var lines = view.Render();
        Assert.Contains(lines, l => l.Any(s => s.Tone == Tone.Warn && s.Text == "Kern 5: -22 nicht bestanden, zurück auf -21"));
        Assert.Contains(lines, l => l.Any(s => s.Tone == Tone.Bad && s.Text == "Der Lauf hält an: gelesene Werte weichen ab"));
        Assert.Null(ViewingEventLog.Describe("trial_started", new { trial = 1 }));
        // Ein Fehler in der Anzeige beendet den Lauf nicht und verhindert keinen Protokolleintrag.
        var broken = new ViewingEventLog(inner, new ThrowingView());
        broken.Write("halted", new { detail = "x" });
        Assert.Equal(4, inner.Types.Count);
        ((IRunView?)new ThrowingView()).Safe(v => v.Stage("x"));
    }

    [Fact]
    public void Ergebnisansicht_nennt_Zustand_Werte_und_naechsten_Schritt_und_bei_Abbruch_die_letzten_Protokollzeilen()
    {
        int[] co = [.. Enumerable.Repeat(-24, 16)];
        var result = new TuneResult(DateTime.UtcNow, "x", co, [.. co.Select(v => v + 2)], [-4, -6, -8, -5, -2], 5825);
        var ok = Ui.ResultLines(true, result, 8, 3, true, true, "runs/tune-x", "x.txt", [], 5750).ToList();
        FitsWindow(ok, Ui.Rows - 5);
        var text = Text(ok);
        foreach (var expected in new[] { "vollständig durchgelaufen", "alle Kerne stehen wieder auf 0 (geprüft)", "CO Satz A", "CO Satz B", "Minimum -4", "5825 MHz", "Boost Override +75 MHz",
                     "Fehler während der Suche: 3", "Menüpunkt 7", "Menüpunkt 5", "beweist keine dauerhafte Stabilität" })
            Assert.Contains(expected, text);
        var failed = Ui.ResultLines(false, null, 8, 0, null, false, "runs/tune-x", "x.txt", ["Die Suche beginnt nicht: CO ist nicht 0."], null).ToList();
        text = Text(failed);
        Assert.Contains("NICHT regulär beendet", text);
        Assert.Contains("NICHT nachgewiesen auf 0", text);          // nicht geprüft heisst nicht "in Ordnung"
        Assert.Contains("NICHT nachgewiesen auf Startwerten", text);
        Assert.Contains("Die Suche beginnt nicht: CO ist nicht 0.", text);
        Assert.DoesNotContain("Satz A", text);
        // Nach einem Abbruch mit gespeichertem Stand: zuletzt bestätigte CO-Werte je Kern und welcher Kern Fehler hatte.
        FailureRecord Fail(int trial, int[]? cores) => new("Phase 1 (CO)", trial, "Rundentest", cores is null ? OutcomeKind.SystemCrash : OutcomeKind.ComputeError, co, null, null, cores, null, "Kern zurück");
        var aborted = Ui.ResultLines(false, null, 8, 3, true, true, "runs/tune-x", "x.txt", [.. Enumerable.Range(1, 14).Select(i => "Zeile " + i)], null,
            reached: [.. co.Select((v, c) => c == 5 ? -21 : v)], failureList: [Fail(38, [5]), Fail(40, null), Fail(41, [5])]).ToList();
        FitsWindow(aborted, Ui.Rows - 5);
        text = Text(aborted);
        foreach (var expected in new[] { "STAND DER SUCHE BEI ABBRUCH", "auf der CPU steht jetzt wieder 0", "CO bestätigt", "-21", "Fehler bisher: 3, davon 1 ohne zuordenbaren Kern",
                     "Letzter Fehler: Test 41, Rechenfehler, Kern 5: Kern zurück", "Zeile 14" })
            Assert.Contains(expected, text);
        Assert.DoesNotContain("Zeile 9\n", text + "\n"); // nur die letzten 5 Protokollzeilen, damit alles ins Fenster passt
        var errorRow = aborted.First(l => l.Any(s => s.Text.StartsWith("Fehler", StringComparison.Ordinal) && s.Text.Trim() == "Fehler"));
        Assert.Equal(["-", "-", "-", "-", "-", "2", "-", "-"], errorRow.Skip(2).Select(s => s.Text.Trim()));
        // Die letzten Zeilen des Protokolls bleiben verfügbar, auch wenn nichts am Bildschirm stand.
        Assert.Equal(["eins zwei", "drei"], Ui.Wrap("eins zwei drei", 9));
        Assert.Equal(["ein Wort"], Ui.Wrap("ein Wort", 40));
        var file = new StringWriter();
        var tail = new TailWriter(file, keep: 2);
        tail.WriteLine("eins"); tail.Write("zw"); tail.Write("ei" + Environment.NewLine); tail.WriteLine(); tail.WriteLine("drei");
        Assert.Equal(["zwei", "drei"], tail.Lines);
        Assert.Equal("eins" + Environment.NewLine + "zwei" + Environment.NewLine + Environment.NewLine + "drei" + Environment.NewLine, file.ToString());
    }

    private sealed class MemoryLog : IEventLog
    {
        public List<string> Types { get; } = [];
        public void Write(string type, object data) => Types.Add(type);
    }

    [Fact]
    public void Zeile_Stand_zeigt_nach_dem_Test_bestanden_oder_Fehler_beim_geprueften_Kern_und_Letztes_Ergebnis_nennt_Kern_und_Wert()
    {
        var clock = new DateTime(2000, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        var view = new LiveRunView("Suchlauf", 8, 95, "x.txt", () => "", () => clock, _ => { });
        int[] confirmed = [.. Enumerable.Repeat(-28, 16)];
        var state = new TunerState { Validated = confirmed };
        for (var c = 0; c < 16; c++) state.Cores.Add(new CoreState { Core = c, Status = c == 12 ? CoreStatus.Converged : CoreStatus.Active });
        view.CoState(state);
        string Stand(int core) { var t = view.Render().Where(l => l.Any(s => s.Text.StartsWith("Stand", StringComparison.Ordinal))).ToList()[core / 8]; return t[2 + core % 8].Text.Trim(); }
        Tone ToneOf(int core) => view.Render().Where(l => l.Any(s => s.Text.StartsWith("Stand", StringComparison.Ordinal))).ToList()[core / 8][2 + core % 8].Tone;
        TrialSpec Pre(int id, int core, int value) => new() { Id = id, Kind = TrialKind.PreTest, Core = core, Candidate = value, Minutes = 2,
            Vector = [.. confirmed.Select((v, c) => c == core ? value : v)] };

        // Vortest Kern 3 auf -30: währenddessen "testet" (hier meldet die Laststufe Kern 3 und 11), danach "bestanden" nur bei Kern 3.
        var first = Pre(57, 3, -30);
        view.TestStarted(first, "Vortest, nur Kern 3 auf -30", 104);
        view.Loaded([3, 11]);
        Assert.Equal("testet", Stand(3));
        view.Loaded([]);
        view.TestFinished(first, new Observation(OutcomeKind.Pass, 2));
        Assert.Equal("bestanden", Stand(3));
        Assert.Equal(Tone.Good, ToneOf(3));
        Assert.Equal("idle", Stand(11)); // nur mitbelastet: kein Ergebnis
        Assert.Contains("Letztes Ergebnis Kern 3: Vortest mit -30 bestanden", Text(view.Render()));
        Assert.DoesNotContain("57", Text(view.Render()));

        // Vortest Kern 4 auf -30 scheitert und wird Kern 4 zugeordnet: "Fehler" rot bei Kern 4; Kern 3 behält "bestanden".
        var second = Pre(58, 4, -30);
        view.TestStarted(second, "Vortest, nur Kern 4 auf -30", 104);
        view.TestFinished(second, new Observation(OutcomeKind.ComputeError, 1) { Part = "Lastwechsel" });
        Assert.Equal("idle", Stand(4)); // erst die Zuordnung des Suchverfahrens setzt "Fehler"
        new ViewingEventLog(new NullLog(), view).Write("candidate_failed", new { core = 4, value = -30, basis = "SingleVariable", detail = "", fallback = -29 });
        Assert.Equal("Fehler", Stand(4));
        Assert.Equal(Tone.Bad, ToneOf(4));
        Assert.Equal("bestanden", Stand(3));
        Assert.Contains("Letztes Ergebnis Kern 4: Vortest mit -30 NICHT BESTANDEN, Rechenfehler im Testteil Lastwechsel", Text(view.Render()));

        // Kern 4 wird mit dem Zwischenwert -29 geprüft: das alte Ergebnis gilt nicht mehr. Ohne Stabilitätsergebnis bleibt es leer.
        var third = Pre(59, 4, -29);
        view.TestStarted(third, "Vortest, nur Kern 4 auf -29", 104);
        Assert.Equal("idle", Stand(4));
        view.TestFinished(third, new Observation(OutcomeKind.ThermalAbort, 1, Detail: "95 °C erreicht"));
        Assert.Equal("idle", Stand(4));
        Assert.Contains("Letztes Ergebnis Kern 4: Vortest mit -29 ohne Ergebnis (Temperaturgrenze erreicht)", Text(view.Render()));

        // Voller Test aller abgesenkten Kerne besteht: alle geprüften zeigen "bestanden", der fertige Kern 12 bleibt "fertig".
        var round = new TrialSpec { Id = 60, Kind = TrialKind.Combo, Minutes = 12, Vector = [.. confirmed.Select((v, c) => c is 12 or >= 8 ? v : -30)] };
        view.TestStarted(round, "Rundentest aller Kerne mit den neuen Werten", 720);
        view.TestFinished(round, new Observation(OutcomeKind.Pass, 12) { PerformanceMHz = 4700 });
        Assert.Equal("bestanden", Stand(0));
        Assert.Equal("bestanden", Stand(7));
        Assert.Equal("fertig", Stand(12));
        Assert.Equal("idle", Stand(9));
        Assert.Contains("Kern 0 bis 7: voller Test mit -30 bestanden, Volllast-Takt 4700 MHz", Text(view.Render()));

        // Nach einem Einfrieren beginnt die Anzeige leer; die Zuordnung beim Fortsetzen setzt den ausgeschlossenen Kern auf "Fehler".
        var resumed = new LiveRunView("Suchlauf", 8, 95, "x.txt", () => "", () => clock, _ => { });
        resumed.CoState(state);
        new ViewingEventLog(new NullLog(), resumed).Write("candidate_failed", new { core = 9, value = -30, basis = "SingleVariable", detail = "", fallback = -28 });
        view = resumed;
        Assert.Equal("Fehler", Stand(9));
        Assert.All(view.Render(), l => Assert.True(l.Sum(s => s.Text.Length) <= Ui.Width - 1));
    }

    [Fact]
    public void Letzte_Ereignisse_fuehren_bestandene_Tests_gruen_auf()
    {
        var clock = new DateTime(2000, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        var view = new LiveRunView("Suchlauf", 8, 95, "x.txt", () => "", () => clock, _ => { });
        int[] confirmed = [.. Enumerable.Repeat(-32, 16)];
        var state = new TunerState { Validated = confirmed };
        for (var c = 0; c < 16; c++) state.Cores.Add(new CoreState { Core = c, Status = CoreStatus.Active });
        view.CoState(state);
        TrialSpec Pre(int core) => new() { Id = core + 1, Kind = TrialKind.PreTest, Core = core, Candidate = -33, Minutes = 2, Vector = [.. confirmed.Select((v, c) => c == core ? -33 : v)] };
        // Nur die Zeilen der Liste: Uhrzeit, gegebenenfalls Fehlerbalken, Text.
        List<Span> Events() => [.. view.Render().SkipWhile(l => l.Length == 0 || l[0].Text != " LETZTE EREIGNISSE").Skip(1).TakeWhile(l => l.Length == 3).Select(l => l[2])];
        void Run(TrialSpec trial, Observation o) { view.TestStarted(trial, "Vortest", 104); view.TestFinished(trial, o); }

        Run(Pre(5), new Observation(OutcomeKind.Pass, 2));
        Assert.Equal([new Span("Kern 5: Vortest mit -33 bestanden", Tone.Good)], Events());
        // Fehler, Entscheidung und Test ohne Stabilitätsergebnis stehen weiter in der Liste, und keiner davon als bestanden.
        Run(Pre(6), new Observation(OutcomeKind.ComputeError, 1));
        view.Message("Kern 6: -33 nicht bestanden, zurück auf -32", Tone.Warn);
        Run(Pre(7), new Observation(OutcomeKind.ThermalAbort, 1, Detail: "95 °C erreicht"));
        Assert.Equal([Tone.Good, Tone.Bad, Tone.Warn, Tone.Warn], Events().Select(e => e.Tone));
        Assert.Single(Events(), e => e.Text.EndsWith(" bestanden", StringComparison.Ordinal));
        // Voller Test aller Kerne; danach ist die Liste voll und der älteste Eintrag fällt heraus.
        Run(new TrialSpec { Id = 20, Kind = TrialKind.Combo, Minutes = 12, Vector = [.. Enumerable.Repeat(-33, 16)] }, new Observation(OutcomeKind.Pass, 12) { PerformanceMHz = 4700 });
        Assert.Equal(5, Events().Count);
        Assert.Equal(new Span("Kern 0 bis 15: voller Test mit -33 bestanden", Tone.Good), Events()[^1]);
        Run(Pre(8), new Observation(OutcomeKind.Pass, 2));
        Assert.Equal(LiveRunView.MaxEvents, Events().Count);
        Assert.DoesNotContain(Events(), e => e.Text.StartsWith("Kern 5:", StringComparison.Ordinal));
        FitsWindow(view.Render(), Ui.Rows - 3);
    }

    private sealed class NullLog : IEventLog { public void Write(string type, object data) { } }

    [Fact]
    public void Zeile_Temperatur_zeigt_Max_mit_Einheit_und_faerbt_ihn_nach_seiner_eigenen_Hoehe()
    {
        var clock = new DateTime(2000, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        var view = new LiveRunView("Suchlauf", 8, 95, "x.txt", () => "", () => clock, _ => { });
        SensorSample At(double c) => new(clock, c, new SortedDictionary<int, double>(), 150, new SortedDictionary<int, double>(),
            new SortedDictionary<int, double>(), new SortedDictionary<int, double>(), new SortedDictionary<int, double>());
        view.TestStarted(new TrialSpec { Id = 1, Vector = new int[16], Minutes = 12 }, "Rundentest", 720);
        view.Sample(At(92.5));
        view.Sample(At(80));
        var lines = view.Render();
        var row = lines.Single(l => l.Any(s => s.Text.Contains("Temperatur")));
        Assert.Contains("80,0 \u00b0C   Max 92,5 \u00b0C   Grenze 95 \u00b0C", string.Concat(row.Select(s => s.Text)));
        Assert.DoesNotContain("höchste", string.Concat(row.Select(s => s.Text)));
        // Aktueller Wert grün; der Höchstwert liegt 2,5 Grad unter der Grenze und ist rot, unabhängig vom aktuellen Wert.
        Assert.Contains(row, s => s.Text == "80,0 \u00b0C" && s.Tone == Tone.Good);
        Assert.Contains(row, s => s.Text == "92,5 \u00b0C" && s.Tone == Tone.Bad);
        view.Sample(At(88));
        row = view.Render().Single(l => l.Any(s => s.Text.Contains("Temperatur")));
        Assert.Contains(row, s => s.Text == "88,0 \u00b0C" && s.Tone == Tone.Warn);
        Assert.Contains(row, s => s.Text == "92,5 \u00b0C" && s.Tone == Tone.Bad);
    }

    [Fact]
    public void Zeile_Stand_zeigt_je_Kern_den_augenblicklichen_Zustand_fertig_testet_oder_idle()
    {
        var clock = new DateTime(2000, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        var view = new LiveRunView("Suchlauf", 8, 95, "runs/x.txt", () => "", () => clock, _ => { });
        int[] confirmed = [.. Enumerable.Repeat(-20, 16)];
        var state = new TunerState { Validated = confirmed };
        for (var c = 0; c < 16; c++) state.Cores.Add(new CoreState { Core = c, Status = c == 3 ? CoreStatus.Converged : c == 4 ? CoreStatus.Parked : c == 5 ? CoreStatus.FloorReached : CoreStatus.Active });
        view.CoState(state);
        Span[] Stand(int ccd) => view.Render().Where(l => l.Any(x => x.Text.Contains("Stand"))).ElementAt(ccd);
        string[] Words(int ccd) => [.. Stand(ccd).Select(x => x.Text.Trim()).Where(x => x.Length > 0 && x != "Stand")];
        Tone ToneOf(int ccd, string word) => Stand(ccd).First(x => x.Text.Trim() == word).Tone;

        // Kein Test läuft: Niemand wird getestet, auch wenn noch eine Meldung über Last vorliegt.
        view.Loaded([0, 8]);
        Assert.Equal(new[] { "idle", "idle", "idle", "fertig", "fertig", "Grenze", "idle", "idle" }, Words(0));
        // Test läuft, Last auf dem Kernpaar 0/8 und auf dem fertigen Kern 3: "fertig" hat Vorrang.
        view.TestStarted(new TrialSpec { Id = 7, Kind = TrialKind.PreTest, Vector = confirmed, Minutes = 2 }, "Vortest", 104);
        view.Loaded([0, 3, 8]);
        Assert.Equal(new[] { "testet", "idle", "idle", "fertig", "fertig", "Grenze", "idle", "idle" }, Words(0));
        Assert.Equal(new[] { "testet", "idle", "idle", "idle", "idle", "idle", "idle", "idle" }, Words(1));
        Assert.Equal(ColorConsole.ColorOf(Tone.Writes), ColorConsole.ColorOf(ToneOf(0, "testet")));
        Assert.Equal(ConsoleColor.Yellow, ColorConsole.ColorOf(ToneOf(0, "testet")));
        Assert.Equal(ConsoleColor.Green, ColorConsole.ColorOf(ToneOf(0, "fertig")));
        Assert.Equal(ConsoleColor.Gray, ColorConsole.ColorOf(ToneOf(0, "idle")));
        // Pause zwischen zwei Stufen: sofort wieder idle. Volllast: alle nicht fertigen Kerne testen.
        view.Loaded([]);
        Assert.DoesNotContain("testet", Words(0).Concat(Words(1)));
        view.Loaded([.. Enumerable.Range(0, 16)]);
        Assert.Equal(new[] { "testet", "testet", "testet", "fertig", "fertig", "Grenze", "testet", "testet" }, Words(0));
        Assert.All(Words(1), x => Assert.Equal("testet", x));
        // Phasen 2 und 3: Gesucht wird an allen Kernen gemeinsam; die Zeile zeigt nur noch, wo gerade Last läuft.
        view.PlatformState(new PlatformState { Co = confirmed, Shaper = [0, 0, -2, 0, 0], BoostLimitMHz = 5750 });
        view.Loaded([3, 11]);
        Assert.Equal(new[] { "idle", "idle", "idle", "testet", "idle", "idle", "idle", "idle" }, Words(0));
        Assert.DoesNotContain("sucht", string.Concat(view.Render().SelectMany(l => l.Select(x => x.Text))));
    }

    [Fact]
    public void Laufanzeige_zeigt_Curve_Shaper_und_Taktgrenze_bestaetigt_und_im_Test_und_nennt_im_Testnamen_was_geprueft_wird()
    {
        var clock = new DateTime(2000, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        var view = new LiveRunView("Suchlauf", 8, 95, "x.txt", () => "", () => clock, _ => { });
        int[] co = [-31, -31, -31, -30, -32, -32, -32, -28, -31, -27, -30, -32, -25, -27, -25, -32];
        var spec = new TrialSpec { Id = 5, Kind = TrialKind.FinalValidation, Vector = co, Minutes = 60 };
        string Line(string start) => Text(view.Render().Where(l => string.Concat(l.Select(x => x.Text)).TrimStart().StartsWith(start.TrimStart(), StringComparison.Ordinal)));
        // Bestätigt ist Maximum +2; der laufende Test prüft Maximum +1.
        view.PlatformState(new PlatformState { Co = co, Shaper = [0, 0, 0, 0, 2], BoostLimitMHz = 5750,
            InFlight = new PlatformTrial { Id = 5, Kind = PlatformTrialKind.Trim, Co = co, Shaper = [0, 0, 0, 0, 1], BoostLimitMHz = 5750 } });
        view.TestStarted(spec, "Endprüfung", 3600);
        Assert.Contains("Endprüfung mit Maximum +1", Line(" Test "));
        Assert.Contains("Maximum +2", Line(" Curve Shaper bestätigt"));
        Assert.Contains("Maximum +1", Line(" Curve Shaper im Test"));
        Assert.DoesNotContain("+2", Line(" Curve Shaper im Test"));
        // Nur der abweichende Wert ist hervorgehoben.
        var testing = view.Render().Single(l => string.Concat(l.Select(x => x.Text)).TrimStart().StartsWith("Curve Shaper im Test", StringComparison.Ordinal));
        Assert.Equal("+1", Assert.Single(testing, x => x.Tone == Tone.Writes).Text.Trim());
        Assert.All(view.Render(), l => Assert.True(string.Concat(l.Select(x => x.Text)).Length <= Ui.Width));
        // Test mit den bestätigten Werten: kein Zusatz im Namen, nichts hervorgehoben.
        view.PlatformState(new PlatformState { Co = co, Shaper = [0, 0, 0, 0, 2], BoostLimitMHz = 5750,
            InFlight = new PlatformTrial { Id = 6, Kind = PlatformTrialKind.Final, Co = co, Shaper = [0, 0, 0, 0, 2], BoostLimitMHz = 5750 } });
        view.TestStarted(spec with { Id = 6 }, "Endprüfung", 3600);
        Assert.DoesNotContain(" mit ", Line(" Test "));
        Assert.DoesNotContain(view.Render().Single(l => string.Concat(l.Select(x => x.Text)).TrimStart().StartsWith("Curve Shaper im Test", StringComparison.Ordinal)), x => x.Tone == Tone.Writes);
        // Folgeschritte: tiefere CO-Werte und angehobene Taktgrenze stehen ebenfalls im Testnamen und in der Zeile "im Test".
        var deeper = co.Select(v => v - 1).ToArray();
        view.PlatformState(new PlatformState { Co = co, Shaper = [0, 0, 0, 0, 2], BoostLimitMHz = 5750,
            InFlight = new PlatformTrial { Id = 7, Kind = PlatformTrialKind.Deepen, Co = deeper, Shaper = [0, 0, 0, 0, 3], BoostLimitMHz = 5775 } });
        view.TestStarted(spec with { Id = 7, Vector = deeper }, "Endprüfung", 3600);
        Assert.Contains("Endprüfung mit Maximum +3, Taktgrenze 5775 MHz, CO 1 tiefer", Line(" Test "));
        Assert.Contains("Taktgrenze 5775 MHz", Line(" Curve Shaper im Test"));
        Assert.Contains("Taktgrenze 5750 MHz", Line(" Curve Shaper bestätigt"));
        // Ohne laufenden Test steht in der zweiten Zeile kein Wert.
        view.TestFinished(spec with { Id = 7, Vector = deeper }, new Observation(OutcomeKind.Pass, 60));
        view.PlatformState(new PlatformState { Co = deeper, Shaper = [0, 0, 0, 0, 3], BoostLimitMHz = 5775 });
        Assert.Contains("gerade kein Test", Line(" Curve Shaper im Test"));
        Assert.Contains("Maximum +3", Line(" Curve Shaper bestätigt"));
    }

    private sealed class ThrowingView : IRunView
    {
        public void Stage(string title) => throw new InvalidOperationException();
        public void TestStarted(TrialSpec trial, string description, int totalSeconds) => throw new InvalidOperationException();
        public void Part(string part) => throw new InvalidOperationException();
        public void Sample(SensorSample sample) => throw new InvalidOperationException();
        public void TestFinished(TrialSpec trial, Observation observation) => throw new InvalidOperationException();
        public void Message(string text, Tone tone) => throw new InvalidOperationException();
        public void CoState(TunerState state) => throw new InvalidOperationException();
        public void PlatformState(PlatformState state) => throw new InvalidOperationException();
    }
}
