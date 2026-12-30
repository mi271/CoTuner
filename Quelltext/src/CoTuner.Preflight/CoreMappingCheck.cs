using System.Globalization;
using CoTuner.Core;

namespace CoTuner.Preflight;

public enum MappingOutcome { Confirmed, Unconfirmed, Aborted }

public sealed record MappingPhase(string Label, int LoadedCore, int[] Vector, bool Passed, double? EffectiveMHz, double? PowerW);

public sealed record MappingResult(MappingOutcome Outcome, string Reason, IReadOnlyList<MappingPhase> Phases);

/// <summary>
/// Prüft, ob "Kern k" beim Schreiben (ryzen-smu-cli) derselbe Kern ist wie "Kern k" im Lasttest (Windows).
/// Je geprüftem Kern drei gleich lange Einzelkernlasten auf Windows-Kern k:
///   A: alle Werte 0;  B: SMU-Kern k auf dem Prüfwert;  A2: wieder alle Werte 0 (Kontrolle gegen Drift).
/// Verglichen wird der effektive Takt des belasteten Kerns Messpunkt für Messpunkt an gleicher Stelle nach Lastbeginn
/// (<see cref="Compare"/>): Gewinn = Median von B minus dem Mittel der beiden Kontrollen, Abweichung der Kontrollen = Median
/// ihres Abstands. Es zählen nur Messpunkte, in denen der Kern voll rechnete (Last ab <see cref="SteadyLoadPct"/> %);
/// An- und Auslauf und die Pausen zwischen den Rechenverfahren fallen damit heraus.
/// Ein Mittelwert je Phase taugt nicht: Ein Lasttest durchläuft mehrere Rechenverfahren mit verschieden hohem Takt, und ob
/// ein Randmesspunkt mitzählt, verschob das Mittel um mehr als den gesuchten Gewinn, obwohl die Kontrollen zu gleichen
/// Zeiten fast denselben Takt zeigten. Der Vergleich zu gleichen Zeiten ist davon unabhängig; der Median fängt einzelne
/// Messpunkte am Wechsel zwischen zwei Verfahren ab.
/// Erfahrungswerte von einem Ryzen 9 9950X3D mit Prüfwert -10: zu gleichen Zeiten rund 45 bis 140 MHz Gewinn je nach Kern
/// und Abschnitt, Kontrollen untereinander rund 10 MHz. Die Spannung (VID) taugt nicht als Merkmal.
/// Bestätigt ist ein Kern, wenn der Gewinn mindestens <see cref="MinGainMHz"/> beträgt und die Kontrollen höchstens
/// <see cref="MaxDriftMHz"/> auseinanderliegen. Geschrieben wird nur im fest eingebauten Umfang; am Ende stehen alle Kerne auf 0.
/// </summary>
public sealed class CoreMappingCheck(ISmuPort smu, MonitoredLoad load, TextWriter output, int coreCount = 16)
{
    public const double MinGainMHz = 50, MaxDriftMHz = 40;
    /// <summary>Ab dieser Last gilt ein Messpunkt als voll rechnend. Darunter liegen An- und Auslauf mit halbem Takt.</summary>
    public const double SteadyLoadPct = 90;
    public const int MinPairs = 8;
    public const int FirstId = 9001;

