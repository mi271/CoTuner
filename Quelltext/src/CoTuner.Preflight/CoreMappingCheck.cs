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
/// Merkmal ist der mittlere effektive Takt des belasteten Kerns über die Messpunkte unter Last (mindestens 5). Erfahrungswert aus einer Messung an einem Ryzen 9 9950X3D (
/// Kern 0 und 8, Prüfwert -10, 60 s): der abgesenkte Kern gewinnt rund 100 MHz, die Kontrolle weicht um
/// weniger als 20 MHz ab. Die Spannung (VID) taugt nicht als Merkmal; sie reagierte nicht erkennbar.
/// Bestätigt ist ein Kern, wenn B mindestens <see cref="MinGainMHz"/> über beiden Kontrollen liegt und die
/// Kontrollen untereinander höchstens <see cref="MaxDriftMHz"/> abweichen. Die Schwellen stammen aus dieser
/// einen Messung an zwei Kernen. Geschrieben wird nur im fest eingebauten Umfang; am Ende stehen alle Kerne auf 0.
/// </summary>
public sealed class CoreMappingCheck(ISmuPort smu, MonitoredLoad load, TextWriter output, int coreCount = 16)
{
    public const double MinGainMHz = 50, MaxDriftMHz = 40;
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
                var labels = new[] { "A", "B", "A2" };
                for (var p = 0; p < 3 && abort is null; p++)
                {
                    var vector = new int[coreCount];
                    if (p == 1) vector[core] = probeOffset;
                    output.WriteLine();
                    output.WriteLine($"Zuordnung, Phase {labels[p]} für Kern {core}: Last auf Kern {core}, {seconds} s, " +
                                     (p == 1 ? $"SMU-Kern {core} auf {probeOffset}" : "alle Werte 0"));
                    if (!Set(vector)) { abort = "CO-Werte liessen sich nicht wie verlangt setzen (Zurücklesen weicht ab)."; break; }
                    var r = load.Run(id++, core, seconds);
                    var summary = r.Summary.Cores.FirstOrDefault(c => c.Core == core);
                    // Mittel nur über Messpunkte, in denen der Kern wirklich unter Last stand (ohne An- und Auslauf).
                    var loaded = r.Samples.Where(x => x.CoreLoadPct.TryGetValue(core, out var pct) && pct >= 50 && x.CoreEffectiveMHz.ContainsKey(core))
                        .Select(x => x.CoreEffectiveMHz[core]).ToList();
                    mhz[p] = loaded.Count >= 5 ? loaded.Average() : null;
                    phases.Add(new MappingPhase(labels[p], core, vector, r.Observation.IsPass, mhz[p], summary?.AvgPowerW));
                    if (!r.Observation.IsPass) abort = $"Lasttest in Phase {labels[p]} für Kern {core} nicht bestanden: {r.Observation.Kind} {r.Observation.Detail}";
                }
                if (abort is not null) break;
                verdicts.Add(Judge(core, mhz[0], mhz[1], mhz[2]));
            }
        }
        finally
        {
            if (!Set(zeros)) abort = (abort is null ? "" : abort + " ") + "ACHTUNG: Zurückstellen auf 0 nicht bestätigt.";
        }

        output.WriteLine();
        output.WriteLine("Zuordnungsprüfung, mittlerer effektiver Takt des belasteten Kerns:");
        output.WriteLine("  Kern  Phase  abgesenkt      effektiv MHz   Leistung W");
        foreach (var ph in phases)
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  {ph.LoadedCore,4}  {ph.Label,5}  {(ph.Vector.All(v => v == 0) ? "keiner" : $"SMU-Kern {ph.LoadedCore}"),-12}  {ph.EffectiveMHz?.ToString("F0", CultureInfo.InvariantCulture) ?? "-",12}   {ph.PowerW?.ToString("F1", CultureInfo.InvariantCulture) ?? "-",10}"));
        if (abort is not null) return new MappingResult(MappingOutcome.Aborted, abort, phases);
        foreach (var v in verdicts) output.WriteLine("  " + v.Text);
        return new MappingResult(verdicts.All(v => v.Confirmed) ? MappingOutcome.Confirmed : MappingOutcome.Unconfirmed,
            string.Join(" ", verdicts.Where(v => !v.Confirmed).Select(v => v.Text).DefaultIfEmpty("Alle geprüften Kerne bestätigt.")), phases);
    }

    public static (int Core, bool Confirmed, string Text) Judge(int core, double? a, double? b, double? a2)
    {
        if (a is null || b is null || a2 is null) return (core, false, $"Kern {core}: nicht bestätigt, es fehlen Taktwerte.");
        double gain = b.Value - Math.Max(a.Value, a2.Value), drift = Math.Abs(a.Value - a2.Value);
        var text = string.Create(CultureInfo.InvariantCulture, $"abgesenkt {gain:+0;-0} MHz gegenüber der höheren Kontrolle, Kontrollen untereinander {drift:F0} MHz auseinander");
        return gain >= MinGainMHz && drift <= MaxDriftMHz
            ? (core, true, $"Kern {core}: Zuordnung bestätigt ({text}).")
            : (core, false, $"Kern {core}: Zuordnung NICHT bestätigt ({text}).");
    }

    private bool Set(int[] vector)
    {
        smu.WriteOffsets(vector);
        return smu.ReadOffsets().SequenceEqual(vector);
    }
}
