using System.Globalization;

namespace CoTuner.Core;

/// <summary>Eine Lastschicht: ein eigener Lastprozess auf festen Kernen, der zu einer Zeit innerhalb der Stufe startet.</summary>
/// <param name="Light">Leichte Last: ein Thread je Kern, Binary ohne AVX, skalarer Test. Zweck: hoher Takt nahe der Taktgrenze.</param>
public sealed record LoadLayer(IReadOnlyList<int> Cores, int StartSecond, int Seconds, string Test, bool Light = false);

/// <summary>Zeitfenster, in dem eine Lastschicht tatsächlich lief; Grundlage der Taktauswertung je Lastart.</summary>
/// <param name="StartUtc">Ab hier gilt die Last als eingeschwungen (Start des Lastprozesses plus Anlaufzeit).</param>
public sealed record LoadWindow(int[] Cores, bool Light, DateTime StartUtc, DateTime EndUtc)
{
    /// <summary>Start des Lastprozesses; ohne Angabe gleich <see cref="StartUtc"/>.</summary>
    public DateTime LaunchUtc { get; init; } = StartUtc;
}

/// <summary>
/// Eine Laststufenfolge: mehrere Schichten auf disjunkten Kernen, die sich zeitlich überlappen. Dadurch
/// ändert sich die Zahl der belasteten Kerne, ohne dass die Last dazwischen auf Leerlauf fällt.
/// </summary>
public sealed record LoadStage(string Label, IReadOnlyList<LoadLayer> Layers, int PauseSeconds)
{
    public int Seconds => Layers.Max(l => l.StartSecond + l.Seconds);

    /// <summary>Anzahl belasteter Kerne im Zeitverlauf, als Text wie "1>2>4>8>16>8>4>2>1".</summary>
    public string Levels()
    {
        var times = Layers.SelectMany(l => new[] { l.StartSecond, l.StartSecond + l.Seconds }).Distinct().OrderBy(t => t).ToList();
        var levels = new List<int>();
        for (var i = 0; i + 1 < times.Count; i++)
        {
            var n = Layers.Where(l => l.StartSecond <= times[i] && times[i] < l.StartSecond + l.Seconds).Sum(l => l.Cores.Count);
            if (levels.Count == 0 || levels[^1] != n) levels.Add(n);
        }
        return string.Join(">", levels);
    }

    public IReadOnlyList<string> Validate(int coreCount)
    {
        var e = new List<string>();
        if (Layers.Count == 0) e.Add("Stufe ohne Schicht.");
        foreach (var l in Layers)
        {
            if (l.Cores.Count == 0 || l.Cores.Any(c => c < 0 || c >= coreCount) || l.Cores.Distinct().Count() != l.Cores.Count) e.Add("Schicht mit ungültigen Kernen.");
            if (l.StartSecond < 0 || l.Seconds < 1) e.Add("Schicht mit ungültiger Zeit.");
        }
        for (var i = 0; i < Layers.Count; i++)
        for (var j = i + 1; j < Layers.Count; j++)
        {
            var (a, b) = (Layers[i], Layers[j]);
            var overlap = a.StartSecond < b.StartSecond + b.Seconds && b.StartSecond < a.StartSecond + a.Seconds;
            if (overlap && a.Cores.Intersect(b.Cores).Any()) e.Add("Gleichzeitige Schichten teilen sich einen Kern.");
        }
        return e;
    }
}

/// <summary>
/// Profile für mehrstufige Lastwechsel. Hintergrund: Instabilität durch Curve Optimizer zeigt sich häufig beim
/// Wechsel zwischen Lastzuständen und bei hohem Takt auf wenigen Kernen, nicht unter Dauerlast. Die Folgen hier sind fest und ohne Zufall, damit ein Lauf wiederholbar ist.
/// ANNAHMEN: y-cruncher schließt Stresstests von wenigen Sekunden sauber ab (bestätigt sind 60 s), und mehrere
/// y-cruncher-Prozesse auf getrennten Kernen laufen gleichzeitig ohne gegenseitige Störung.
/// </summary>
public static class LoadChangeProfile
{
    private static readonly string[] Tests = ["SVT", "N63", "VT3"];

