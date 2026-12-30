using System.Globalization;
using System.Text.Json;
using CoTuner.Core;

namespace CoTuner.Preflight;

/// <summary>
/// Umfang eines Suchlaufs auf der echten CPU. Zwei Formen:
///  - Abstieg (<see cref="Descent"/>, Entwurfsvorgabe): Startwert je CCD, danach sinken alle
///    offenen Kerne gemeinsam Punkt für Punkt, bis für jeden Kern die Grenze gefunden ist;
///  - kurzer Lauf an Kern 0 und 8 in 5er-Schritten bis höchstens -20 (Stand 0.10.0, dient der Ablaufprüfung).
/// </summary>
/// <summary>Ein Abschnitt des Plans für die Übersicht.</summary>
public sealed record PlanStep(string Name, string What, string Duration, bool Writes);

/// <summary>Übersicht über einen Plan; Stunden sind Schätzungen ohne Fehlersuche.</summary>
public sealed record PlanOverview(IReadOnlyList<PlanStep> Steps, double LowHours, double? HighHours);

public sealed record SearchPlan
{
    private static readonly int[] ShortCores = [0, 8];
    private static readonly int[] ShortOffsets = [-5, -10, -15, -20];

    public bool Descent { get; init; }
    public int[] Cores { get; init; } = [0, 8];
    /// <summary>Nur Abstieg: Startwert je CCD (CCD0 = Kerne 0 bis 7, CCD1 = Kerne 8 bis 15).</summary>
    public int[] StartPerCcd { get; init; } = [];
    public int Floor { get; init; } = -20;
    public int Step { get; init; } = 5;
    /// <summary>
    /// Runden bzw. Schritte, über die ein Taktgewinn sichtbar werden muss. Bei 2er-Schritten 2 (4 Punkte), bei 1er-Schritten 3:
    /// die Strecke ohne Gewinn bleibt damit ähnlich lang.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore] public int GainWindow => Step >= 2 ? 2 : 3;
    /// <summary>Runden der Phase 1 im Rechenbeispiel "10 Punkte unter den Startwert": Startrunde plus eine je Schritt.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public int ExampleRounds => 1 + (int)Math.Ceiling(10.0 / Step);
    /// <summary>Tests der Phasen 2 und 3 ohne Schlussprüfung: mindestens, im Rechenbeispiel (jeder abgesenkte Bereich 5 Punkte, Taktgrenze 3 Schritte) und höchstens.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public (int Min, int Example, int Max) PlatformTests
    {
        get
        {
            var regions = Step >= 2 ? 5 - PlatformConfig.IdleRegions : 5;
            // 2er-Schritte: -1, -3, -5 bestehen, -7 und der Zwischenwert -6 scheitern. 1er-Schritte: 5 bestehen, 1 scheitert.
            var perRegion = Step >= 2 ? 5 : 6;
            var toFloor = Step >= 2 ? 26 : 50;
            return (1 + regions + 1, 1 + regions * perRegion + 3, regions * toFloor + 8);
        }
    }
    public double Minutes { get; init; } = 5;
    /// <summary>Nur Abstieg: Dauer der Endprüfung des Gesamtsystems.</summary>
    public double FinalMinutes { get; init; } = 60;
    /// <summary>Nur Abstieg: Mindestgewinn eines Kerns an effektivem Takt bei geringer Last über drei Runden, sonst sinkt er nicht weiter. 0 = aus.</summary>
    public double MinGainMHz { get; init; }
    /// <summary>
    /// Nur Abstieg: Vor dem ersten Schreibzugriff wird die Wiederholstreuung der Taktmessung bestimmt (dieselbe Messfolge
    /// mehrmals bei unveränderten Werten); die Gewinnschwellen aller Phasen folgen daraus und ersetzen <see cref="MinGainMHz"/>.
    /// </summary>
    public bool MeasureScatter { get; init; }
    public int ScatterRepeats { get; init; } = ClockScatter.DefaultRepeats;
    public int MappingProbeOffset { get; init; } = -10;
    public int MappingSeconds { get; init; } = 60;
    public double TemperatureLimitC { get; init; } = 95;
    public LoadStyle LoadStyle { get; init; } = LoadStyle.Steady;
    /// <summary>Nur Abstieg: Nach der CO-Suche folgen Phase 2 (Curve Shaper) und Phase 3 (Taktgrenze mit CO-Nachtest).</summary>
    public bool PlatformPhases { get; init; }
    /// <summary>
    /// Taktregel für CO-Suche und Curve-Shaper-Absenkung: true = aufhören, sobald kein Taktgewinn mehr messbar ist; false =
    /// weitersuchen bis zum Fehler. Wird je Lauf in <see cref="SearchRun.GainRuleFileName"/> gespeichert, nicht im Plan, und
    /// gehört nicht zum Prüfwert: Die Wahl lässt sich bei jedem Fortsetzen ändern.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool StopAtNoGain { get; init; }

    /// <summary>Einstellungen der Phasen 2 und 3, abgeleitet vom Ergebnis der Phase 1.</summary>
    public PlatformConfig ToPlatformConfig(int[] phaseOneResult, int firstTrialId = 1) => new()
    {
        FirstTrialId = firstTrialId,
        StartCo = phaseOneResult, CoReference = 0, ShaperStep = Step >= 2 ? 2 : 1, ShaperFirstStep = 1, ShaperFirstRegion = Step >= 2 ? PlatformConfig.IdleRegions : 0,
        GainWindow = GainWindow, ShaperFloor = PlatformConfig.HardShaperFloor,
        BoostStepMHz = 25, MaxBoostRaiseMHz = PlatformConfig.HardMaxBoostRaiseMHz,
        Minutes = Minutes, FinalMinutes = FinalMinutes, MinGainMHz = MinGainMHz, MaxSystemCrashes = 20, NoCrashLimit = true, NoFinalRelaxationLimit = true, PauseWhenUnclear = true, NoGainStop = !StopAtNoGain,
        IdleMinutes = Math.Round(Minutes * 0.2, 2), FinalIdleMinutes = Math.Round(FinalMinutes * 0.25, 2),
    };

    public static SearchPlan ForDescent(int startCcd0, int startCcd1, int floor) => new()
    {
        Descent = true, Cores = Enumerable.Range(0, 16).ToArray(), StartPerCcd = [startCcd0, startCcd1], Floor = floor, Step = 2,
        Minutes = 12, FinalMinutes = 60, MinGainMHz = 5, MeasureScatter = true, MappingSeconds = 30, MappingProbeOffset = Math.Max(-10, floor), LoadStyle = LoadStyle.Mixed,
    };

