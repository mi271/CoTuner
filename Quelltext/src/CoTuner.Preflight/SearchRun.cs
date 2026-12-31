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
    private static readonly int[] ShortOffsets = [-5, -10, -15, -20];

    public bool Descent { get; init; }
    public int[] Cores { get; init; } = [0, 8];
    /// <summary>
    /// Aufbau des Prozessors, für den der Plan gilt: Anzahl der CCDs und Kerne je CCD. Läufe bis 0.33.0 nennen ihn nicht; für sie
    /// gilt die damals feste Vorgabe (2 CCDs mit je 8 Kernen).
    /// </summary>
    public int CcdCount { get; init; } = 2;
    public int CoresPerCcd { get; init; } = 8;
    [System.Text.Json.Serialization.JsonIgnore] public int CoreCount => CcdCount * CoresPerCcd;
    /// <summary>Nur Abstieg: Startwert je CCD (Index 0 = CCD0).</summary>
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
        FirstTrialId = firstTrialId, CcdCount = CcdCount,
        StartCo = phaseOneResult, CoReference = 0, ShaperStep = Step >= 2 ? 2 : 1, ShaperFirstStep = 1, ShaperFirstRegion = Step >= 2 ? PlatformConfig.IdleRegions : 0,
        GainWindow = GainWindow, ShaperFloor = PlatformConfig.HardShaperFloor,
        BoostStepMHz = 25, MaxBoostRaiseMHz = PlatformConfig.HardMaxBoostRaiseMHz,
        Minutes = Minutes, FinalMinutes = FinalMinutes, MinGainMHz = MinGainMHz, MaxSystemCrashes = 20, NoCrashLimit = true, NoFinalRelaxationLimit = true, PauseWhenUnclear = true, NoGainStop = !StopAtNoGain,
        // Verfahren ab 0.30.0: Endprüfung hier, bei Fehlern erst Curve Shaper anheben, dann CO zurück. Kein Absenken über den Curve Shaper.
        Stabilize = true, CoFloor = Floor,
        IdleMinutes = Math.Round(Minutes * 0.2, 2), FinalIdleMinutes = Math.Round(FinalMinutes * 0.25, 2),
    };

    public static SearchPlan ForDescent(int startCcd0, int startCcd1, int floor) => ForDescent([startCcd0, startCcd1], floor, CpuLayout.Default);

    /// <summary>Abstiegssuche über alle Kerne des genannten Aufbaus; je CCD ein Startwert.</summary>
    public static SearchPlan ForDescent(int[] startPerCcd, int floor, CpuLayout layout) => new()
    {
        Descent = true, CcdCount = layout.CcdCount, CoresPerCcd = layout.CoresPerCcd, Cores = Enumerable.Range(0, layout.CoreCount).ToArray(), StartPerCcd = startPerCcd, Floor = floor, Step = 2,
        Minutes = 12, FinalMinutes = 60, MinGainMHz = 5, MeasureScatter = true, MappingSeconds = 30, MappingProbeOffset = Math.Max(-10, floor), LoadStyle = LoadStyle.Mixed,
    };

    public IReadOnlyList<string> Validate()
    {
        var e = new List<string>();
        if (!new CpuLayout(CcdCount, CoresPerCcd, 2).IsSupported || CoreCount - 1 > SmuSingleCoreWriter.MaxCore)
        { e.Add("Aufbau des Prozessors: unterstützt sind 1 oder 2 CCDs mit je 6 oder 8 Kernen."); return e; }
        if (Descent)
        {
            if (Cores.Length == 0 || Cores.Distinct().Count() != Cores.Length || Cores.Any(c => c < 0 || c >= CoreCount))
                e.Add($"Kerne: jeder höchstens einmal, im Bereich 0 bis {CoreCount - 1}.");
            if (Floor is < SmuSingleCoreWriter.HardFloor or > -1) e.Add($"Die Untergrenze muss zwischen {SmuSingleCoreWriter.HardFloor} und -1 liegen.");
            if (StartPerCcd.Length != CcdCount || StartPerCcd.Any(v => v > 0 || v < Floor)) e.Add("Je CCD ein Startwert zwischen der Untergrenze und 0.");
            if (Step is < 1 or > 5) e.Add("Schrittweite 1 bis 5.");
            if (MappingProbeOffset > -5 || MappingProbeOffset < Math.Max(Floor, -15)) e.Add("Der Prüfwert der Zuordnung muss zwischen -15 und -5 liegen und nicht unter der Untergrenze (Untergrenze also höchstens -5).");
            if (Minutes is < 2 or > 120) e.Add("Dauer je Runde: 2 bis 120 Minuten.");
            if (MinGainMHz is < 0 or > 500) e.Add("Mindestgewinn: 0 bis 500 MHz.");
            if (ScatterRepeats is < 2 or > 6) e.Add("Wiederholungen der Streuungsmessung: 2 bis 6.");
            if (MeasureScatter && LoadStyle != LoadStyle.Mixed) e.Add("Die Streuungsmessung setzt Wechsellast voraus.");
            if (FinalMinutes is < 2 or > 720) e.Add("Dauer der Endprüfung: 2 bis 720 Minuten.");
            if (PlatformPhases && LoadStyle != LoadStyle.Mixed) e.Add("Endprüfung und Stabilisieren setzen Wechsellast voraus (sonst fehlt die Taktmessung bei geringer Last).");
        }
        else if (PlatformPhases) e.Add("Endprüfung und Stabilisieren gibt es nur mit der Abstiegssuche.");
        else
        {
            var shortCores = new CpuLayout(CcdCount, CoresPerCcd, 2).ProbeCores;
            if (Cores.Length != 2 || Cores.Distinct().Count() != 2 || Cores.Any(c => !shortCores.Contains(c)))
                e.Add($"Der kurze Lauf umfasst genau die Kerne {shortCores[0]} und {shortCores[1]}.");
            if (Step != 5) e.Add("Der kurze Lauf verwendet 5er-Schritte.");
            if (!ShortOffsets.Contains(Floor)) e.Add("Die Untergrenze muss -5, -10, -15 oder -20 sein.");
            if (!ShortOffsets.Contains(MappingProbeOffset) || MappingProbeOffset < Floor) e.Add("Der Prüfwert der Zuordnung muss im Bereich des Laufs und nicht unter der Untergrenze liegen.");
            if (Minutes is < 1 or > 6) e.Add("Dauer je Test: 1 bis 6 Minuten.");
        }
        if (LoadStyle == LoadStyle.Mixed && Minutes < 2) e.Add("Mit Wechsellast mindestens 2 Minuten je Test.");
        if (MappingSeconds is < 30 or > 120) e.Add("Dauer je Zuordnungsphase: 30 bis 120 s.");
        if (TemperatureLimitC is < 70 or > 100) e.Add("Temperaturgrenze außerhalb 70..100.");
        return e;
    }

    /// <summary>Dauer der Vorprüfung unter Last bei CO 0 in Minuten: vier Fünftel Lastwechsel, ein Fünftel Leerlauf.</summary>
    public const int PrecheckMinutes = 10;

    /// <summary>Geplante Dauer eines Vortests: schwere Last nacheinander auf jedem Kernpaar, je 12 s und 1 s Pause.</summary>
    public static int PretestSeconds => PretestSecondsFor(16, 8);
    public static int PretestSecondsFor(int coreCount, int coresPerCcd) => LoadChangeProfile.NominalSeconds(LoadChangeProfile.PretestStages(coreCount, coresPerCcd, wakeCore: 0));
    [System.Text.Json.Serialization.JsonIgnore] public int PlanPretestSeconds => PretestSecondsFor(CoreCount, CoresPerCcd);
    [System.Text.Json.Serialization.JsonIgnore] private int MeasurementSeconds => LoadChangeProfile.NominalSeconds(LoadChangeProfile.MeasurementStages(CoreCount, CoresPerCcd));

    public TunerConfig ToConfig() => Descent
        ? new()
        {
            CoreCount = CoreCount, CoresPerCcd = CoresPerCcd, ReferenceOffset = 0, FloorOffset = Floor, CoarseStep = Step, Mode = SearchMode.Descent,
            StartOffsetPerCcd = StartPerCcd, SafetyMargin = 0, MinGainMHz = MinGainMHz, GainWindow = GainWindow, TunedCores = Cores.Length == CoreCount ? [] : Cores,
            BaselineMinutes = Minutes, PerCoreMinutes = Minutes, ComboMinutes = Minutes, FinalValidationMinutes = FinalMinutes,
            MaxTrials = 2000, MaxRuntimeHours = 96, MaxSystemCrashes = 20, MaxFailuresPerCore = 8,
            // Keine Absturzgrenze und keine Grenze der Rücknahmen in der Endprüfung. Die Zahlenwerte bleiben nur stehen, damit ältere Läufe fortsetzbar sind.
            NoCrashLimit = true, NoFinalRelaxationLimit = true, PauseWhenUnclear = true,
            // Mit Curve Shaper läuft die Endprüfung nach der CO-Suche in dem Teil, der ihn setzen darf.
            SkipFinalValidation = PlatformPhases,
            // Kerne einzeln kurz vortesten, damit ein Einfrieren sofort einem Kern zuzuordnen ist.
            SingleCorePretest = true, NoGainStop = !StopAtNoGain, PretestMinutes = PlanPretestSeconds / 60.0,
        }
        : new()
        {
            CoreCount = CoreCount, CoresPerCcd = CoresPerCcd, ReferenceOffset = 0, FloorOffset = Floor, CoarseStep = Step,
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
    [System.Text.Json.Serialization.JsonIgnore] public double PretestMinutesPerRound => Cores.Length * PlanPretestSeconds / 60.0;

    public PlanOverview Overview()
    {
        var inv = CultureInfo.InvariantCulture;
        var mapping = Cores.Length * 3 * MappingStepSeconds / 60.0;
        var scatter = MeasureScatter ? ScatterRepeats * MeasurementSeconds / 60.0 : 0;
        static string H(double hours) => hours.ToString("0.0", CultureInfo.InvariantCulture).Replace('.', ',');
        var steps = new List<PlanStep>
        {
            new("Vorprüfung", "CO 0, Sensoren; auf Wunsch 10 min Last", "1 bis 11 min", false),
            new("Kernzuordnung", string.Create(inv, $"je Kern 3 Lasttests, einmal mit CO {MappingProbeOffset}"), string.Create(inv, $"rund {mapping:0} min"), true),
        };
        if (MeasureScatter) steps.Add(new("Messstreuung", string.Create(inv, $"{ScatterRepeats} gleiche Messungen bei CO 0"), string.Create(inv, $"rund {scatter:0} min"), false));
        var search = ExampleRounds * (Minutes + PretestMinutesPerRound);
        steps.Add(new("CO-Suche", string.Create(inv, $"je Runde {Step} tiefer, Vortest, voller Test"), $"rund {H((search + (PlatformPhases ? 0 : FinalMinutes)) / 60)} h", true));
        if (PlatformPhases)
        {
            steps.Add(new("Endprüfung", string.Create(inv, $"alle Werte gemeinsam {FinalMinutes:0.#} min, mit Leerlauf"), string.Create(inv, $"{FinalMinutes:0.#} min"), true));
            steps.Add(new("Stabilisieren", "nach Absturz: Shaper anheben, CO zurück", "je Versuch bis 60 min", true));
            steps.Add(new("Danach wählbar", "CO tiefer, Taktgrenze (Menüpunkt 3)", "nur auf Wunsch", true));
        }
        var prelude = mapping + scatter;
        var low = prelude + search + FinalMinutes;
        return new PlanOverview(steps, low / 60, null);
    }

    /// <summary>"CCD0 (Kerne 0 bis 7) auf -20, CCD1 (Kerne 8 bis 15) auf -20".</summary>
    [System.Text.Json.Serialization.JsonIgnore] private string StartText => string.Join(", ", StartPerCcd.Select((v, ccd) =>
        string.Create(CultureInfo.InvariantCulture, $"CCD{ccd} (Kerne {ccd * CoresPerCcd} bis {(ccd + 1) * CoresPerCcd - 1}) auf {v}")));

    /// <summary>Teillaststufen der Treppe als Text, zum Beispiel "1, 2, 4 und 8 Kernen" (ohne die Volllast am Ende).</summary>
    [System.Text.Json.Serialization.JsonIgnore] private string PartialLevels
    {
        get
        {
            var stair = LoadChangeProfile.StairText(CoreCount, CoresPerCcd).Split('-');
            var up = stair.Take(stair.Length - 1).ToArray();
            return up.Length <= 1 ? string.Join("", up) + " Kernen" : string.Join(", ", up.Take(up.Length - 1)) + " und " + up[^1] + " Kernen";
        }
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
        var measureSeconds = ScatterRepeats * MeasurementSeconds;
        var scatter = !MeasureScatter ? "" : string.Create(inv, $"""
                 Danach Messstreuung, ohne Schreibzugriff: {ScatterRepeats} mal dieselbe Messfolge bei CO 0 (jedes Kernpaar {LoadChangeProfile.MeasureSeconds} s unter schwerer und
                 {LoadChangeProfile.LightSeconds} s unter leichter Last), rund {measureSeconds / 60.0:F0} Minuten. Aus der Streuung zwischen den Wiederholungen folgt die Messschwelle:
                 Ein Taktgewinn zählt erst ab dem Dreifachen der Streuung, mindestens {ClockScatter.FloorMHz:0} MHz. Läge die Schwelle über {ClockScatter.MaxUsableMHz:0} MHz, kann die
                 Messung Gewinn und Zufall nicht trennen; dann endet kein Kern und kein Schritt wegen "kein Gewinn".

            """);
        var (warm, change, steady) = HardwareStressPort.Split((int)Math.Round(Minutes * 60));
        var load = LoadStyle == LoadStyle.Mixed
            ? string.Create(inv, $"{warm / 60.0:0.#} min Aufwärmen unter Volllast, {change / 60.0:0.#} min Lastwechsel (Kernpaare unter schwerer Last,\n     dieselben Paare unter leichter Last mit hohem Takt, dann Teillast auf {PartialLevels}, Volllast und Sprünge),\n     zuletzt {steady / 60.0:0.#} min Volllast. Der Lastwechsel steht vorn, weil Abstürze erfahrungsgemäß dort auftreten")
            : "Volllast auf allen Kernen";
        var between = Step < 2 ? "" : string.Create(inv, $"\n     Liegt zwischen dem Fehlerwert und dem letzten bestandenen Wert noch ein ungeprüfter Wert (bei {Step}er-Schritten: 1 Punkt\n     über dem Fehlerwert), wird er in der nächsten Runde geprüft. Er gilt nur, wenn er selbst besteht.");
        var (finalWarm, finalChange, finalSteady) = HardwareStressPort.Split((int)Math.Round(FinalMinutes * 0.75 * 60));
        var coFinal = PlatformPhases ? "" : string.Create(inv, $"""

              5. Endprüfung aller Kerne gemeinsam über {FinalMinutes:0.#} min mit den gefundenen Werten. Besteht sie nicht, gehen die
                 betroffenen Kerne einen Punkt zurück und die Endprüfung wird wiederholt, so oft wie nötig.
                 Ohne erkennbaren Auslöser gehen alle abgesenkten Kerne zurück; Schluss ist erst bei CO 0 auf allen Kernen.
                 Ein Lauf nur mit CO enthält keine Leerlaufphase und kann den Curve Shaper nicht zum Stabilisieren nutzen.
            """).TrimEnd('\n', '\r');
        var platform = !PlatformPhases ? "  6." : string.Create(inv, $"""
              5. Schritt 2, Endprüfung über {FinalMinutes:0.#} min mit allen gefundenen Werten, Curve Shaper wie beim Start gelesen:
                 {finalWarm / 60.0:0.#} min Aufwärmen, {finalChange / 60.0:0.#} min Lastwechsel, {FinalMinutes * 0.25:0.#} min Leerlauf (alle 15 s wird ein Kern kurz geweckt), {finalSteady / 60.0:0.#} min Volllast.
                 Bestanden: Das Ergebnis wird gespeichert, der Lauf endet. Über Menüpunkt 3 sind danach zwei Folgeschritte
                 wählbar: "CO tiefer versuchen" und "Taktgrenze anheben".
              6. Schritt 3, Stabilisieren, nur wenn die Endprüfung nicht besteht. Je nach Fehlerbild:
                 - Absturz beim Aufwärmen oder im Lastwechsel: Taktbereich Maximum des Curve Shapers +{PlatformConfig.HardTopLiftCeiling / 3}, höchstens bis +{PlatformConfig.HardTopLiftCeiling}.
                   CO bleibt dabei stehen. Ist +{PlatformConfig.HardTopLiftCeiling} erreicht, gehen alle abgesenkten Kerne einen CO-Punkt zurück; Maximum bleibt.
                 - Einfrieren im Leerlauf, während ein Kern geweckt wurde: nur dieser Kern geht einen CO-Punkt zurück.
                 - Einfrieren im Leerlauf ohne erkennbaren Kern: Minimum und Niedrig +3, höchstens bis +15; danach CO zurück.
                 - Absturz unter der Volllast am Ende: alle abgesenkten Kerne einen CO-Punkt zurück.
                 - Rechenfehler: die Kerne des betroffenen Lastprozesses einen CO-Punkt zurück, ohne Zuordnung alle abgesenkten.
                 - Unklares Ergebnis (Lastprogramm hängt wiederholt, Hilfsprogramm oder Messung versagt): nichts ändert sich,
                   der Lauf wird unterbrochen und lässt sich mit Menüpunkt 3 fortsetzen.
                 Nach jeder Änderung läuft die Endprüfung erneut, so oft wie nötig; Schluss ist erst bei CO 0.
                 Curve Shaper plus CO bleibt bei jedem Kern höchstens 0: Kein Kern erhält mehr Spannung als ab Werk (unter der
                 Annahme, dass sich beide Werte addieren). Alle drei Temperaturstufen erhalten denselben Wert.
                 Nimmt die CPU eine Anhebung nicht an (Zurücklesen weicht ab), geht stattdessen CO einen Punkt zurück.
                 Besteht die Endprüfung mit angehobenem Maximum, wird einmal ein Punkt weniger geprüft; besteht auch das,
                 gilt der niedrigere Wert.
              7. Folgeschritt "CO tiefer versuchen" (Menüpunkt 3, nur auf Wunsch): Maximum +{PlatformConfig.HardTopLiftCeiling / 3}, dann alle abgesenkten Kerne
                 je Prüfung einen CO-Punkt tiefer, höchstens {PlatformConfig.MaxDeepenDepth} Punkte unter das Ergebnis der CO-Suche. Scheitert eine Prüfung
                 mit einem Absturz unter wechselnder Last, steigt Maximum noch einmal (bis +{PlatformConfig.HardTopLiftCeiling}) und dieselben Werte laufen erneut.
                 Sonst endet der Schritt; das letzte bestandene Ergebnis bleibt.
              8. Folgeschritt "Taktgrenze anheben" (Menüpunkt 3, nur auf Wunsch): in Schritten von 25 MHz, höchstens +200 MHz,
                 je Schritt ein Test von {Minutes:0.#} min. Ein Schritt bleibt nur, wenn der Test besteht UND der Takt unter leichter Last in
                 mindestens einem CCD um mindestens {threshold} steigt. Danach folgt eine Endprüfung über {FinalMinutes:0.#} min; besteht
                 sie nicht, geht die Taktgrenze schrittweise zurück.
              9.
            """).TrimEnd('\n', '\r');
        var platformTime = !PlatformPhases ? "" : string.Create(inv, $"""
            Schreibbar nach der CO-Suche: Curve Shaper Minimum und Niedrig 0 bis +15, Maximum 0 bis +{PlatformConfig.HardTopLiftCeiling}, Mittel und Hoch
            unverändert; Taktgrenze nur im Folgeschritt, vom gelesenen Ausgangswert bis {PlatformConfig.HardMaxBoostRaiseMHz} MHz darüber und nie über {PlatformConfig.HardBoostCeilingMHz} MHz; CO zwischen dem Ergebnis der CO-Suche und 0, im
            Folgeschritt "CO tiefer versuchen" bis {PlatformConfig.MaxDeepenDepth} Punkte darunter. Jeder gescheiterte Versuch in Schritt 3 kostet bis zu
            {FinalMinutes:0.#} min und einen Neustart von Hand. Nicht geprüft ist, ob der Taktbereich Maximum auf dieser CPU bei hohem Takt
            so wirkt wie angenommen; das zeigt erst der Verlauf.

            """);
        var prelude = Cores.Length * 3 * MappingStepSeconds / 60.0 + (MeasureScatter ? measureSeconds / 60.0 : 0);
        // Eine Schätzung der Gesamtdauer steht hier bewusst nicht mehr: sie beruhte auf Beispielannahmen und war geraten.
        var total = string.Create(inv, $"Vorlauf (Zuordnung und Messstreuung) rund {prelude:0} min. Der Lauf ist nach einer Unterbrechung fortsetzbar.\n");
        return string.Create(inv, $"""
              1. Vorprüfung: alle {CoreCount} Kerne müssen auf CO 0 stehen, WHEA-Protokoll und Sensoren lesbar. Auf Wunsch folgt ein
                 Lasttest von {PrecheckMinutes} min bei CO 0 (Lastwechsel und Leerlauf, ohne Schreibzugriff). Besteht er nicht, liegt die
                 Ursache nicht an CO, und die Suche beginnt nicht. Er findet grobe Probleme, seltene nicht.
              2. Prüfung der Kernzuordnung über den effektiven Takt: je Kern 3 Lasttests von rund {MappingStepSeconds:0} s (CO 0, Kern auf
                 {MappingProbeOffset}, wieder CO 0), rund {Cores.Length * 3 * MappingStepSeconds / 60.0:F0} Minuten. Ist die Zuordnung nicht bestätigt, beginnt die Suche nicht.
            {scatter.TrimEnd('\n', '\r')}
              3. Startwerte: {StartText}. Sie gelten erst als
                 bestätigt, wenn sie die erste Runde bestanden haben.
              4. Abstieg: Nach jeder bestandenen Runde sinken alle noch offenen Kerne um {Step}, bis sie nicht mehr stabil sind
                 (technische Grenze dieses Laufs: {Floor}).
                 Je Runde ein Test über {Minutes:0.#} min: {load}.
                 Rechenfehler eines an Kerne gebundenen Lastprozesses: Nur diese Kerne kommen in Frage. Ist es genau einer,
                 geht er auf seinen letzten bestandenen Wert zurück; die anderen sinken weiter.{between}
                 Vortest: Vor dem Test der Runde wird jeder abgesenkte Kern einzeln geprüft, alle anderen stehen dabei auf
                 ihrem bestätigten Wert. Der Vortest dauert rund {PlanPretestSeconds / 60.0:0.#} min und fährt schwere Last nacheinander auf jedem Kernpaar
                 mit den Übergängen dazwischen; danach wird der geprüfte Kern {LoadChangeProfile.PretestWakes} mal aus der Ruhe geweckt (kurze leichte Last).
                 Friert der Rechner dabei ein, steht der Auslöser fest: nur dieser Kern geht zurück.
                 Ein bestandener Vortest bestätigt nichts; jeder Wert gilt erst, wenn er den Test der Runde bestanden hat.
                 Fehler ohne Zuordnung im Test der Runde (Einfrieren, Absturz, Hänger, Fehler unter Volllast): Der Auslöser wird durch
                 Halbieren der in dieser Runde abgesenkten Kerne gesucht. Zwischen den Tests stehen nur bestätigte Werte.
                 Die Zahl der Abstürze beendet den Lauf nicht. Er hält nur an, wenn ein bereits bestätigter Stand selbst scheitert.
                 Über Menüpunkt 4 lässt sich die CO-Suche vorzeitig abschließen: Dann gilt der beste Stand, der als Ganzes
                 einen Test bestanden hat, und es folgt die Endprüfung.
                 Leistung: Je Runde wird je Kern der Takt unter schwerer Last in seiner Zweiergruppe gemessen (nur eingeschwungene
                 Messpunkte), dazu der Takt unter leichter Last und der mittlere Takt unter Volllast für den Bericht.
                 {gain}
                 Temperaturgrenze erreicht oder Strg+C: kein Fehler der Werte; der Lauf wird unterbrochen und ist fortsetzbar.
                 Für alle Tests gilt: Stürzt der Rechner ab, bevor das Setzen der Testwerte bestätigt ist, gibt es kein
                 Ergebnis und derselbe Test läuft erneut. Erst der dritte solche Absturz in Folge zählt als Fehler.{coFinal}
            {platform} Am Ende stehen alle Kerne wieder auf 0{(PlatformPhases ? ", Curve Shaper und Taktgrenze auf den beim Start gelesenen Werten" : "")}. Das Ergebnis steht im Bericht; ins UEFI überträgst du es selbst.
            CO-Suche nach der Zuordnungsprüfung: je {(Step == 1 ? "Punkt" : Step + " Punkte")} Absenkung eine Runde von {Minutes:0.#} min und davor rund {PretestMinutesPerRound:0} min Vortests
            (je offenem Kern einer). Ein Einfrieren kostet zusätzlich einen Neustart von Hand.
            Die vollen Tests der CO-Suche enthalten keine Leerlaufphase; das Aufwecken aus der Ruhe prüft dort nur der Vortest.
            {platformTime}{total}
            """);
    }

    private string DescribeShort()
    {
        var steps = Enumerable.Range(1, -Floor / Step).Select(i => (-i * Step).ToString(CultureInfo.InvariantCulture));
        var perCore = -Floor / Step;
        var tests = 2 + perCore * (Cores.Length + 1);
        return string.Create(CultureInfo.InvariantCulture, $"""
              1. Vorprüfung: alle {CoreCount} Kerne müssen auf CO 0 stehen, WHEA-Protokoll und Sensoren lesbar.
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

/// <summary>Stand der Vorprüfung unter Last bei CO 0: "begonnen", "bestanden", "nicht bestanden" oder "übersprungen".</summary>
public sealed record PrecheckFile(string Status, string? Detail);

/// <summary>
/// Übernahme des CO-Ergebnisses eines vorhandenen Laufs in einen neuen Lauf. <see cref="SearchEnd"/> ist der Stand am Ende
/// der CO-Suche, <see cref="Start"/> der Stand, mit dem der neue Lauf seine Endprüfung beginnt.
/// </summary>
public sealed record TakeoverPlan(string Source, int[] SearchEnd, int[] Start, int FinalCrashes, int TopLift, int IdleLift, string[] Reasons);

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
    public string PrecheckPath => Path.Combine(directory, "vorpruefung.json");
    public const string TakeoverFileName = "uebernahme.json";

    /// <summary>
    /// Vorprüfung unter Last bei CO 0, ohne Schreibzugriff: Lastwechsel und Leerlauf. Scheitert sie, liegt die Ursache nicht an
    /// den gesuchten Werten. Der Stand steht vorher auf dem Datenträger, damit ein Einfrieren dabei erkennbar bleibt.
    /// </summary>
    private bool RunPrecheck(MonitoredLoad load, int coreCount, int coresPerCcd)
    {
        var seconds = SearchPlan.PrecheckMinutes * 60;
        var idle = seconds / 5;
        Save(PrecheckPath, new PrecheckFile("begonnen", null));
        output.WriteLine();
        output.WriteLine($"Vorprüfung bei CO 0, ohne Schreibzugriff: {(seconds - idle) / 60} min Lastwechsel, {idle / 60} min Leerlauf.");
        var change = load.RunStages(9401, LoadChangeProfile.StagesForAllCores(seconds - idle, coreCount, coresPerCcd), suffix: "-vorpruefung").Observation;
        var result = change.IsPass ? load.RunStages(9402, LoadChangeProfile.IdleStages(idle, coreCount), suffix: "-vorpruefung-leerlauf").Observation : change;
        if (result.Kind == OutcomeKind.ThermalAbort)
        {
            Save(PrecheckPath, new PrecheckFile("abgebrochen", result.Detail));
            output.WriteLine("Die Vorprüfung wurde abgebrochen (Temperaturgrenze oder Strg+C). Die Suche beginnt nicht; es wurde nichts geschrieben.");
            return false;
        }
        Save(PrecheckPath, new PrecheckFile(result.IsPass ? "bestanden" : "nicht bestanden", result.IsPass ? null : $"{result.Kind}: {result.Detail}"));
        if (result.IsPass) { output.WriteLine("Vorprüfung bei CO 0 bestanden."); return true; }
        output.WriteLine($"Die Vorprüfung bei CO 0 ist NICHT bestanden ({result.Kind}{(string.IsNullOrEmpty(result.Detail) ? "" : ": " + result.Detail)}).");
        output.WriteLine("Die Suche beginnt nicht; es wurde nichts geschrieben. Die Ursache liegt nicht am Curve Optimizer, sondern zum Beispiel an RAM, Kühlung oder anderen UEFI-Einstellungen.");
        return false;
    }

    /// <summary>Was Menüpunkt 3 mit dem Lauf in diesem Ordner tun kann.</summary>
    public enum RunSituation { Unreadable, Open, Finished, NeedsTakeover, Halted }

    /// <summary>
    /// Ordnet einen Laufordner ein. NeedsTakeover: Der Lauf hat mit dem Verfahren bis 0.29 schon Endprüfungen oder die
    /// früheren Phasen 2 und 3 begonnen; sein CO-Ergebnis lässt sich in einen neuen Lauf übernehmen. Liest nur.
    /// </summary>
    public static RunSituation Inspect(string directory)
    {
        try
        {
            var coPath = Path.Combine(directory, "checkpoint.json");
            var platformPath = Path.Combine(directory, "checkpoint-phasen-2-3.json");
            var plan = JsonSerializer.Deserialize<SearchRunFile>(File.ReadAllText(Path.Combine(directory, "lauf.json")), Json.Options)?.Plan;
            var co = File.Exists(coPath) ? new FileCheckpointStore(coPath).Load() : null;
            var platform = File.Exists(platformPath) ? new FileStateStore<PlatformState>(platformPath).Load() : null;
            if (plan is null) return RunSituation.Unreadable;
            if (co is null) return RunSituation.Open;
            // Ein übernommener Lauf trägt die Fehler seines Vorgängers als Verlauf mit; er selbst gehört zum neuen Verfahren.
            if (co.TakeoverNote is null && plan.PlatformPhases && co.Phase is not (Phase.Baseline or Phase.Search or Phase.Isolation)
                && (platform is { Procedure: not 2 } || (platform is null && (co.FinalRelaxations > 0 || co.Phase == Phase.FinalValidation || co.Failures.Any(f => f.Test == "Endprüfung")))))
                return RunSituation.NeedsTakeover;
            if (platform is not null)
                return platform.Phase == PlatformPhase.Done && platform.InFlight is null && platform.PausedDetail is null ? RunSituation.Finished
                    : platform.Phase == PlatformPhase.Halted ? RunSituation.Halted : RunSituation.Open;
            if (co.Phase == Phase.Halted) return RunSituation.Halted;
            return co.Phase == Phase.Done && !plan.PlatformPhases ? RunSituation.Finished : RunSituation.Open;
        }
        catch (Exception ex) when (ex is IOException or JsonException or TunerStartException or InvalidDataException or UnauthorizedAccessException) { return RunSituation.Unreadable; }
    }

    /// <summary>Folgeschritte setzen einen Lauf voraus, der Endprüfung und Stabilisieren mit dem Verfahren ab 0.30 abgeschlossen hat.</summary>
    public static bool FollowUpPossible(string directory)
    {
        try
        {
            var path = Path.Combine(directory, "checkpoint-phasen-2-3.json");
            return File.Exists(path) && new FileStateStore<PlatformState>(path).Load() is { Procedure: 2, Phase: PlatformPhase.Done, InFlight: null, PassedCo: not null };
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Kern, der in der letzten Zeile einer Leerlauf-Messdatei als einziger unter Last stand; null = keiner oder nicht lesbar.</summary>
    public static int? WokenCoreAtEnd(string csvPath)
    {
        try
        {
            if (!File.Exists(csvPath)) return null;
            // Die letzte Zeile kann beim Einfrieren abgeschnitten sein: Es zählt die letzte vollständige.
            var lines = File.ReadAllLines(csvPath);
            if (lines.Length < 2) return null;
            var width = lines[0].Split(';').Length;
            var columns = lines.Skip(1).Select(l => l.Split(';')).LastOrDefault(c => c.Length == width);
            if (columns is null || columns.Length < 7) return null;
            var busy = new List<int>();
            foreach (var entry in columns[6].Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var pair = entry.Split('=');
                if (pair.Length == 2 && int.TryParse(pair[0], NumberStyles.None, CultureInfo.InvariantCulture, out var core)
                    && double.TryParse(pair[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var load) && load >= CoreMappingCheck.SteadyLoadPct) busy.Add(core);
            }
            return busy.Count == 1 ? busy[0] : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string JoinAnd(IReadOnlyList<int> values) =>
        values.Count <= 1 ? string.Join("", values) : string.Join(", ", values.Take(values.Count - 1)) + " und " + values[^1];

    /// <summary>
    /// Leitet aus einem vorhandenen Lauf ab, womit ein neuer Lauf seine Endprüfung beginnt. Der Stand am Ende der CO-Suche ist
    /// je Kern der tiefste Wert, der einen vollen Test bestanden hat und über seiner Fehlergrenze liegt. Aus den Abstürzen des
    /// alten Laufs folgt:
    ///  - Endprüfung der CO-Suche mit bestätigt gesetzten Werten abgestürzt: Beginn mit angehobenem Taktbereich Maximum;
    ///  - Einfrieren im Leerlauf, während laut Messdatei genau ein Kern geweckt wurde: Dieser Kern beginnt einen Punkt über dem
    ///    Wert, mit dem er dabei eingefroren ist;
    ///  - Einfrieren im Leerlauf ohne erkennbaren Kern: Beginn mit angehobenem Minimum und Niedrig.
    /// Liest nur. Null mit Begründung, wenn sich der Lauf nicht übernehmen lässt.
    /// </summary>
    public static TakeoverPlan? PlanTakeover(string source, out string? refusal)
    {
        refusal = null;
        var inv = CultureInfo.InvariantCulture;
        try
        {
            var runFile = Path.Combine(source, "lauf.json");
            var plan = File.Exists(runFile) ? JsonSerializer.Deserialize<SearchRunFile>(File.ReadAllText(runFile), Json.Options)?.Plan : null;
            if (plan is null) { refusal = "In diesem Ordner liegt kein Lauf (lauf.json fehlt oder ist leer)."; return null; }
            if (!plan.Descent || !plan.PlatformPhases || !File.Exists(Path.Combine(source, "plattform-start.json")))
            { refusal = "Dieser Lauf wurde ohne Curve Shaper begonnen; für die Endprüfung mit Stabilisieren fehlen seine Ausgangswerte."; return null; }
            var mappingPath = Path.Combine(source, "zuordnung.json");
            var mapping = File.Exists(mappingPath) ? JsonSerializer.Deserialize<MappingFile>(File.ReadAllText(mappingPath), Json.Options) : null;
            if (mapping?.Status != MappingOutcome.Confirmed.ToString()) { refusal = "Die Kernzuordnung dieses Laufs ist nicht bestätigt."; return null; }
            var coPath = Path.Combine(source, "checkpoint.json");
            var co = File.Exists(coPath) ? new FileCheckpointStore(coPath).Load() : null;
            if (co is null) { refusal = "Dieser Lauf hat die CO-Suche nicht begonnen."; return null; }
            if (co.Phase is Phase.Baseline or Phase.Search or Phase.Isolation) { refusal = "Die CO-Suche dieses Laufs ist noch offen. Er lässt sich mit Menüpunkt 3 fortsetzen oder mit Menüpunkt 4 abschließen."; return null; }
            if (co.Phase == Phase.Halted && co.HaltReason != HaltReason.FinalValidationFailed) { refusal = $"Die CO-Suche dieses Laufs wurde angehalten ({co.HaltReason}); sie hat kein Ergebnis."; return null; }

            var searchEnd = co.Cores.OrderBy(c => c.Core).Select(c => Math.Min(c.BestValidPass ?? c.Current, c.Current)).ToArray();
            var start = (int[])searchEnd.Clone();
            var reasons = new List<string>();
            var events = Path.Combine(source, "events.jsonl");
            var finalCrashes = co.Failures.Where(f => f.Test == "Endprüfung" && f.Outcome == OutcomeKind.SystemCrash && !f.NoResult && WriteConfirmed(events, f.Trial) != false).Select(f => f.Trial).ToArray();
            var topLift = finalCrashes.Length > 0 ? new PlatformConfig().TopLiftStep : 0;
            if (finalCrashes.Length > 0)
                reasons.Add($"Maximum {topLift:+0;-0;0}: Die Endprüfung der CO-Suche ist dort {finalCrashes.Length} mal abgestürzt (Test {JoinAnd(finalCrashes)}), ohne Anhebung.");

            var idleUnattributed = 0;
            var platformPath = Path.Combine(source, "checkpoint-phasen-2-3.json");
            var platform = File.Exists(platformPath) ? new FileStateStore<PlatformState>(platformPath).Load() : null;
            if (platform is not null)
            {
                var idleCrashes = platform.History.Where(h => h.Outcome == OutcomeKind.SystemCrash && h.Detail?.Contains("Testteil " + HardwareStressPort.PartIdle, StringComparison.Ordinal) == true)
                    .Select(h => (h.Trial, h.Co)).ToList();
                if (platform.InFlight is { } open && HardwareStressPort.ReadMarker(Path.Combine(source, "testteil.txt"), open.Id) == HardwareStressPort.PartIdle) idleCrashes.Add((open.Id, open.Co));
                // Je Kern ein Eintrag: alle Tests, in denen der Rechner beim Aufwecken dieses Kerns einfror, und der höchste Wert dabei.
                var perCore = new SortedDictionary<int, (List<int> Trials, int Highest)>();
                foreach (var (trial, coThen) in idleCrashes)
                {
                    var woken = WokenCoreAtEnd(Path.Combine(source, string.Create(inv, $"sensoren_test-{trial:D4}-leerlauf.csv")));
                    if (woken is not { } core || core >= start.Length || core >= coThen.Length || coThen[core] >= 0) { idleUnattributed++; continue; }
                    if (!perCore.TryGetValue(core, out var entry)) entry = ([], int.MinValue);
                    entry.Trials.Add(trial);
                    perCore[core] = (entry.Trials, Math.Max(entry.Highest, coThen[core]));
                }
                foreach (var (core, (trials, highest)) in perCore)
                {
                    start[core] = Math.Max(start[core], highest + 1);
                    reasons.Add($"Kern {core}: in Test {JoinAnd(trials)} im Leerlauf eingefroren, als nur er geweckt war (CO {highest}). Startwert deshalb {start[core]}" +
                                (searchEnd[core] < start[core] ? $" statt {searchEnd[core]}." : "."));
                }
            }
            var idleLift = idleUnattributed > 0 ? new PlatformConfig().IdleShaperStep : 0;
            if (idleUnattributed > 0)
                reasons.Add($"Minimum und Niedrig {idleLift:+0;-0;0}: {idleUnattributed} mal im Leerlauf eingefroren, ohne dass ein geweckter Kern erkennbar ist.");
            if (reasons.Count == 0) reasons.Add("Kein Absturz im alten Lauf begründet eine Änderung: Start mit dem Ergebnis der CO-Suche, Curve Shaper wie beim Start gelesen.");
            return new TakeoverPlan(Path.GetFileName(Path.GetFullPath(source).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), searchEnd, start, finalCrashes.Length, topLift, idleLift, [.. reasons]);
        }
        catch (Exception ex) when (ex is IOException or JsonException or TunerStartException or InvalidDataException or UnauthorizedAccessException)
        {
            refusal = "Der Lauf ist nicht lesbar: " + ex.Message;
            return null;
        }
    }

    /// <summary>
    /// Legt aus einem vorhandenen Lauf einen neuen Laufordner an, der mit dessen CO-Ergebnis bei der Endprüfung beginnt. Kopiert
    /// werden nur Plan, Kernzuordnung, Messstreuung, Ausgangswerte und Taktregel; der Stand der CO-Suche wird auf ihr Ende
    /// gesetzt. Am alten Ordner ändert sich nichts. Schreibt nicht auf die CPU.
    /// </summary>
    public static TakeoverPlan TakeOver(string source, string target, string version)
    {
        var plan = PlanTakeover(source, out var refusal) ?? throw new TunerStartException(refusal ?? "Übernahme nicht möglich.");
        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any()) throw new TunerStartException($"Der Ordner '{target}' ist nicht leer.");
        Directory.CreateDirectory(target);
        var file = JsonSerializer.Deserialize<SearchRunFile>(File.ReadAllText(Path.Combine(source, "lauf.json")), Json.Options)!;
        Save(Path.Combine(target, "lauf.json"), file with { Version = version });
        foreach (var name in new[] { "zuordnung.json", "messstreuung.json", "plattform-start.json", GainRuleFileName })
            if (File.Exists(Path.Combine(source, name))) File.Copy(Path.Combine(source, name), Path.Combine(target, name));
        var state = new FileCheckpointStore(Path.Combine(source, "checkpoint.json")).Load()!;
        foreach (var c in state.Cores) c.Current = plan.Start[c.Core];
        state.Validated = (int[])plan.Start.Clone();
        state.FinalOffsets = (int[])plan.Start.Clone();
        state.Phase = Phase.Done;
        state.HaltReason = HaltReason.None;
        state.HaltDetail = null;
        state.PausedDetail = null;
        state.InFlight = null;
        state.InFlightWritten = null;
        state.UnconfirmedStart = null;
        state.TimeoutProbe = null;
        state.Isolation = null;
        state.RoundQueue.Clear();
        state.PrePassed.Clear();
        state.FinalRelaxations = 0;
        state.TakeoverNote = $"CO-Ergebnis übernommen aus dem Lauf {plan.Source}: Stand am Ende der CO-Suche [{string.Join(" ", plan.SearchEnd)}], Beginn mit [{string.Join(" ", plan.Start)}]. " + string.Join(" ", plan.Reasons);
        new FileCheckpointStore(Path.Combine(target, "checkpoint.json")).Save(state);
        Save(Path.Combine(target, TakeoverFileName), plan);
        Save(Path.Combine(target, "vorpruefung.json"), new PrecheckFile("übersprungen", "übernommener Lauf"));
        return plan;
    }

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

    /// <param name="precheck">Neuer Lauf: vorher die Vorprüfung unter Last bei CO 0.</param>
    /// <param name="request">Abgeschlossener Lauf: gewählter Folgeschritt.</param>
    public bool Execute(SearchPlan? newPlan, bool finishCoEarly = false, bool? stopAtNoGain = null, bool precheck = false, PlatformRequest request = PlatformRequest.None)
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
                { output.WriteLine("Abbruch ohne Schreibzugriff: Der Curve Shaper enthält Werte außerhalb von -50 bis 0; damit beginnt dieser Lauf nicht."); return false; }
                // Der Schreibweg lässt nur plausible Werte im 25-MHz-Raster zu, vom Ausgangswert bis 200 MHz darüber. Steht die CPU
                // anders, könnte der Ausgangswert später nicht wiederhergestellt werden: dann gar nicht erst beginnen.
                if (!PlatformConfig.IsBoostStartPlausible(found.BoostLimitMHz))
                { output.WriteLine($"Abbruch ohne Schreibzugriff: Die Taktgrenze steht auf {found.BoostLimitMHz} MHz. Endprüfung und Stabilisieren arbeiten nur mit einem Ausgangswert von {PlatformConfig.HardBoostFloorMHz} bis {PlatformConfig.HardBoostCeilingMHz} MHz in Schritten von {PlatformConfig.BoostGridMHz} MHz. Möglich bleibt der Suchlauf nur mit CO."); return false; }
                platformStart = found;
                Save(PlatformStartPath, found);
            }
            else
            {
                platformStart = File.Exists(PlatformStartPath) ? JsonSerializer.Deserialize<PlatformSettings>(File.ReadAllText(PlatformStartPath), Json.Options) : null;
                if (platformStart is null) { output.WriteLine("Abbruch ohne Schreibzugriff: plattform-start.json fehlt; der Ausgangszustand ist unbekannt."); return false; }
                if (!PlatformConfig.IsBoostStartPlausible(platformStart.BoostLimitMHz)) { output.WriteLine($"Abbruch ohne Schreibzugriff: Der gespeicherte Ausgangswert der Taktgrenze ({platformStart.BoostLimitMHz} MHz) ist nicht plausibel."); return false; }
                var open = File.Exists(PlatformCheckpointPath) ? new FileStateStore<PlatformState>(PlatformCheckpointPath).Load() : null;
                if (open is { Procedure: not 2 })
                {
                    output.WriteLine("Abbruch ohne Schreibzugriff: Dieser Lauf hat Curve Shaper und Taktgrenze mit dem früheren Verfahren (bis 0.29) begonnen.");
                    output.WriteLine("Er wird so nicht fortgesetzt. Menüpunkt 3 bietet an, sein CO-Ergebnis in einen neuen Lauf zu übernehmen (Befehl: tune --uebernehmen letzter).");
                    return false;
                }
                if (request != PlatformRequest.None && open is not { Phase: PlatformPhase.Done, InFlight: null })
                {
                    output.WriteLine("Abbruch ohne Schreibzugriff: Ein Folgeschritt setzt einen abgeschlossenen Lauf voraus. Dieser Lauf ist es nicht; zuerst mit Menüpunkt 3 fortsetzen.");
                    return false;
                }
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
        if (platformStart is not null) platform!.Anchor(platformStart);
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
            if (resume && File.Exists(PrecheckPath) && JsonSerializer.Deserialize<PrecheckFile>(File.ReadAllText(PrecheckPath), Json.Options) is { Status: "begonnen" or "nicht bestanden" or "abgebrochen" } pre)
            {
                output.WriteLine(pre.Status == "begonnen"
                    ? "Dieser Lauf wurde während der Vorprüfung bei CO 0 unterbrochen. War das ein Einfrieren oder Neustart, liegt die Ursache nicht am Curve Optimizer, sondern zum Beispiel an RAM, Kühlung oder anderen UEFI-Einstellungen."
                    : $"Die Vorprüfung bei CO 0 dieses Laufs ist {pre.Status}{(pre.Detail is null ? "" : " (" + pre.Detail + ")")}.");
                output.WriteLine("Er wird nicht fortgesetzt. Es wurde nichts geschrieben. Bitte einen neuen Suchlauf starten (Menüpunkt 2).");
                return false;
            }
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
                if (precheck)
                {
                    view.Safe(v => v.Stage("Vorlauf: Vorprüfung bei CO 0 (ohne Schreiben)"));
                    if (!RunPrecheck(loadFactory(), cfg.CoreCount, cfg.CoresPerCcd)) return false;
                }
                else Save(PrecheckPath, new PrecheckFile("übersprungen", null));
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
            view.Safe(v => v.Stage("Schritt 1: CO-Suche je Kern"));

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
                output.WriteLine(state.TakeoverNote ?? "CO-Suche abgeschlossen. Es folgt die Endprüfung; besteht sie nicht, wird mit dem Curve Shaper stabilisiert.");
                output.WriteLine("  Ausgangspunkt CO je Kern: " + string.Join(",", phaseOne));
                platformConfig = plan.ToPlatformConfig(phaseOne, state.NextTrialId);
                if (plan.MeasureScatter)
                    platformConfig = platformConfig with { MinGainMHz = scatter?.Scatter.MeanGainMHz ?? 0, BoostMinGainMHz = scatter?.Scatter.CcdTopGainMHz ?? 0 };
                var takeoverPath = Path.Combine(directory, TakeoverFileName);
                if (File.Exists(takeoverPath) && JsonSerializer.Deserialize<TakeoverPlan>(File.ReadAllText(takeoverPath), Json.Options) is { } taken)
                    platformConfig = platformConfig with { InitialTopLift = taken.TopLift, InitialIdleLift = taken.IdleLift };
                view.Safe(v => v.Stage(request switch
                {
                    PlatformRequest.Deepen => "Folgeschritt: CO mit dem Curve Shaper tiefer versuchen",
                    PlatformRequest.Boost => "Folgeschritt: Taktgrenze anheben",
                    _ => "Schritt 2 und 3: Endprüfung, bei Bedarf Stabilisieren",
                }));
                IStateStore<PlatformState> platformStore = new FileStateStore<PlatformState>(PlatformCheckpointPath);
                if (view is not null) platformStore = new ViewingPlatformStore(platformStore, view);
                platformState = new PlatformRunner(platformConfig, smu, new AnnouncingPlatformPort(platform!, output), stress,
                    platformStore, log, clock, stress.InterruptedPart, id => WriteConfirmed(EventsPath, id), stress.InterruptedCore).Run(resume: File.Exists(PlatformCheckpointPath), request);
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
        if (CrashSites.Summary(CrashSites.Read(directory)) is { Count: > 0 } siteLines)
        {
            output.WriteLine();
            foreach (var line in siteLines) output.WriteLine(line);
        }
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
            output.WriteLine("Die Endprüfung hat nicht begonnen, weil die CO-Suche nicht regulär abgeschlossen ist.");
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