    /// <summary>
    /// Mehrstufige Lastwechsel über alle Kerne, Entwurfsvorgabe: Übergänge zwischen
    /// Leerlauf, Teillaststufen und Volllast in beide Richtungen. Ein Zyklus besteht aus
    ///  0. (zuerst, damit sie auch in kurzen Runden vollständig laufen) Kurzlasten auf Zweiergruppen, siehe 5.;
    ///  1. Treppe: 1, 2, 4, 8 Kerne und so weiter bis alle Kerne, und wieder zurück, ohne Leerlauf dazwischen;
    ///  2. Sprung Leerlauf, Volllast, Leerlauf;
    ///  3. Teillast (4 Kerne), Volllast, Teillast, Leerlauf;
    ///  4. Volllast, Teillast (eine Hälfte der Kerne: bei zwei CCDs ein CCD), Leerlauf;
    ///  5. Kurzlasten auf Zweiergruppen mit kurzen Pausen, bis jeder Kern einmal dran war.
    /// Mit jedem Zyklus rücken die Kerne um eins weiter, damit jeder Kern einmal die erste, allein belastete Stufe ist.
    /// Das Profil teilt die Kerne in zwei gleich große Hälften und bildet die Zweiergruppen aus je einem Kern jeder Hälfte.
    /// Bei zwei CCDs ist eine Hälfte ein CCD (je ein Kern aus jedem CCD), bei einem CCD sind beide Kerne im selben CCD.
    /// Die Treppe ergibt sich aus der Kernzahl: 16 Kerne 1-2-4-8-16, 12 Kerne 1-2-4-8-12, 8 Kerne 1-2-4-8, 6 Kerne 1-2-4-6.
    /// <paramref name="coresPerCcd"/> geht nur in die Prüfung ein, dass der Aufbau aus gleich großen CCDs besteht.
    /// </summary>
    public static IReadOnlyList<LoadStage> StagesForAllCores(int totalSeconds, int coreCount = 16, int coresPerCcd = 8, int step = 10, int rotate = 0, int shift = 0)
    {
        var half = HalfOf(coreCount, coresPerCcd);
        var stages = new List<LoadStage>();
        var used = 0;
        for (var cycle = 0; used < totalSeconds; cycle++)
        {
            int A(int i) => (i + cycle) % half;            // Kern der ersten Hälfte (bei zwei CCDs: CCD0), je Zyklus verschoben
            int B(int i) => half + (i + cycle) % half;     // Kern der zweiten Hälfte (bei zwei CCDs: CCD1)
            var t = Tests[cycle % Tests.Length];
            // Gruppen der Treppe: 1, +1, +2, +4 Kerne, dann der Rest. Bei kleinen Kernzahlen entfallen die leeren Gruppen.
            var groups = new[]
            {
                new[] { A(0) }, new[] { B(0) }, new[] { A(1), B(1) },
                Enumerable.Range(2, Math.Max(0, Math.Min(half, 4) - 2)).Select(A).Concat(Enumerable.Range(2, Math.Max(0, Math.Min(half, 4) - 2)).Select(B)).ToArray(),
                Enumerable.Range(4, Math.Max(0, half - 4)).SelectMany(i => new[] { A(i), B(i) }).ToArray(),
            }.Where(g => g.Length > 0).ToArray();
            var stair = groups.Select((g, j) => new LoadLayer(g, j * step, (2 * (groups.Length - j) - 1) * step, Tests[(cycle + j) % Tests.Length])).ToList();
            var all = Enumerable.Range(0, coreCount).ToArray();
            var four = new[] { A(0), A(1), B(0), B(1) };
            var ccd0 = Enumerable.Range(0, half).ToArray();
            var ccd1 = Enumerable.Range(half, half).ToArray();
            var cycleStages = new List<LoadStage>();
            // Messfolge: jeder Kern einmal je Zyklus in einer Zweiergruppe unter schwerer und einmal unter leichter Last.
            cycleStages.AddRange(MeasurementStages(coreCount, coresPerCcd, cycle, shift));
            // Die vier großen Folgen wechseln je Test und Zyklus die Reihenfolge, damit auch in kurzen Tests jede einmal vorn steht.
            LoadStage[] big =
            [
                new("Treppe auf und ab", stair, 4),
                new("Leerlauf, Volllast, Leerlauf", [new LoadLayer(all, 0, step + 5, t)], 4),
                new("Teillast, Volllast, Teillast", [new LoadLayer(four, 0, 3 * step, t), new LoadLayer(all.Except(four).ToArray(), step, step, Tests[(cycle + 1) % Tests.Length])], 4),
                new("Volllast, Teillast, Leerlauf", [new LoadLayer(cycle % 2 == 0 ? ccd0 : ccd1, 0, 2 * step, t), new LoadLayer(cycle % 2 == 0 ? ccd1 : ccd0, 0, step, Tests[(cycle + 2) % Tests.Length])], 4),
            ];
            for (var b = 0; b < big.Length; b++) cycleStages.Add(big[(b + cycle + Math.Max(0, rotate)) % big.Length]);
            foreach (var st in cycleStages)
            {
                stages.Add(st);
                used += st.Seconds + st.PauseSeconds;
                if (used >= totalSeconds) break;
            }
        }
        return stages;
    }