    public IReadOnlyList<string> Validate()
    {
        var e = new List<string>();
        if (Descent)
        {
            if (Cores.Length == 0 || Cores.Distinct().Count() != Cores.Length || Cores.Any(c => c is < 0 or > SmuSingleCoreWriter.MaxCore))
                e.Add("Kerne: jeder höchstens einmal, im Bereich 0 bis 15.");
            if (Floor is < SmuSingleCoreWriter.HardFloor or > -1) e.Add($"Die Untergrenze muss zwischen {SmuSingleCoreWriter.HardFloor} und -1 liegen.");
            if (StartPerCcd.Length != 2 || StartPerCcd.Any(v => v > 0 || v < Floor)) e.Add("Je CCD ein Startwert zwischen der Untergrenze und 0.");
            if (Step is < 1 or > 5) e.Add("Schrittweite 1 bis 5.");
            if (MappingProbeOffset > -5 || MappingProbeOffset < Math.Max(Floor, -15)) e.Add("Der Prüfwert der Zuordnung muss zwischen -15 und -5 liegen und nicht unter der Untergrenze (Untergrenze also höchstens -5).");
            if (Minutes is < 2 or > 120) e.Add("Dauer je Runde: 2 bis 120 Minuten.");
            if (MinGainMHz is < 0 or > 500) e.Add("Mindestgewinn: 0 bis 500 MHz.");
            if (ScatterRepeats is < 2 or > 6) e.Add("Wiederholungen der Streuungsmessung: 2 bis 6.");
            if (MeasureScatter && LoadStyle != LoadStyle.Mixed) e.Add("Die Streuungsmessung setzt Wechsellast voraus.");
            if (FinalMinutes is < 2 or > 720) e.Add("Dauer der Endprüfung: 2 bis 720 Minuten.");
            if (PlatformPhases && LoadStyle != LoadStyle.Mixed) e.Add("Die Phasen 2 und 3 setzen Wechsellast voraus (sonst fehlt die Taktmessung bei geringer Last).");
        }
        else if (PlatformPhases) e.Add("Die Phasen 2 und 3 gibt es nur mit der Abstiegssuche.");
        else
        {
            if (Cores.Length != 2 || Cores.Distinct().Count() != 2 || Cores.Any(c => !ShortCores.Contains(c)))
                e.Add("Der kurze Lauf umfasst genau die Kerne 0 und 8.");
            if (Step != 5) e.Add("Der kurze Lauf verwendet 5er-Schritte.");
            if (!ShortOffsets.Contains(Floor)) e.Add("Die Untergrenze muss -5, -10, -15 oder -20 sein.");
            if (!ShortOffsets.Contains(MappingProbeOffset) || MappingProbeOffset < Floor) e.Add("Der Prüfwert der Zuordnung muss im Bereich des Laufs und nicht unter der Untergrenze liegen.");
            if (Minutes is < 1 or > 6) e.Add("Dauer je Test: 1 bis 6 Minuten.");
        }
        if (LoadStyle == LoadStyle.Mixed && Minutes < 2) e.Add("Mit Wechsellast mindestens 2 Minuten je Test.");
        if (MappingSeconds is < 30 or > 120) e.Add("Dauer je Zuordnungsphase: 30 bis 120 s.");
        if (TemperatureLimitC is < 70 or > 100) e.Add("Temperaturgrenze ausserhalb 70..100.");
        return e;
    }

    /// <summary>Geplante Dauer eines Vortests: schwere Last nacheinander auf jedem Kernpaar, je 12 s und 1 s Pause.</summary>
    public static int PretestSeconds => LoadChangeProfile.NominalSeconds(LoadChangeProfile.PretestStages());

    public TunerConfig ToConfig() => Descent
        ? new()
        {
            CoreCount = 16, ReferenceOffset = 0, FloorOffset = Floor, CoarseStep = Step, Mode = SearchMode.Descent,
            StartOffsetPerCcd = StartPerCcd, SafetyMargin = 0, MinGainMHz = MinGainMHz, GainWindow = GainWindow, TunedCores = Cores.Length == 16 ? [] : Cores,
            BaselineMinutes = Minutes, PerCoreMinutes = Minutes, ComboMinutes = Minutes, FinalValidationMinutes = FinalMinutes,
            MaxTrials = 2000, MaxRuntimeHours = 96, MaxSystemCrashes = 20, MaxFailuresPerCore = 8,
            // Keine Absturzgrenze und keine Grenze der Rücknahmen in der Endprüfung. Die Zahlenwerte bleiben nur stehen, damit ältere Läufe fortsetzbar sind.
            NoCrashLimit = true, NoFinalRelaxationLimit = true, PauseWhenUnclear = true,
            // Kerne einzeln kurz vortesten, damit ein Einfrieren sofort einem Kern zuzuordnen ist.
            SingleCorePretest = true, NoGainStop = !StopAtNoGain, PretestMinutes = PretestSeconds / 60.0,
        }
        : new()
        {
            CoreCount = 16, ReferenceOffset = 0, FloorOffset = Floor, CoarseStep = Step,
            FineStrategy = FineStrategy.CoarseOnly, SafetyMargin = 0, TunedCores = Cores,
            BaselineMinutes = Minutes, PerCoreMinutes = Minutes, ComboMinutes = Minutes, FinalValidationMinutes = Minutes,
            MaxTrials = 40, MaxRuntimeHours = 4, MaxSystemCrashes = 3, MaxFailuresPerCore = 2,
        };

    /// <summary>
    /// Geschätzte Dauer eines Schritts der Zuordnungsprüfung in Sekunden. Das Lastprogramm durchläuft seine Rechenverfahren
    /// vollständig, auch wenn die verlangte Zeit kürzer ist: Gemessen wurden rund 61 s bei verlangten 30 s. Für andere
    /// Dauern ist der Wert eine Annahme nach derselben Regel (mindestens drei Verfahren).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore] public double MappingStepSeconds => Math.Max(MappingSeconds, 3 * Math.Min(MappingSeconds, Math.Clamp(MappingSeconds / 3, 20, 120))) + 1;

    public string Describe() => Descent ? DescribeDescent() : DescribeShort();

    /// <summary>
    /// Der Plan der Abstiegssuche als Übersicht: Abschnitte mit Dauer und ob sie auf die CPU schreiben. Die Zeiten sind
    /// dieselben Schätzungen wie im ausführlichen Text (10 Punkte in Phase 1, keine Fehlersuche, kein Einfrieren).
    /// </summary>
    /// <summary>Vortests einer Runde, wenn noch alle Kerne offen sind (obere Schätzung).</summary>
    [System.Text.Json.Serialization.JsonIgnore] public double PretestMinutesPerRound => Cores.Length * PretestSeconds / 60.0;