    public MappingResult Run(IReadOnlyList<int> cores, int probeOffset, int seconds)
    {
        if (cores.Count == 0 || cores.Distinct().Count() != cores.Count) throw new ArgumentException("Die Zuordnungsprüfung braucht mindestens einen Kern, jeden höchstens einmal.");
        var phases = new List<MappingPhase>();
        var zeros = new int[coreCount];
        var verdicts = new List<(int Core, bool Confirmed, string Text)>();
        string? abort = null;
        var id = FirstId;
        try
        {
            foreach (var core in cores)
            {
                var mhz = new double?[3];
                var series = new IReadOnlyList<(int Slot, double MHz)>[3];
                var labels = new[] { "A", "B", "A2" };
                for (var p = 0; p < 3 && abort is null; p++)
                {
                    var vector = new int[coreCount];
                    if (p == 1) vector[core] = probeOffset;
                    output.WriteLine();
                    output.WriteLine($"Zuordnung, Phase {labels[p]} für Kern {core}: Last auf Kern {core}, {seconds} s, " +
                                     (p == 1 ? $"SMU-Kern {core} auf {probeOffset}" : "alle Werte 0"));
                    if (!Set(vector)) { abort = "CO-Werte liessen sich nicht wie verlangt setzen (der danach gelesene Wert weicht ab)."; break; }
                    var r = load.Run(id++, core, seconds);
                    var summary = r.Summary.Cores.FirstOrDefault(c => c.Core == core);
                    // Nur Messpunkte, in denen der Kern wirklich unter Last stand; daraus das obere Niveau.
                    var loaded = r.Samples.Where(x => x.CoreLoadPct.TryGetValue(core, out var pct) && pct >= 50 && x.CoreEffectiveMHz.ContainsKey(core))
                        .Select(x => x.CoreEffectiveMHz[core]).ToList();
                    mhz[p] = UpperLevel(loaded);
                    series[p] = Steady(r.Samples, core);
                    phases.Add(new MappingPhase(labels[p], core, vector, r.Observation.IsPass, mhz[p], summary?.AvgPowerW));
                    if (!r.Observation.IsPass) abort = $"Lasttest in Phase {labels[p]} für Kern {core} nicht bestanden: {r.Observation.Kind} {r.Observation.Detail}";
                }
                if (abort is not null) break;
                verdicts.Add(Judge(core, Compare(series[0], series[1], series[2])));
            }
        }
        finally
        {
            if (!Set(zeros)) abort = (abort is null ? "" : abort + " ") + "ACHTUNG: Zurückstellen auf 0 nicht bestätigt.";
        }

        output.WriteLine();
        output.WriteLine("Zuordnungsprüfung. Zur Übersicht das obere Taktniveau des belasteten Kerns je Phase (Mittel des obersten Viertels");
        output.WriteLine("der Messpunkte unter Last); das Urteil darunter vergleicht die Phasen Messpunkt für Messpunkt zur gleichen Zeit:");
        output.WriteLine("  Kern  Phase  abgesenkt      effektiv MHz   Leistung W");
        foreach (var ph in phases)
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  {ph.LoadedCore,4}  {ph.Label,5}  {(ph.Vector.All(v => v == 0) ? "keiner" : $"SMU-Kern {ph.LoadedCore}"),-12}  {ph.EffectiveMHz?.ToString("F0", CultureInfo.InvariantCulture) ?? "-",12}   {ph.PowerW?.ToString("F1", CultureInfo.InvariantCulture) ?? "-",10}"));
        if (abort is not null) return new MappingResult(MappingOutcome.Aborted, abort, phases);
        foreach (var v in verdicts) output.WriteLine("  " + v.Text);
        return new MappingResult(verdicts.All(v => v.Confirmed) ? MappingOutcome.Confirmed : MappingOutcome.Unconfirmed,
            string.Join(" ", verdicts.Where(v => !v.Confirmed).Select(v => v.Text).DefaultIfEmpty("Alle geprüften Kerne bestätigt.")), phases);
    }

    public const int MinLoadedSamples = 8;

    /// <summary>Mittel des obersten Viertels der Werte (mindestens 2 Werte); null bei weniger als <see cref="MinLoadedSamples"/> Messpunkten.</summary>
    public static double? UpperLevel(IReadOnlyCollection<double> loadedMHz)
    {
        if (loadedMHz.Count < MinLoadedSamples) return null;
        return loadedMHz.OrderByDescending(v => v).Take(Math.Max(2, loadedMHz.Count / 4)).Average();
    }

    /// <summary>
    /// Die voll rechnenden Messpunkte eines Kerns mit ihrer Stelle seit Lastbeginn. Lastbeginn ist der erste Messpunkt, in dem
    /// der Kern mindestens zur Hälfte ausgelastet ist; gezählt wird in Messpunkten, der Messabstand ist in allen Phasen gleich.
    /// </summary>
    public static IReadOnlyList<(int Slot, double MHz)> Steady(IEnumerable<SensorSample> samples, int core)
    {
        var loaded = samples.Where(x => x.CoreLoadPct.TryGetValue(core, out var pct) && pct >= 50).OrderBy(x => x.TimeUtc).ToList();
        var steady = new List<(int, double)>();
        for (var i = 0; i < loaded.Count; i++)
            if (loaded[i].CoreLoadPct[core] >= SteadyLoadPct && loaded[i].CoreEffectiveMHz.TryGetValue(core, out var mhz)) steady.Add((i, mhz));
        return steady;
    }

    /// <summary>
    /// Vergleicht die drei Phasen an gleichen Stellen nach Lastbeginn; verglichen werden nur Stellen, die in allen drei Phasen
    /// voll rechnend belegt sind. null, wenn weniger als <see cref="MinPairs"/> Vergleichspunkte bleiben.
    /// </summary>
    public static (double GainMHz, double DriftMHz, int Pairs)? Compare(IReadOnlyList<(int Slot, double MHz)> a, IReadOnlyList<(int Slot, double MHz)> b,
        IReadOnlyList<(int Slot, double MHz)> a2)
    {
        static Dictionary<int, double> Slots(IReadOnlyList<(int Slot, double MHz)> series)
        {
            var d = new Dictionary<int, double>();
            foreach (var (slot, mhz) in series) d.TryAdd(slot, mhz);
            return d;
        }
        var (sa, sb, sa2) = (Slots(a), Slots(b), Slots(a2));
        var gains = new List<double>();
        var drifts = new List<double>();
        foreach (var slot in sa.Keys.Where(k => sb.ContainsKey(k) && sa2.ContainsKey(k)))
        {
            gains.Add(sb[slot] - (sa[slot] + sa2[slot]) / 2);
            drifts.Add(Math.Abs(sa[slot] - sa2[slot]));
        }
        if (gains.Count < MinPairs) return null;
        return (Median(gains), Median(drifts), gains.Count);
    }