    /// <summary>
    /// Mehrstufige Lastwechsel mit einem Kern im Mittelpunkt (Test eines einzelnen Kandidaten): Der Kern steht
    /// fast durchgehend unter Last, während die Last um ihn herum zu- und abnimmt (allein, mit Nachbar, mit
    /// seinem CCD, mit allen Kernen), dazu Sprünge des Kerns allein aus dem Leerlauf.
    /// </summary>
    public static IReadOnlyList<LoadStage> StagesForCore(int core, int totalSeconds, int coreCount = 16, int coresPerCcd = 8, int step = 10)
    {
        if (core < 0 || core >= coreCount) throw new ArgumentOutOfRangeException(nameof(core));
        HalfOf(coreCount, coresPerCcd);
        var ccdStart = core / coresPerCcd * coresPerCcd;
        var neighbour = ccdStart + (core - ccdStart + 1) % coresPerCcd;
        var restOfCcd = Enumerable.Range(ccdStart, coresPerCcd).Where(c => c != core && c != neighbour).ToArray();
        var others = Enumerable.Range(0, coreCount).Where(c => c < ccdStart || c >= ccdStart + coresPerCcd).ToArray();
        var stages = new List<LoadStage>();
        var used = 0;
        for (var cycle = 0; used < totalSeconds; cycle++)
        {
            string T(int i) => Tests[(cycle + i) % Tests.Length];
            var groups = new[] { new[] { core }, new[] { neighbour }, restOfCcd, others }.Where(g => g.Length > 0).ToArray();
            var cycleStages = new List<LoadStage>
            {
                new("Kern unter Last, Umgebung nimmt zu und ab", groups.Select((g, j) => new LoadLayer(g, j * step, (2 * (groups.Length - j) - 1) * step, T(j))).ToList(), 4),
            };
            for (var k = 0; k < 3; k++) cycleStages.Add(new("Kurzlast auf dem Kern allein", [new LoadLayer([core], 0, 4, T(k))], 2));
            if (coreCount > 2)
                cycleStages.Add(new("Volllast, dann Kern allein", [new LoadLayer([core], 0, 2 * step, T(1)), new LoadLayer(Enumerable.Range(0, coreCount).Where(c => c != core).ToArray(), 0, step, T(2))], 4));
            foreach (var st in cycleStages)
            {
                stages.Add(st);
                used += st.Seconds + st.PauseSeconds;
                if (used >= totalSeconds) break;
            }
        }
        return stages;
    }

    public const string LightTest = "BKT";
    /// <summary>
    /// Dauer einer Messlast. 12 s, weil die Taktmessung nur Messintervalle wertet, die ganz im eingeschwungenen Teil liegen
    /// (Anlaufzeit <see cref="SettleSeconds"/>): bei 2 s Messabstand bleiben so 3 bis 4 gültige Messpunkte je Kern.
    /// Mit kürzeren Stufen (6 und 8 s) streuen die Werte je nach Lage der Messpunkte um mehrere hundert MHz.
    /// </summary>
    public const int MeasureSeconds = 12;
    public const int LightSeconds = MeasureSeconds;
    /// <summary>Anlaufzeit einer Lastschicht, die nicht in die Taktmessung eingeht.</summary>
    public const int SettleSeconds = 3;