    public PlanOverview Overview()
    {
        var inv = CultureInfo.InvariantCulture;
        var mapping = Cores.Length * 3 * MappingStepSeconds / 60.0;
        var scatter = MeasureScatter ? ScatterRepeats * LoadChangeProfile.NominalSeconds(LoadChangeProfile.MeasurementStages()) / 60.0 : 0;
        var phaseOne = ExampleRounds * (Minutes + PretestMinutesPerRound) + FinalMinutes;
        static string H(double hours) => hours.ToString("0.0", CultureInfo.InvariantCulture).Replace('.', ',');
        var steps = new List<PlanStep>
        {
            new("Vorprüfung", "CO überall 0, WHEA und Sensoren lesbar", "unter 1 min", false),
            new("Kernzuordnung", string.Create(inv, $"je Kern 3 Lasttests, einmal mit CO {MappingProbeOffset}"), string.Create(inv, $"rund {mapping:0} min"), true),
        };
        if (MeasureScatter) steps.Add(new("Messstreuung", string.Create(inv, $"{ScatterRepeats} gleiche Messungen bei CO 0"), string.Create(inv, $"rund {scatter:0} min"), false));
        steps.Add(new("Phase 1: CO", string.Create(inv, $"je Runde {Step} tiefer, Vortest, Endprüfung"), $"rund {H(phaseOne / 60)} h", true));
        if (PlatformPhases)
        {
            steps.Add(new("Phase 2: Curve Shaper", (Step >= 2 ? "Mittel, Hoch, Maximum" : "je Taktbereich tiefer") + (StopAtNoGain ? ", solange es nützt" : ", bis zum Fehler"), "mit Phase 3:", true));
            steps.Add(new("Phase 3: Taktgrenze", "je 25 MHz höher, höchstens +200 MHz", $"{H((PlatformTests.Min * Minutes + FinalMinutes) / 60)} bis {H((PlatformTests.Example * Minutes + FinalMinutes) / 60)} h", true));
            steps.Add(new("Schlussprüfung", string.Create(inv, $"Gesamtergebnis {FinalMinutes:0.#} min unter Last"), "darin enthalten", true));
        }
        var prelude = mapping + scatter;
        var low = prelude + phaseOne + (PlatformPhases ? PlatformTests.Min * Minutes + FinalMinutes : 0);
        double? high = PlatformPhases ? prelude + phaseOne + PlatformTests.Example * Minutes + FinalMinutes : null;
        return new PlanOverview(steps, low / 60, high / 60);
    }