    private static double Median(List<double> values)
    {
        values.Sort();
        return values.Count % 2 == 1 ? values[values.Count / 2] : (values[values.Count / 2 - 1] + values[values.Count / 2]) / 2;
    }

    public static (int Core, bool Confirmed, string Text) Judge(int core, (double GainMHz, double DriftMHz, int Pairs)? compared)
    {
        if (compared is not { } c) return (core, false, $"Kern {core}: nicht bestätigt, zu wenige vergleichbare Messpunkte unter voller Last.");
        var text = string.Create(CultureInfo.InvariantCulture, $"abgesenkt {c.GainMHz:+0;-0} MHz gegenüber den Kontrollen, Kontrollen untereinander {c.DriftMHz:F0} MHz auseinander, {c.Pairs} Vergleichspunkte zu gleichen Zeiten");
        return c.GainMHz >= MinGainMHz && c.DriftMHz <= MaxDriftMHz
            ? (core, true, $"Kern {core}: Zuordnung bestätigt ({text}).")
            : (core, false, $"Kern {core}: Zuordnung NICHT bestätigt ({text}).");
    }

    private bool Set(int[] vector)
    {
        smu.WriteOffsets(vector);
        return smu.ReadOffsets().SequenceEqual(vector);
    }

    /// <summary>
    /// Rechnet die Zuordnungsprüfung eines vorhandenen Laufordners aus dessen Sensordateien nach, mit derselben Auswertung
    /// wie im Lauf. Liest nur Dateien; startet nichts und schreibt nichts.
    /// </summary>
    public static IReadOnlyList<(int Core, bool Confirmed, string Text)> Recheck(string runDirectory, IReadOnlyList<int> cores)
    {
        var verdicts = new List<(int, bool, string)>();
        for (var i = 0; i < cores.Count; i++)
        {
            var series = new IReadOnlyList<(int Slot, double MHz)>[3];
            for (var p = 0; p < 3; p++)
            {
                var path = Path.Combine(runDirectory, string.Create(CultureInfo.InvariantCulture, $"sensoren_test-{FirstId + 3 * i + p:D4}.csv"));
                series[p] = File.Exists(path) ? Steady(ReadCsv(path), cores[i]) : [];
            }
            verdicts.Add(Judge(cores[i], Compare(series[0], series[1], series[2])));
        }
        return verdicts;
    }

    /// <summary>Liest aus einer Sensordatei des Laufs Zeit, effektiven Takt und Last je Kern. Andere Spalten bleiben leer.</summary>
    public static IReadOnlyList<SensorSample> ReadCsv(string path)
    {
        static SortedDictionary<int, double> Map(string field)
        {
            var d = new SortedDictionary<int, double>();
            foreach (var pair in field.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = pair.Split('=');
                if (kv.Length == 2 && int.TryParse(kv[0], NumberStyles.None, CultureInfo.InvariantCulture, out var k)
                    && double.TryParse(kv[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) d[k] = v;
            }
            return d;
        }
        var lines = File.ReadAllLines(path);
        if (lines.Length == 0) return [];
        var head = lines[0].Split(';');
        int time = Array.IndexOf(head, "zeit_utc"), eff = Array.IndexOf(head, "takt_effektiv_mhz"), load = Array.IndexOf(head, "last_prozent");
        var kind = Array.IndexOf(head, "art");
        if (time < 0 || eff < 0 || load < 0) throw new InvalidDataException($"'{path}': Spalten zeit_utc, takt_effektiv_mhz oder last_prozent fehlen.");
        var list = new List<SensorSample>();
        foreach (var line in lines.Skip(1))
        {
            var f = line.Split(';');
            if (f.Length <= Math.Max(time, Math.Max(eff, load))) continue;
            // Zusätzliche schnelle Messpunkte rund um ein Lastende gehören nicht zum festen Raster der Auswertung.
            if (kind >= 0 && f.Length > kind && f[kind] == SensorRecorder.FastMark) continue;
            if (!DateTime.TryParse(f[time], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t)) continue;
            var none = new SortedDictionary<int, double>();
            list.Add(new SensorSample(t, null, none, null, none, Map(f[eff]), Map(f[load]), none));
        }
        return list;
    }
}