    /// <summary>
    /// Messfolge für den Takt je Kern: Zweiergruppen (je ein Kern aus jeder Hälfte der Kerne; bei zwei CCDs je ein Kern aus
    /// jedem CCD), erst alle unter schwerer Last (alle Threads des Kerns, Zen-5-Binary), dann alle unter leichter Last (ein
    /// Thread, skalarer Test; Entwurfsvorgabe). Ein Rechenfehler in einer Gruppe ist auf zwei Kerne eingegrenzt.
    /// </summary>
    public static IReadOnlyList<LoadStage> MeasurementStages(int coreCount = 16, int coresPerCcd = 8, int cycle = 0, int shift = 0)
    {
        var half = HalfOf(coreCount, coresPerCcd);
        int A(int i) => (i + cycle) % half;
        int B(int i) => half + (i + cycle) % half;
        // Die Reihenfolge der Paare beginnt je Test an anderer Stelle (shift). Das Rechenverfahren bleibt am Paar: So lässt
        // sich nach mehreren Abstürzen unterscheiden, ob sie am Kernpaar hängen oder an der Stelle im Ablauf.
        int K(int p) => (p + Math.Max(0, shift)) % half;
        var stages = new List<LoadStage>();
        for (var p = 0; p < half; p++) { var k = K(p); stages.Add(new("Kurzlast auf 2 Kernen", [new LoadLayer([A(k), B((k + cycle / half) % half)], 0, MeasureSeconds, Tests[(cycle + k) % Tests.Length])], 1)); }
        for (var p = 0; p < half; p++) { var k = K(p); stages.Add(new("Leichte Last auf 2 Kernen", [new LoadLayer([A(k), B((k + cycle / half) % half)], 0, LightSeconds, LightTest, Light: true)], 1)); }
        return stages;
    }

    /// <summary>Stufen der Treppe aufwärts als Text, zum Beispiel "1-2-4-8-16" oder "1-2-4-6".</summary>
    public static string StairText(int coreCount, int coresPerCcd, string separator = "-")
    {
        var levels = StagesForAllCores(3600, coreCount, coresPerCcd).First(s => s.Layers.Count > 2).Levels().Split('>');
        return string.Join(separator, levels.Take(levels.Length / 2 + 1));
    }

    /// <summary>
    /// Größe einer Hälfte der Kerne und zugleich Zahl der Zweiergruppen. Prüft, wofür die Profile ausgelegt sind: gleich große
    /// CCDs und eine gerade Kernzahl ab 4.
    /// </summary>
    public static int HalfOf(int coreCount, int coresPerCcd)
    {
        if (coresPerCcd < 1 || coreCount % coresPerCcd != 0 || coreCount % 2 != 0 || coreCount < 4)
            throw new ArgumentException("Das Stufenprofil ist für gleich große CCDs und eine gerade Kernzahl ab 4 ausgelegt.");
        return coreCount / 2;
    }

    /// <summary>
    /// Lastfolge des kurzen Vortests: schwere Last nacheinander auf jedem Kernpaar (je ein Kern aus jedem CCD), mit allen
    /// Übergängen dazwischen. Das ist der erste Block der Messfolge eines vollen Tests. Es läuft immer der ganze Block, nicht
    /// nur das Paar des geprüften Kerns: Ein zu tiefer Wert kann sich auch zeigen, während der Kern selbst unbelastet ist.
    /// </summary>
    public static IReadOnlyList<LoadStage> PretestStages(int coreCount = 16, int coresPerCcd = 8, int? wakeCore = null, int shift = 0) =>
        [.. MeasurementStages(coreCount, coresPerCcd, shift: shift).Take(coreCount / 2), .. wakeCore is { } core ? WakeStages(core) : []];