    private string DescribeDescent()
    {
        var inv = CultureInfo.InvariantCulture;
        var threshold = MeasureScatter ? "die Messschwelle" : string.Create(inv, $"{MinGainMHz:0.#} MHz");
        var gain = !StopAtNoGain
            ? "Taktregel \"weitersuchen\": Fehlender Taktgewinn beendet die Suche nicht. Jeder Kern sinkt bis zu seiner Fehlergrenze;\n     der Takt wird nur gemessen und berichtet. Beim Fortsetzen (Menüpunkt 3) lässt sich die Regel ändern."
            : MinGainMHz > 0 || MeasureScatter
            ? $"Taktregel \"aufhören\": Liegt der beste Wert eines Kerns aus den letzten {GainWindow} Runden weniger als {threshold}\n     über seinem besten davor, sinkt dieser Kern nicht weiter. Die anderen sinken weiter."
            : "Ein Abbruch nach Leistung ist ausgeschaltet.";
        var measureSeconds = ScatterRepeats * LoadChangeProfile.NominalSeconds(LoadChangeProfile.MeasurementStages());
        var scatter = !MeasureScatter ? "" : string.Create(inv, $"""
                 Danach Messstreuung, ohne Schreibzugriff: {ScatterRepeats} mal dieselbe Messfolge bei CO 0 (jedes Kernpaar {LoadChangeProfile.MeasureSeconds} s unter schwerer und
                 {LoadChangeProfile.LightSeconds} s unter leichter Last), rund {measureSeconds / 60.0:F0} Minuten. Aus der Streuung zwischen den Wiederholungen folgt die Messschwelle:
                 Ein Taktgewinn zählt erst ab dem Dreifachen der Streuung, mindestens {ClockScatter.FloorMHz:0} MHz. Läge die Schwelle über {ClockScatter.MaxUsableMHz:0} MHz, kann die
                 Messung Gewinn und Zufall nicht trennen; dann endet kein Kern und kein Schritt wegen "kein Gewinn".

            """);
        var load = LoadStyle == LoadStyle.Mixed
            ? "erste Hälfte Volllast auf allen Kernen (schwere Last), zweite Hälfte Lastwechsel: Kernpaare unter schwerer Last,\n     dieselben Paare unter leichter Last (ein Thread, skalar, hoher Takt), dann Teillast auf 1, 2, 4 und 8 Kernen, Volllast und Sprünge"
            : "Volllast auf allen Kernen";
        var shaperWalk = Step >= 2
            ? "die Taktbereiche Mittel, Hoch und Maximum nacheinander: erst 1 Punkt\n     tiefer. Scheitert das, ist der Bereich fertig. Besteht es, weiter in 2er-Schritten; scheitert ein 2er-Schritt, wird der\n     Wert dazwischen geprüft. Minimum und Niedrig werden nicht abgesenkt: Sie wirken bei niedrigem Takt, den die Messung\n     unter Last nicht erfasst; tiefere Werte dort brächten nur Risiko im Leerlauf."
            : "Taktbereich für Taktbereich (Minimum, Niedrig, Mittel, Hoch,\n     Maximum) je Runde einen Punkt tiefer, bis zum ersten Fehler.";
        var between = Step < 2 ? "" : string.Create(inv, $"\n     Liegt zwischen dem Fehlerwert und dem letzten bestandenen Wert noch ein ungeprüfter Wert (bei {Step}er-Schritten: 1 Punkt\n     über dem Fehlerwert), wird er in der nächsten Runde geprüft. Er gilt nur, wenn er selbst besteht.");
        var platform = !PlatformPhases ? "  6." : string.Create(inv, $"""
              6. Phase 2, Curve Shaper: Eingangstest ({Minutes:0.#} min), dann {shaperWalk}
                 Für alle drei Temperaturstufen gleich, höchstens bis -50. Ein Bereich endet auch, wenn {GainWindow} Schritte in Folge
                 weniger als {threshold} Gewinn messen (Takt unter schwerer Last auf 2 Kernen, Mittel aller Kerne); die Schritte ohne
                 Gewinn werden dann zurückgenommen. CO bleibt unverändert.
                 Anhebungsversuch, nur wenn ein Kern in Phase 1 an einem Einfrieren gescheitert ist (nicht an einem Rechenfehler):
                 Nach dem Eingangstest werden Minimum und Niedrig um 3 Punkte angehoben und diese Kerne mit dem Wert getestet, bei
                 dem sie eingefroren sind. Besteht der Test nicht, wird zurückgestellt und dasselbe mit dem Taktbereich Maximum
                 versucht (höchstens +3). Behalten wird ein Versuch nur, wenn der Test besteht und der Takt nicht messbar sinkt;
                 sonst bleibt alles beim Ergebnis der Phase 1. Nimmt die CPU den angehobenen Wert nicht an, wird der Versuch
                 übersprungen und im Bericht genannt. Das sind höchstens 2 zusätzliche Tests, in denen der Rechner einfrieren kann.
                 Ab hier enthält jeder Test am Ende eine Leerlaufphase ({Minutes * 0.2 * 60:0} s, in der Schlussprüfung {FinalMinutes * 0.25:0.#} min): Leerlauf, alle
                 15 s wird ein Kern kurz geweckt. Friert der Rechner in dieser Phase ein, werden nach dem Fortsetzen zuerst die
                 Taktbereiche Minimum und Niedrig um 3 Punkte angehoben (mehr Spannung bei niedrigem Takt) und derselbe Test läuft
                 erneut. Obergrenze: +15, und nie höher, als dass Curve Shaper plus CO bei jedem Kern höchstens 0 ergibt. Ist das
                 ausgeschöpft, gehen alle CO-Werte einen Punkt zurück (höchstens 3 mal); danach gilt die Regel des jeweiligen Tests.
                 Nimmt die CPU die Anhebung nicht an, geht stattdessen sofort CO auf allen Kernen einen Punkt zurück.
                 Unklare Ergebnisse (Lastprogramm hängt wiederholt, Hilfsprogramm oder Messung versagt wiederholt) ändern keinen
                 Wert: Der Lauf wird unterbrochen, nennt den Grund und lässt sich mit Menüpunkt 3 fortsetzen.
                 Besteht der Eingangstest nicht, geht der betroffene Kern einen CO-Punkt zurück, ohne eindeutigen Kern alle
                 abgesenkten; dann läuft er erneut, notfalls bis CO 0. Der Anhebungsversuch entfällt in diesem Fall.
              7. Phase 3, Taktgrenze: in Schritten von 25 MHz über den gelesenen Wert, höchstens +200 MHz. Ein Schritt wird nur
                 übernommen, wenn der Test besteht UND der Takt unter leichter Last in mindestens einem CCD im Mittel um
                 mindestens {threshold} steigt. Rechenfehler an genau einem Kern: dessen CO einen Punkt zurück (höchstens 2 je Schritt),
                 gleicher Schritt erneut. Der Bericht nennt je CCD den Takt vor und nach Phase 3 und seinen Abstand zur Taktgrenze;
                 liegt ein CCD weit darunter (bei X3D-Prozessoren kann das CCD mit V-Cache deutlich unter der Grenze bleiben), kann die Anhebung dort nichts bewirken.
              8. Schlussprüfung des Gesamtergebnisses über {FinalMinutes:0.#} min. Besteht sie nicht, geht erst die Taktgrenze, dann der
                 Curve Shaper schrittweise zurück, zuletzt CO, und die Prüfung wird wiederholt, so oft wie nötig.
              9.
            """).TrimEnd('\n', '\r');
        var platformTime = !PlatformPhases ? "" : string.Create(inv, $"""
            Phasen 2 und 3: Obergrenze ohne Fehler und ohne Abbruch nach Gewinn: {PlatformTests.Max} Tests. Schreibbar in diesen Phasen: Curve Shaper -50 bis 0
            (Minimum und Niedrig bis +15, Maximum nur im Anhebungsversuch bis +3), Taktgrenze 5750 bis 5950 MHz, CO nur zwischen dem
            Ergebnis der Phase 1 und 0; einzige Ausnahme sind die Kerne des Anhebungsversuchs mit ihrem in Phase 1 eingefrorenen Wert.

            """);
        var prelude = Cores.Length * 3 * MappingStepSeconds / 60.0 + (MeasureScatter ? measureSeconds / 60.0 : 0);
        // Eine Schätzung der Gesamtdauer steht hier bewusst nicht mehr: sie beruhte auf Beispielannahmen und war geraten.
        var total = string.Create(inv, $"Vorlauf (Zuordnung und Messstreuung) rund {prelude:0} min. Der Lauf ist nach einer Unterbrechung fortsetzbar.\n");
        return string.Create(inv, $"""
              1. Vorprüfung: alle 16 Kerne müssen auf CO 0 stehen, WHEA-Protokoll und Sensoren lesbar.
              2. Prüfung der Kernzuordnung über den effektiven Takt: je Kern 3 Lasttests von rund {MappingStepSeconds:0} s (CO 0, Kern auf
                 {MappingProbeOffset}, wieder CO 0), rund {Cores.Length * 3 * MappingStepSeconds / 60.0:F0} Minuten. Ist die Zuordnung nicht bestätigt, beginnt die Suche nicht.
            {scatter.TrimEnd('\n', '\r')}
              3. Startwerte: CCD0 (Kerne 0 bis 7) auf {StartPerCcd[0]}, CCD1 (Kerne 8 bis 15) auf {StartPerCcd[1]}. Sie gelten erst als
                 bestätigt, wenn sie die erste Runde bestanden haben.
              4. Abstieg: Nach jeder bestandenen Runde sinken alle noch offenen Kerne um {Step}, bis sie nicht mehr stabil sind
                 (technische Grenze dieses Laufs: {Floor}).
                 Je Runde ein Test über {Minutes:0.#} min: {load}.
                 Rechenfehler eines an Kerne gebundenen Lastprozesses: Nur diese Kerne kommen in Frage. Ist es genau einer,
                 geht er auf seinen letzten bestandenen Wert zurück; die anderen sinken weiter.{between}
                 Vortest: Vor dem Test der Runde wird jeder abgesenkte Kern einzeln geprüft, alle anderen stehen dabei auf
                 ihrem bestätigten Wert. Der Vortest dauert rund {PretestSeconds / 60.0:0.#} min und fährt schwere Last nacheinander auf jedem Kernpaar
                 mit den Übergängen dazwischen. Friert der Rechner dabei ein, steht der Auslöser fest: nur dieser Kern geht zurück.
                 Ein bestandener Vortest bestätigt nichts; jeder Wert gilt erst, wenn er den Test der Runde bestanden hat.
                 Fehler ohne Zuordnung im Test der Runde (Einfrieren, Absturz, Hänger, Fehler unter Volllast): Der Auslöser wird durch
                 Halbieren der in dieser Runde abgesenkten Kerne gesucht. Zwischen den Tests stehen nur bestätigte Werte.
                 Die Zahl der Abstürze beendet den Lauf nicht. Er hält nur an, wenn ein bereits bestätigter Stand selbst scheitert.
                 Über Menüpunkt 4 lässt sich die CO-Suche vorzeitig abschließen: Dann gilt der beste Stand, der als Ganzes
                 einen Test bestanden hat, und es folgen Endprüfung und die weiteren Phasen.
                 Leistung: Je Runde wird je Kern der Takt unter schwerer Last in seiner Zweiergruppe gemessen (nur eingeschwungene
                 Messpunkte), dazu der Takt unter leichter Last und der mittlere Takt unter Volllast für den Bericht.
                 {gain}
                 Temperaturgrenze erreicht oder Strg+C: kein Fehler der Werte; der Lauf wird unterbrochen und ist fortsetzbar.
              5. Endprüfung des Gesamtsystems über {FinalMinutes:0.#} min mit den gefundenen Werten. Besteht sie nicht, gehen die
                 betroffenen Kerne einen Punkt zurück und die Endprüfung wird wiederholt, so oft wie nötig.
                 Ohne erkennbaren Auslöser gehen alle abgesenkten Kerne zurück; Schluss ist erst bei CO 0 auf allen Kernen.
                 Für alle Tests gilt: Stürzt der Rechner ab, bevor das Setzen der Testwerte bestätigt ist, gibt es kein
                 Ergebnis und derselbe Test läuft erneut. Erst der dritte solche Absturz in Folge zählt als Fehler.
            {platform} Am Ende stehen alle Kerne wieder auf 0{(PlatformPhases ? ", Curve Shaper und Taktgrenze auf den beim Start gelesenen Werten" : "")}. Das Ergebnis steht im Bericht; ins UEFI überträgst du es selbst.
            Phase 1 nach der Zuordnungsprüfung: je {(Step == 1 ? "Punkt" : Step + " Punkte")} Absenkung eine Runde von {Minutes:0.#} min und davor rund {PretestMinutesPerRound:0} min Vortests
            (je offenem Kern einer), dazu die Endprüfung. Ein Einfrieren kostet zusätzlich einen Neustart von Hand.
            Phase 1 enthält keine Leerlaufphase; der Leerlauf wird ab dem Eingangstest der Phase 2 geprüft.
            {platformTime}{total}
            """);
    }

    private string DescribeShort()
    {
        var steps = Enumerable.Range(1, -Floor / Step).Select(i => (-i * Step).ToString(CultureInfo.InvariantCulture));
        var perCore = -Floor / Step;
        var tests = 2 + perCore * (Cores.Length + 1);
        return string.Create(CultureInfo.InvariantCulture, $"""
              1. Vorprüfung: alle 16 Kerne müssen auf CO 0 stehen, WHEA-Protokoll und Sensoren lesbar.
              2. Prüfung der Kernzuordnung über den effektiven Takt: je Kern 3 Lasttests von rund {MappingStepSeconds:0} s (CO 0, Kern auf
                 {MappingProbeOffset}, wieder CO 0). Ist die Zuordnung nicht bestätigt, beginnt die Suche nicht.
              3. Ausgangstest mit CO 0 unter Volllast, {Minutes:0.#} min.
              4. Suche nur an Kern {Cores[0]} und Kern {Cores[1]}: Stufen {string.Join(", ", steps)}. Je Stufe Einzelkernlast auf dem
                 geänderten Kern, danach ein Kombinationstest unter Volllast, je {Minutes:0.#} min. Nach dem ersten Fehler
                 eines Kerns bleibt dieser auf seiner letzten bestandenen Stufe; es gibt keine Zwischenwerte.
                 Lastform: {(LoadStyle == LoadStyle.Mixed ? "erste Hälfte Dauerlast, zweite Hälfte mehrstufige Lastwechsel (Leerlauf, Teillast, Volllast)" : "Dauerlast")}.
              5. Endvalidierung unter Volllast, {Minutes:0.#} min. Danach stehen alle Kerne wieder auf 0.
            Alle anderen Kerne bleiben durchgehend auf 0. Ohne Fehler sind es {tests} Tests, also rund {tests * Minutes + 6 * MappingSeconds / 60.0 + 5:F0} Minuten.

            """);
    }
}

public sealed record SearchRunFile(DateTime StartedUtc, SearchPlan Plan, string Version);

public sealed record MappingFile(string Status, string? Reason);

/// <summary>Gespeicherte Streuungsmessung eines Laufs samt den Einzelwerten je Wiederholung und Kern.</summary>
public sealed record ScatterFile(ClockScatter Scatter, double?[][] Heavy, double?[][] Light);

public sealed class WallClock(DateTime startUtc, Func<DateTime>? utcNow = null) : IClock
{
    public double NowMinutes => ((utcNow?.Invoke() ?? DateTime.UtcNow) - startUtc).TotalMinutes;
}