    /// <summary>Wie oft der Übergang eines erkannten Schwerpunkts zusätzlich am Anfang läuft.</summary>
    public const int FocusRepeats = 2;

    /// <summary>
    /// Schwerpunkt: Häufen sich die Abstürze eines Laufs am Übergang zwischen zwei Laststufen (Ende der schweren Last auf den Kernen
    /// <paramref name="from"/>, Beginn der schweren Last auf <paramref name="to"/>), läuft dieser Übergang zuerst und
    /// <see cref="FocusRepeats"/> mal zusätzlich: erst die eine Stufe, direkt danach die andere, mit ihren Rechenverfahren und ihrer
    /// Pause. Ein instabiler Wert zeigt sich so früher. Die übrigen Stufen folgen unverändert; es entfällt nichts. Enthält die
    /// Folge nicht beide Stufen, bleibt sie, wie sie ist.
    /// </summary>
    public static IReadOnlyList<LoadStage> WithFocus(IReadOnlyList<LoadStage> stages, IReadOnlyCollection<int>? from, IReadOnlyCollection<int>? to, int repeats = FocusRepeats)
    {
        if (from is null || to is null || from.Count == 0 || to.Count == 0) return stages;
        int Find(IReadOnlyCollection<int> cores)
        {
            for (var i = 0; i < stages.Count; i++)
                if (stages[i].Layers is [{ Light: false } layer] && layer.Cores.Count == cores.Count && layer.Cores.All(cores.Contains)) return i;
            return -1;
        }
        var (a, b) = (Find(from), Find(to));
        if (a < 0 || b < 0 || a == b) return stages;
        var first = stages[a] with { Label = "Schwerpunkt: " + stages[a].Label };
        var second = stages[b] with { Label = "Schwerpunkt: " + stages[b].Label };
        return [.. Enumerable.Range(0, repeats + 1).SelectMany(_ => new[] { first, second }), .. stages.Where((_, i) => i != a && i != b)];
    }

    /// <summary>Wie oft der geprüfte Kern im Vortest aus der Ruhe geweckt wird, und die Ruhe danach in Sekunden.</summary>
    public const int PretestWakes = 4, WakeRestSeconds = 3;

    /// <summary>
    /// Wecktest eines Kerns: kurze leichte Last (2 s, ein Thread, hoher Takt) aus der Ruhe, mehrmals hintereinander. Anlass: Ein
    /// tiefer CO-Wert kann genau beim Aufwecken aus dem Leerlauf einfrieren, obwohl er unter Last besteht. Im Vortest steht
    /// dabei nur dieser Kern auf dem neuen Wert; ein Einfrieren ist ihm damit zuzuordnen.
    /// </summary>
    public static IReadOnlyList<LoadStage> WakeStages(int core, int wakes = PretestWakes) =>
        [.. Enumerable.Range(0, wakes).Select(_ => new LoadStage("Aufwecken des geprüften Kerns", [new LoadLayer([core], 0, 2, LightTest, Light: true)], WakeRestSeconds))];

    /// <summary>
    /// Leerlaufphase: Der Rechner steht fast die ganze Zeit im Leerlauf und wird in Abständen kurz geweckt (leichte Last
    /// von 2 s auf einem Kern, reihum über alle Kerne). Damit durchläuft jeder Kern wiederholt den Wechsel zwischen
    /// Schlafzustand und hohem Takt. Ein Einfrieren im Leerlauf kann das Programm nur am Neustart erkennen.
    /// </summary>
    public static IReadOnlyList<LoadStage> IdleStages(int totalSeconds, int coreCount = 16, int idleSeconds = 13, int firstCore = 0)
    {
        var stages = new List<LoadStage>();
        for (var used = 0; used < totalSeconds; used += 2 + idleSeconds)
            stages.Add(new("Leerlauf, kurzes Aufwecken", [new LoadLayer([(firstCore + stages.Count) % coreCount], 0, 2, LightTest, Light: true)], idleSeconds));
        return stages;
    }

    public static int NominalSeconds(IReadOnlyList<LoadStage> stages) => stages.Sum(s => s.Seconds + s.PauseSeconds);

}