/// <summary>
/// Kurzer Suchlauf auf der echten CPU: Vorprüfung, Kernzuordnung, dann die unveränderte Suchlogik mit
/// Checkpoint vor jedem Schreibzugriff. Alles Wesentliche steht vor dem jeweiligen Schritt auf dem
/// Datenträger, damit der Lauf nach einem Einfrieren des Rechners fortgesetzt werden kann.
/// Wie auch immer der Lauf endet: Zum Schluss wird versucht, alle Kerne auf 0 zu stellen, und geprüft, ob das gelang.
/// </summary>
public sealed class SearchRun(string directory, ISmuPort smu, Func<MonitoredLoad> loadFactory, WheaMonitor whea, ISensorSource sensors,
    TextWriter output, string version, Func<DateTime>? utcNow = null, IPlatformPort? platform = null, IRunView? view = null)
{
    private readonly Func<DateTime> _now = utcNow ?? (() => DateTime.UtcNow);

    /// <summary>Nach dem Lauf: ob das Zurückstellen von CO nachgeprüft gelang; null, wenn es nicht versucht oder nicht prüfbar war.</summary>
    public bool? CoRestored { get; private set; }
    /// <summary>Ebenso für Taktgrenze und Curve Shaper.</summary>
    public bool? PlatformRestored { get; private set; }

    public string RunFilePath => Path.Combine(directory, "lauf.json");
    public string MappingFilePath => Path.Combine(directory, "zuordnung.json");
    public string CheckpointPath => Path.Combine(directory, "checkpoint.json");
    public string EventsPath => Path.Combine(directory, "events.jsonl");
    public string ResultPath => Path.Combine(directory, ResultFileName);
    public const string ResultFileName = "ergebnis.json";
    public string TransferSheetPath => Path.Combine(directory, "uebertragung-uefi.txt");
    public string PlatformStartPath => Path.Combine(directory, "plattform-start.json");
    public string PlatformCheckpointPath => Path.Combine(directory, "checkpoint-phasen-2-3.json");
    public string ScatterPath => Path.Combine(directory, "messstreuung.json");

    /// <summary>
    /// Bestimmt die Wiederholstreuung der Taktmessung: dieselbe Messfolge mehrmals, ohne jeden Schreibzugriff.
    /// Null, wenn eine Wiederholung nicht bestanden wurde; dann beginnt die Suche nicht.
    /// </summary>
    private ScatterFile? RunScatter(MonitoredLoad load, int repeats, int coreCount, int coresPerCcd)
    {
        var inv = CultureInfo.InvariantCulture;
        string Row(double?[] v) => string.Join(" ", v.Select(x => x is { } m ? m.ToString("F0", inv).PadLeft(5) : "    -"));
        var heavy = new List<double?[]>();
        var light = new List<double?[]>();
        output.WriteLine();
        output.WriteLine($"Messstreuung der Taktmessung: {repeats} Wiederholungen derselben Messfolge bei unveränderten Werten, ohne Schreibzugriff.");
        for (var r = 0; r < repeats; r++)
        {
            output.WriteLine();
            output.WriteLine($"Wiederholung {r + 1} von {repeats} ...");
            var result = load.RunStages(9501 + r, LoadChangeProfile.MeasurementStages(coreCount, coresPerCcd), suffix: "-streuung");
            if (!result.Observation.IsPass)
            {
                output.WriteLine("Die Messfolge wurde nicht bestanden: " + result.Observation.Kind + (string.IsNullOrEmpty(result.Observation.Detail) ? "" : " (" + result.Observation.Detail + ")"));
                return null;
            }
            heavy.Add(LightLoadClock.PerCore(result.Samples, coreCount, windows: result.Windows));
            light.Add(LightLoadClock.PerCore(result.Samples, coreCount, windows: result.Windows, light: true));
            output.WriteLine("  Takt je Kern in MHz, schwere Last: " + Row(heavy[^1]));
            output.WriteLine("  Takt je Kern in MHz, leichte Last: " + Row(light[^1]));
        }
        return new ScatterFile(ClockScatter.From(heavy, light, coreCount), heavy.ToArray(), light.ToArray());
    }

    /// <returns>true, wenn der Lauf regulär zu Ende ging (Phase Done) und alle Kerne nachweislich auf 0 stehen.</returns>
    /// <summary>Der Stand, den ein vorzeitiger Abschluss übernähme, und der bestätigte Stand daneben; null ohne offene Suche. Liest nur.</summary>
    public static (int[] Keep, int[] Validated, int[] Current, int Trials, int Crashes)? EarlyFinishPreview(string directory)
    {
        var path = Path.Combine(directory, "checkpoint.json");
        if (!File.Exists(path) || new FileCheckpointStore(path).Load() is not { } state) return null;
        if (state.Phase is not (Phase.Search or Phase.Isolation)) return null;
        return (Optimizer.BestPassedVector(state), (int[])state.Validated.Clone(), [.. state.Cores.Select(c => c.Current)], state.TrialsRun, state.SystemCrashes);
    }

    public const string GainRuleFileName = "taktregel.txt";

    /// <summary>Gespeicherte Taktregel eines Laufs: true = aufhören ohne Taktgewinn. Ohne Datei (älterer Lauf): weitersuchen.</summary>
    public static bool StoredStopAtNoGain(string directory)
    {
        var path = Path.Combine(directory, GainRuleFileName);
        try { return File.Exists(path) && File.ReadAllText(path).Trim() == "aufhoeren"; }
        catch (IOException) { return false; }
    }

    public bool Execute(SearchPlan? newPlan, bool finishCoEarly = false, bool? stopAtNoGain = null)
    {
        var resume = newPlan is null;
        SearchRunFile file;
        if (resume)
        {
            if (!File.Exists(RunFilePath)) { output.WriteLine($"Abbruch: In '{directory}' liegt kein begonnener Lauf (lauf.json fehlt)."); return false; }
            file = JsonSerializer.Deserialize<SearchRunFile>(File.ReadAllText(RunFilePath), Json.Options) ?? throw new InvalidDataException("lauf.json ist leer.");
        }
        else
        {
            if (Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any())
            { output.WriteLine($"Abbruch: Der Ordner '{directory}' ist nicht leer."); return false; }
            Directory.CreateDirectory(directory);
            file = new SearchRunFile(_now(), newPlan!, version);
        }
        // Taktregel: ausdrückliche Wahl dieses Starts, sonst die im Lauf gespeicherte, bei einem neuen Lauf die des Plans.
        var stop = stopAtNoGain ?? (resume ? StoredStopAtNoGain(directory) : newPlan!.StopAtNoGain);
        var plan = file.Plan with { StopAtNoGain = stop };
        var errors = plan.Validate();
        if (errors.Count > 0) { output.WriteLine("Abbruch: " + string.Join(" ", errors)); return false; }
        var cfg = plan.ToConfig();
        ScatterFile? scatter = null;
        var zeros = new int[cfg.CoreCount];

        // Vorprüfung, alles nur lesend.
        var offsets = smu.ReadOffsets();
        output.WriteLine("CO-Werte beim Start (gelesen): " + string.Join(",", offsets));
        if (!resume && offsets.Any(v => v != 0))
        { output.WriteLine("Abbruch ohne Schreibzugriff: Ein neuer Lauf beginnt nur mit CO 0 auf allen Kernen."); return false; }
        var probe = whea.AnySince(_now().AddDays(-30));
        if (!probe.Readable) { output.WriteLine("Abbruch ohne Schreibzugriff: Ereignisprotokoll nicht lesbar (" + probe.Error + ")."); return false; }
        double? idle;
        try { idle = SensorMapping.Map(_now(), sensors.Read()).MaxTemperatureC; }
        catch (SensorUnavailableException ex) { output.WriteLine("Abbruch ohne Schreibzugriff: Sensoren nicht lesbar (" + ex.Message + ")."); return false; }
        if (idle is null || idle >= plan.TemperatureLimitC)
        { output.WriteLine("Abbruch ohne Schreibzugriff: keine plausible Temperatur oder schon am Grenzwert."); return false; }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"WHEA-Protokoll lesbar. Sensoren lesbar, {idle:F1} °C vor dem Start; Abbruch ab {plan.TemperatureLimitC:F0} °C."));
        // Taktgrenze und Curve Shaper: immer zuerst lesen, was tatsächlich auf der CPU steht.
        PlatformSettings? platformStart = null;
        if (plan.PlatformPhases)
        {
            if (platform is null) { output.WriteLine("Abbruch ohne Schreibzugriff: kein Zugang zu Taktgrenze und Curve Shaper."); return false; }
            PlatformSettings found;
            try { found = platform.Read(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { output.WriteLine("Abbruch ohne Schreibzugriff: Taktgrenze und Curve Shaper nicht lesbar (" + ex.Message + ")."); return false; }
            output.WriteLine($"Taktgrenze beim Start (gelesen): {found.BoostLimitMHz} MHz; Curve Shaper je Taktbereich: {string.Join(",", found.Shaper)}");
            if (!resume)
            {
                if (found.Shaper.Length != 5 || found.Shaper.Any(v => v is > 0 or < PlatformConfig.HardShaperFloor))
                { output.WriteLine("Abbruch ohne Schreibzugriff: Der Curve Shaper enthält Werte ausserhalb von -50 bis 0; damit beginnt dieser Lauf nicht."); return false; }
                // Der Schreibweg lässt nur 5750 bis 5950 MHz in Schritten von 25 MHz zu. Steht die CPU anders, könnte der
                // Ausgangswert später nicht wiederhergestellt werden: dann gar nicht erst beginnen.
                if (found.BoostLimitMHz is < 5750 or > 5950 || found.BoostLimitMHz % 25 != 0)
                { output.WriteLine($"Abbruch ohne Schreibzugriff: Die Taktgrenze steht auf {found.BoostLimitMHz} MHz. Die Phasen 2 und 3 arbeiten nur mit einem Ausgangswert von 5750 bis 5950 MHz in Schritten von 25 MHz (Ryzen 9 9950X3D: 5750). Möglich bleibt der Suchlauf nur mit CO."); return false; }
                platformStart = found;
                Save(PlatformStartPath, found);
            }
            else
            {
                platformStart = File.Exists(PlatformStartPath) ? JsonSerializer.Deserialize<PlatformSettings>(File.ReadAllText(PlatformStartPath), Json.Options) : null;
                if (platformStart is null) { output.WriteLine("Abbruch ohne Schreibzugriff: plattform-start.json fehlt; der Ausgangszustand ist unbekannt."); return false; }
                var open = File.Exists(PlatformCheckpointPath) ? new FileStateStore<PlatformState>(PlatformCheckpointPath).Load() : null;
                if (open is null)
                {
                    // Phase 1 verändert diese Werte nie. Stehen sie anders als beim Start, stammt das nicht aus diesem Lauf.
                    if (!found.SameAs(platformStart))
                    { output.WriteLine($"Abbruch ohne Schreibzugriff: Taktgrenze oder Curve Shaper stehen anders als beim Start des Laufs ({platformStart.BoostLimitMHz} MHz; {string.Join(",", platformStart.Shaper)})."); return false; }
                }
                else
                {
                    var verdict = PlatformRunner.ClassifyResume(open, offsets, found, 0);
                    output.WriteLine(verdict.Note);
                    if (!verdict.Expected) { output.WriteLine("Abbruch ohne Schreibzugriff. Bitte die Ausgabe weitergeben."); return false; }
                }
            }
        }
        if (!resume) Save(RunFilePath, file);
        File.WriteAllText(Path.Combine(directory, GainRuleFileName), stop ? "aufhoeren" : "weitersuchen");
        output.WriteLine(stop
            ? "Taktregel: aufhören. Ein Kern oder Curve-Shaper-Bereich sinkt nicht weiter, sobald kein Taktgewinn mehr messbar ist."
            : "Taktregel: weitersuchen. Fehlender Taktgewinn beendet die Suche nicht; jeder Kern und Bereich sinkt bis zu seiner Fehlergrenze.");

        var restored = false;
        var platformRestored = !plan.PlatformPhases;
        TunerState? state = null;
        PlatformState? platformState = null;
        PlatformConfig? platformConfig = null;
        MappingFile? mapping = File.Exists(MappingFilePath) ? JsonSerializer.Deserialize<MappingFile>(File.ReadAllText(MappingFilePath), Json.Options) : null;
        try
        {
            if (resume)
            {
                var since = whea.WheaSince(file.StartedUtc);
                output.WriteLine("Fortsetzen eines begonnenen Laufs. WHEA-Ereignisse seit Laufbeginn: " +
                                 (since.Readable ? since.Events!.Count.ToString(CultureInfo.InvariantCulture) : "nicht lesbar"));
                if (mapping is null || mapping.Status == "begonnen")
                {
                    output.WriteLine("Der Lauf wurde während der Prüfung der Kernzuordnung unterbrochen. Er wird nicht fortgesetzt.");
                    output.WriteLine("Falls der Rechner dabei eingefroren ist, ist das ein Befund: bitte die Ausgabe und den Ordner weitergeben.");
                    return false;
                }
                // Fortgesetzt wird nur mit bestätigter Zuordnung. Ein Lauf, dessen Prüfung nicht bestätigt oder abgebrochen
                // endete, hat nie mit der Suche begonnen und darf es auch über das Fortsetzen nicht.
                if (mapping.Status != MappingOutcome.Confirmed.ToString())
                {
                    output.WriteLine("Die Kernzuordnung dieses Laufs ist NICHT bestätigt" + (string.IsNullOrEmpty(mapping.Reason) ? "." : ": " + mapping.Reason));
                    output.WriteLine("Er wird nicht fortgesetzt. Bitte einen neuen Suchlauf starten.");
                    return false;
                }
            }
            else
            {
                Save(MappingFilePath, new MappingFile("begonnen", null));
                view.Safe(v => v.Stage("Vorlauf: Kernzuordnung (setzt je Kern kurz CO)"));
                var result = new CoreMappingCheck(smu, loadFactory(), output, cfg.CoreCount).Run(plan.Cores, plan.MappingProbeOffset, plan.MappingSeconds);
                mapping = new MappingFile(result.Outcome.ToString(), result.Reason);
                Save(MappingFilePath, mapping);
                output.WriteLine();
                if (result.Outcome != MappingOutcome.Confirmed)
                {
                    output.WriteLine("Die Suche beginnt nicht: " + result.Reason);
                    return false;
                }
                output.WriteLine("Kernzuordnung bestätigt.");
            }
            if (plan.MeasureScatter)
            {
                scatter = File.Exists(ScatterPath) ? JsonSerializer.Deserialize<ScatterFile>(File.ReadAllText(ScatterPath), Json.Options) : null;
                if (scatter is null && !File.Exists(CheckpointPath) && offsets.All(v => v == 0))
                {
                    view.Safe(v => v.Stage("Vorlauf: Messstreuung bei CO 0 (ohne Schreiben)"));
                    scatter = RunScatter(loadFactory(), plan.ScatterRepeats, cfg.CoreCount, cfg.CoresPerCcd);
                    if (scatter is null)
                    {
                        output.WriteLine("Die Suche beginnt nicht. Es wurde nichts geschrieben. Ein Fehler bei CO 0 ist ein Befund: bitte die Ausgabe weitergeben.");
                        return false;
                    }
                    Save(ScatterPath, scatter);
                }
                output.WriteLine();
                if (scatter is null)
                {
                    output.WriteLine("Messstreuung: Zu diesem Lauf liegt keine Messung vor. Kein Kern und kein Schritt endet wegen \"kein Gewinn\".");
                    cfg = cfg with { MinGainMHz = 0 };
                }
                else
                {
                    output.WriteLine("Messstreuung und Messschwellen:");
                    foreach (var line in scatter.Scatter.Describe()) output.WriteLine(line);
                    cfg = cfg with { MinGainMHz = scatter.Scatter.CoreGainMHz };
                }
            }
            output.WriteLine("Die Suche beginnt.");
            view.Safe(v => v.Stage("Phase 1: Curve Optimizer je Kern"));

            using var fileLog = new JsonlEventLog(new WallClock(file.StartedUtc, _now), EventsPath);
            IEventLog log = view is null ? fileLog : new ViewingEventLog(fileLog, view);
            var stress = new HardwareStressPort(loadFactory(), output, plan.LoadStyle, cfg.CoreCount, cfg.CoresPerCcd, Path.Combine(directory, "testteil.txt"), view);
            var clock = new WallClock(file.StartedUtc, _now);
            // Ist Phase 1 schon abgeschlossen, liefert der Runner nur ihren gespeicherten Stand zurück.
            state = new TunerRunner(cfg, smu, stress, view is null ? new FileCheckpointStore(CheckpointPath) : new ViewingCheckpointStore(new FileCheckpointStore(CheckpointPath), view), log, clock, stress.InterruptedPart, id => WriteConfirmed(EventsPath, id)).Run(resume: File.Exists(CheckpointPath), finishEarly: finishCoEarly);
            if (state.EarlyFinishNote is not null) output.WriteLine(state.EarlyFinishNote);
            if (plan.PlatformPhases && state.Phase == Phase.Done && state.FinalOffsets is { } phaseOne)
            {
                output.WriteLine();
                output.WriteLine("Phase 1 abgeschlossen. Es folgen Phase 2 (Curve Shaper) und Phase 3 (Taktgrenze).");
                output.WriteLine("  Ausgangspunkt CO je Kern: " + string.Join(",", phaseOne));
                platformConfig = plan.ToPlatformConfig(phaseOne, state.NextTrialId);
                if (plan.MeasureScatter)
                    platformConfig = platformConfig with { MinGainMHz = scatter?.Scatter.MeanGainMHz ?? 0, BoostMinGainMHz = scatter?.Scatter.CcdTopGainMHz ?? 0 };
                // Kerne, die in Phase 1 nur durch ein Einfrieren gebremst wurden, bekommen einen Anhebungsversuch.
                var lift = PlatformLift.From(state, phaseOne);
                var existing = File.Exists(PlatformCheckpointPath) ? new FileStateStore<PlatformState>(PlatformCheckpointPath).Load() : null;
                if (lift is not null && existing is not null && existing.ConfigHash == platformConfig.Hash())
                    output.WriteLine("  Die Phasen 2 und 3 wurden mit einer älteren Version begonnen; sie laufen ohne den Anhebungsversuch des Curve Shapers weiter.");
                else if (lift is not null)
                {
                    platformConfig = platformConfig with { Lift = lift };
                    output.WriteLine("  Anhebungsversuch des Curve Shapers für " + string.Join(", ", lift.Cores.Select(c => $"Kern {c} (in Phase 1 bei {lift.ProbeCo[c]} eingefroren)")) + ".");
                }
                view.Safe(v => v.Stage("Phasen 2 und 3: Curve Shaper und Taktgrenze"));
                IStateStore<PlatformState> platformStore = new FileStateStore<PlatformState>(PlatformCheckpointPath);
                if (view is not null) platformStore = new ViewingPlatformStore(platformStore, view);
                platformState = new PlatformRunner(platformConfig, smu, new AnnouncingPlatformPort(platform!, output), stress,
                    platformStore, log, clock, stress.InterruptedPart, id => WriteConfirmed(EventsPath, id)).Run(resume: File.Exists(PlatformCheckpointPath));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            output.WriteLine();
            output.WriteLine($"Der Lauf wurde durch einen Fehler beendet: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            // Unabhängig vom Ausgang: alle Kerne auf 0 und nachprüfen.
            try
            {
                smu.WriteOffsets(zeros);
                var end = smu.ReadOffsets();
                restored = end.SequenceEqual(zeros);
                CoRestored = restored;
                output.WriteLine();
                output.WriteLine("CO-Werte am Ende (gelesen):    " + string.Join(",", end));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                output.WriteLine("CO-Werte am Ende nicht prüfbar: " + ex.Message);
            }
            output.WriteLine(restored
                ? "Alle Kerne stehen auf 0."
                : "ACHTUNG: Es ist nicht nachgewiesen, dass alle Kerne auf 0 stehen. Abhilfe: PC ausschalten und neu starten.");
            if (plan.PlatformPhases && platformStart is not null)
            {
                // Ebenso unabhängig vom Ausgang: Taktgrenze und Curve Shaper auf die beim Start gelesenen Werte und nachprüfen.
                try
                {
                    platform!.Write(platformStart);
                    var end = platform.Read();
                    platformRestored = end.SameAs(platformStart);
                    PlatformRestored = platformRestored;
                    output.WriteLine($"Taktgrenze am Ende (gelesen): {end.BoostLimitMHz} MHz; Curve Shaper je Taktbereich: {string.Join(",", end.Shaper)}");
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    output.WriteLine("Taktgrenze und Curve Shaper am Ende nicht prüfbar: " + ex.Message);
                }
                output.WriteLine(platformRestored
                    ? "Taktgrenze und Curve Shaper stehen auf den Werten vom Start."
                    : "ACHTUNG: Es ist nicht nachgewiesen, dass Taktgrenze und Curve Shaper auf den Werten vom Start stehen. Keinen Lasttest starten; PC ausschalten, einschalten und \"zen-read --start ja\" ausführen.");
            }
        }

        if (state is null) return false;
        if (scatter is not null)
        {
            output.WriteLine();
            output.WriteLine("Messstreuung und Messschwellen dieses Laufs:");
            foreach (var line in scatter.Scatter.Describe()) output.WriteLine(line);
        }
        output.WriteLine();
        output.Write(Report.Text(cfg, state, plan.Descent
            ? "Abstiegssuche auf der echten CPU. Die Werte gelten nur für die Einstellungen dieses Laufs (UEFI, Taktgrenze, Curve Shaper, Kühlung)."
            : "Kurzer Suchlauf auf der echten CPU. Die Werte prüfen den Ablauf und sind keine Empfehlung für das UEFI."));
        if (plan.PlatformPhases && platformState is not null && platformConfig is not null)
        {
            output.WriteLine();
            output.Write(PlatformReport.Render(platformState, platformConfig, ZenReadout.Tiers));
        }
        else if (plan.PlatformPhases)
        {
            output.WriteLine();
            output.WriteLine("Die Phasen 2 und 3 haben nicht begonnen, weil Phase 1 nicht regulär abgeschlossen ist.");
        }
        output.WriteLine();
        output.Write(FailureOverview.Render(state, platformState));
        if (plan.Descent)
        {
            // Das Blatt zum Übertragen: eigene Datei, bei jedem Aufruf neu aus dem gespeicherten Stand erzeugt.
            var sheet = TransferSheet.Render(cfg, state, platformState, plan.PlatformPhases, version, _now().ToLocalTime());
            try
            {
                if (TransferSheet.Result(cfg, state, platformState, plan.PlatformPhases, version, _now()) is { } result) Save(ResultPath, result);
                File.WriteAllText(TransferSheetPath, sheet);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { output.WriteLine("Hinweis: Übertragungsblatt konnte nicht gespeichert werden: " + ex.Message); }
            output.WriteLine();
            output.Write(sheet);
            output.WriteLine();
            output.WriteLine("Dieses Blatt liegt als Datei vor: " + TransferSheetPath);
        }
        if (!plan.PlatformPhases) return state.Phase == Phase.Done && restored;
        return platformState?.Phase == PlatformPhase.Done && restored && platformRestored;
    }

    /// <summary>
    /// Ob laut Ereignisprotokoll die Werte dieses Tests gesetzt und durch Zurücklesen bestätigt wurden; null ohne lesbares
    /// Protokoll. Gebraucht nur für Läufe, die mit einer Version vor 0.29.0 unterbrochen wurden. Liest nur.
    /// </summary>
    public static bool? WriteConfirmed(string eventsPath, int trial)
    {
        try
        {
            // Das Protokoll ist währenddessen zum Schreiben offen.
            using var reader = new StreamReader(new FileStream(eventsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            var current = false;
            var confirmed = false;
            while (reader.ReadLine() is { } line)
            {
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var type = doc.RootElement.GetProperty("type").GetString();
                    var data = doc.RootElement.GetProperty("data");
                    if (type is "trial_started" or "platform_trial_started")
                    {
                        current = data.GetProperty("trial").GetInt32() == trial;
                        if (current) confirmed = false;
                    }
                    else if (current && type is "smu_write" or "platform_write")
                        confirmed |= data.GetProperty("purpose").GetString() == "trial" && data.GetProperty("ok").GetBoolean();
                }
                catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { /* beim Absturz abgerissene Zeile: bestätigt nichts */ }
            }
            return confirmed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static void Save(string path, object value)
    {
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(JsonSerializer.SerializeToUtf8Bytes(value, Json.Options));
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }
}

/// <summary>Schreibt vor jedem Test in die Ausgabe, welche Taktgrenze und welcher Curve Shaper gesetzt werden.</summary>
public sealed class AnnouncingPlatformPort(IPlatformPort inner, TextWriter output) : IPlatformPort
{
    private PlatformSettings? _last;

    public PlatformSettings Read() => inner.Read();

    public void Write(PlatformSettings settings)
    {
        if (_last is null || !_last.SameAs(settings))
            output.WriteLine($"  Taktgrenze {settings.BoostLimitMHz} MHz, Curve Shaper je Taktbereich {string.Join(",", settings.Shaper)}");
        _last = settings;
        inner.Write(settings);
    }
}
