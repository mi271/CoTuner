using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace CoTuner.Core;

/// <summary>Ein Rohwert der Sensorquelle: Art (Temperature, Clock, Power, ...), Name und Wert.</summary>
public sealed record SensorValue(string Kind, string Name, double Value);

/// <summary>Nur lesende Quelle für CPU-Sensoren. Read() darf werfen; der Aufrufer fängt das ab.</summary>
public interface ISensorSource : IDisposable
{
    string Description { get; }
    IReadOnlyList<SensorValue> Read();
}

public sealed class SensorUnavailableException(string message) : Exception(message);

/// <summary>
/// Ein ausgewerteter Messpunkt. Alle Nummern zählen ab 0: Kern 0 bis 15, CCD0 und CCD1. Die Sensorquelle
/// zählt ab 1 ("Core #1", "CCD1"); das wird hier umgerechnet. ANNAHME: Die Reihenfolge der Kerne in der
/// Sensorquelle entspricht der Windows-Zählung (Kern k = logische Prozessoren 2k und 2k+1).
/// </summary>
public sealed record SensorSample(
    DateTime TimeUtc, double? TctlC, IReadOnlyDictionary<int, double> CcdC, double? PackageW,
    IReadOnlyDictionary<int, double> CoreClockMHz, IReadOnlyDictionary<int, double> CoreEffectiveMHz,
    IReadOnlyDictionary<int, double> CoreLoadPct, IReadOnlyDictionary<int, double> CorePowerW)
{
    /// <summary>Angeforderte Spannung je Kern in Volt ("Core #n VID"). Nur aufgezeichnet, nicht bewertet.</summary>
    public IReadOnlyDictionary<int, double> CoreVidV { get; init; } = new SortedDictionary<int, double>();

    /// <summary>Summe der Auslastungen der Threads eines Kerns in Prozent (bei zwei Threads 0 bis 200).</summary>
    public IReadOnlyDictionary<int, double> CoreLoadSumPct { get; init; } = new SortedDictionary<int, double>();

    /// <summary>Threads je Kern laut Sensorquelle; 0 = unbekannt.</summary>
    public int ThreadsPerCore { get; init; }

    /// <summary>Höchste plausible Temperatur des Messpunkts (Tctl/Tdie und CCDs).</summary>
    public double? MaxTemperatureC => CcdC.Values.Append(TctlC ?? double.NaN).Where(v => !double.IsNaN(v))
        .Select(v => (double?)v).DefaultIfEmpty(null).Max();
}

/// <summary>
/// Takt eines Kerns unter Last, gemessen nur im eingeschwungenen Zustand.
///
/// Belegt am Quelltext von LibreHardwareMonitorLib (Amd17Cpu.cs): "Core #n (Effective)" ist das MITTEL über die Threads
/// des Kerns, und je Thread gilt Zuwachs des APERF-Zählers geteilt durch die Zeit seit dem vorigen Messpunkt. Der Wert
/// ist also ein Mittel über das ganze Messintervall und enthält Schlafzeiten. Folgen:
///  1. Rechnet nur ein Thread des Kerns (leichte Last), zeigt der Sensor etwa den halben Takt (beobachtet:
///     rund 2000 bis 2700 MHz statt über 5400). Hier wird deshalb auf die arbeitende Zeit umgerechnet: Sensorwert mal Zahl der Threads geteilt
///     durch die Summe der Thread-Auslastungen. Beide Threads eines Kerns laufen mit demselben Takt.
///  2. Ein Messpunkt, dessen Intervall den Anlauf oder das Ende einer Last enthält, ist zu niedrig. Gewertet wird ein
///     Messpunkt nur, wenn sein ganzes Intervall im Fenster einer Lastschicht liegt (das Fenster beginnt erst nach der
///     Anlaufzeit), währenddessen keine andere Lastart lief und der Kern im Intervall durchgehend rechnete (ab 90 %; die Umrechnung gleicht den Rest aus).
/// Unter <c>minSamples</c> gültigen Messpunkten gibt es keinen Wert. Ohne Fenster gilt die frühere, gröbere Regel.
/// </summary>
public static class LightLoadClock
{
    /// <summary>Ab dieser Auslastung im Messintervall gilt ein Thread als durchgehend rechnend.</summary>
    public const double BusyPct = 90;
    /// <summary>Liegt der vorige Messpunkt weiter zurück, ist das Intervall unbekannt lang und wird nicht gewertet.</summary>
    public static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(6);

    /// <param name="windows">Zeitfenster der Lastschichten. Ohne Fenster zählt jeder Messpunkt mit höchstens maxLoaded belasteten Kernen.</param>
    /// <param name="light">Mit Fenstern: true wertet nur leichte Last aus, false nur schwere.</param>
    public static double?[] PerCore(IReadOnlyList<SensorSample> samples, int coreCount, int maxLoaded = 2, int minSamples = 3,
        IReadOnlyList<LoadWindow>? windows = null, bool light = false)
    {
        var sums = new double[coreCount];
        var counts = new int[coreCount];
        SensorSample? prev = null;
        foreach (var s in samples)
        {
            var before = prev;
            prev = s;
            if (windows is null)
            {
                var busy = s.CoreLoadPct.Where(kv => kv.Value >= 50).Select(kv => kv.Key).ToList();
                if (busy.Count == 0 || busy.Count > maxLoaded) continue;
                foreach (var core in busy)
                    if (core >= 0 && core < coreCount && s.CoreEffectiveMHz.TryGetValue(core, out var mhz)) { sums[core] += mhz; counts[core]++; }
                continue;
            }
            if (before is null || s.TimeUtc <= before.TimeUtc || s.TimeUtc - before.TimeUtc > MaxGap) continue;
            var from = before.TimeUtc;
            // Alles, was das Messintervall berührt: Es darf nur die gesuchte Lastart auf höchstens maxLoaded Kernen sein.
            var touching = windows.Where(w => w.LaunchUtc < s.TimeUtc && w.EndUtc > from).ToList();
            if (touching.Count == 0 || touching.Sum(w => w.Cores.Length) > maxLoaded || touching.Any(w => w.Light != light)) continue;
            foreach (var w in touching.Where(w => w.StartUtc <= from && s.TimeUtc <= w.EndUtc))
            foreach (var core in w.Cores)
            {
                if (core < 0 || core >= coreCount || !s.CoreEffectiveMHz.TryGetValue(core, out var mhz)) continue;
                if (!s.CoreLoadPct.TryGetValue(core, out var load)) continue;
                double value;
                if (s.ThreadsPerCore > 0 && s.CoreLoadSumPct.TryGetValue(core, out var sum))
                {
                    if (light ? load < BusyPct : sum < BusyPct * s.ThreadsPerCore) continue;
                    value = mhz * s.ThreadsPerCore / (sum / 100.0);
                }
                else
                {
                    // Quelle ohne Auslastung je Thread (nur Tests): Sensorwert unverändert.
                    if (load < (light ? 20 : 50)) continue;
                    value = mhz;
                }
                if (value is < 100 or > 8000) continue;
                sums[core] += value;
                counts[core]++;
            }
        }
        return Enumerable.Range(0, coreCount).Select(i => counts[i] >= minSamples ? sums[i] / counts[i] : (double?)null).ToArray();
    }
}

/// <summary>
/// Wiederholstreuung der Taktmessung und daraus abgeleitete Gewinnschwellen. Die Streuung wird am Anfang eines
/// Suchlaufs bestimmt: dieselbe Messfolge mehrmals bei unveränderten Werten. Ein Gewinn gilt erst als gemessen, wenn
/// er über dem Dreifachen der Streuung liegt (mindestens <see cref="FloorMHz"/>). Ist die Schwelle danach grösser als
/// <see cref="MaxUsableMHz"/>, kann die Messung Gewinn und Zufall nicht trennen; dann wird das Kriterium
/// abgeschaltet (Schwelle 0), statt "kein Gewinn" zu behaupten.
/// ANNAHME: Obergrenze 30 MHz. Grundlage: Erfahrungswert von rund 8 bis 9 MHz je CO-Punkt an einem Kern
/// (Ryzen 9 9950X3D); über die drei verglichenen Runden sind also etwa 25 MHz zu erwarten.
/// </summary>
public sealed record ClockScatter(int Repeats, double? HeavySigmaMHz, double? LightSigmaMHz, int CoreCount)
{
    public const int DefaultRepeats = 3;
    public const double Factor = 3, FloorMHz = 5, MaxUsableMHz = 30;

    /// <summary>Gewinnschwelle für einen einzelnen Kern unter schwerer Last (Phase 1); 0 = nicht verwendbar.</summary>
    public double CoreGainMHz => Threshold(HeavySigmaMHz, 1);
    /// <summary>Gewinnschwelle für das Mittel aller Kerne unter schwerer Last (Phase 2); 0 = nicht verwendbar.</summary>
    public double MeanGainMHz => Threshold(HeavySigmaMHz, CoreCount);
    /// <summary>Gewinnschwelle für das Mittel eines CCD unter leichter Last (Phase 3); 0 = nicht verwendbar.</summary>
    public double CcdTopGainMHz => Threshold(LightSigmaMHz, Math.Max(1, CoreCount / 2));

    public static double Threshold(double? sigma, int averagedValues)
    {
        if (sigma is not { } s || double.IsNaN(s) || averagedValues < 1) return 0;
        var gain = Math.Max(FloorMHz, Math.Ceiling(Factor * s / Math.Sqrt(averagedValues)));
        return gain <= MaxUsableMHz ? gain : 0;
    }

    /// <summary>
    /// Streuung einer einzelnen Messung: je Kern die Stichprobenvarianz über die Wiederholungen, gemittelt über die Kerne.
    /// Null, wenn weniger als die Hälfte der Kerne mindestens zwei Werte hat.
    /// </summary>
    public static double? PooledSigma(IReadOnlyList<double?[]> repeats, int coreCount)
    {
        var variances = new List<double>();
        for (var c = 0; c < coreCount; c++)
        {
            var v = repeats.Where(r => c < r.Length && r[c] is not null).Select(r => r[c]!.Value).ToArray();
            if (v.Length < 2) continue;
            var mean = v.Average();
            variances.Add(v.Sum(x => (x - mean) * (x - mean)) / (v.Length - 1));
        }
        return variances.Count * 2 >= coreCount && variances.Count > 0 ? Math.Sqrt(variances.Average()) : null;
    }

    public static ClockScatter From(IReadOnlyList<double?[]> heavy, IReadOnlyList<double?[]> light, int coreCount) =>
        new(Math.Max(heavy.Count, light.Count), PooledSigma(heavy, coreCount), PooledSigma(light, coreCount), coreCount);

    public IReadOnlyList<string> Describe()
    {
        var inv = CultureInfo.InvariantCulture;
        string Line(string what, double? sigma, int averaged, double gain, string use) => sigma is not { } s
            ? $"  {what}: nicht bestimmbar (zu wenige gültige Messpunkte). {use}: Kriterium abgeschaltet."
            : gain > 0
                ? string.Create(inv, $"  {what}: Streuung {s / Math.Sqrt(averaged):F1} MHz. {use}: Gewinn zählt ab {gain:0} MHz.")
                : string.Create(inv, $"  {what}: Streuung {s / Math.Sqrt(averaged):F1} MHz, zu gross für eine Aussage. {use}: Kriterium abgeschaltet.");
        return
        [
            Line("Schwere Last, je Kern", HeavySigmaMHz, 1, CoreGainMHz, "Phase 1 (Ende eines Kerns ohne Taktgewinn)"),
            Line("Schwere Last, Mittel aller Kerne", HeavySigmaMHz, CoreCount, MeanGainMHz, "Phase 2 (Curve Shaper)"),
            Line("Leichte Last, Mittel je CCD", LightSigmaMHz, Math.Max(1, CoreCount / 2), CcdTopGainMHz, "Phase 3 (Taktgrenze)"),
        ];
    }
}

/// <summary>
/// Ordnet Rohwerte den Grössen zu, die CoTuner braucht. Sensornamen laut Quelltext von
/// LibreHardwareMonitorLib 0.9.6 (auf einem Ryzen 9 9950X3D so gesehen):
/// Temperatur "Core (Tctl/Tdie)" und "CCD{n} (Tdie)", Leistung "Package" und "Core #{n} (SMU)",
/// Takt "Core #{n}" und "Core #{n} (Effective)", Auslastung je Thread "CPU Core #{n}".
///
/// "Takt" ist der von der CPU gemeldete Arbeitspunkt eines Kerns; auch ein schlafender Kern kann dort
/// einen hohen Wert zeigen. "Effektiv" berücksichtigt Schlafphasen und liegt im Leerlauf bei wenigen
/// MHz. Welcher Kern arbeitet, zeigt deshalb der effektive Takt, nicht der Takt.
/// Unplausible Werte werden verworfen, nicht geglättet.
/// </summary>
public static partial class SensorMapping
{
    public const double MinPlausibleC = 1, MaxPlausibleC = 125;

    public static SensorSample Map(DateTime timeUtc, IReadOnlyList<SensorValue> raw)
    {
        double? tctl = null, package = null;
        var ccd = new SortedDictionary<int, double>();
        var clock = new SortedDictionary<int, double>();
        var effective = new SortedDictionary<int, double>();
        var power = new SortedDictionary<int, double>();
        var threadLoad = new SortedDictionary<int, double>();
        var vid = new SortedDictionary<int, double>();
        foreach (var v in raw)
        {
            if (double.IsNaN(v.Value) || double.IsInfinity(v.Value)) continue;
            switch (v.Kind)
            {
                case "Temperature" when v.Value is >= MinPlausibleC and <= MaxPlausibleC:
                    if (v.Name is "Core (Tctl/Tdie)" or "Core (Tctl)") tctl = v.Value;
                    else if (CcdName().Match(v.Name) is { Success: true } m) ccd[Int(m)] = v.Value;
                    break;
                case "Power" when v.Value is >= 0 and < 1000:
                    if (v.Name == "Package") { if (v.Value > 0) package = v.Value; }
                    else if (CorePowerName().Match(v.Name) is { Success: true } p) power[Int(p)] = v.Value;
                    break;
                case "Clock" when v.Value is >= 0 and < 10000:
                    if (EffectiveName().Match(v.Name) is { Success: true } e) effective[Int(e)] = v.Value;
                    else if (v.Value > 100 && CoreName().Match(v.Name) is { Success: true } c) clock[Int(c)] = v.Value;
                    break;
                case "Voltage" when v.Value is > 0 and < 2:
                    if (VidName().Match(v.Name) is { Success: true } u) vid[Int(u)] = v.Value;
                    break;
                case "Load" when v.Value is >= 0 and <= 100:
                    if (ThreadLoadName().Match(v.Name) is { Success: true } l) threadLoad[Int(l)] = v.Value;
                    break;
            }
        }
        // Zählung ab 0 herstellen: Die Sensorquelle beginnt bei 1, solange kein Eintrag 0 vorkommt.
        var cores = Rebase(clock.Keys.Concat(effective.Keys).Concat(power.Keys));
        var load = new SortedDictionary<int, double>();
        var loadSum = new SortedDictionary<int, double>();
        var threadsPerCore = 0;
        var coreCount = Math.Max(clock.Count, effective.Count);
        if (coreCount > 0 && threadLoad.Count % coreCount == 0 && threadLoad.Count > 0)
        {
            // Auslastung eines Kerns = höchste Auslastung seiner Threads (bei SMT zwei je Kern, in Reihenfolge).
            var perCore = threadLoad.Count / coreCount;
            threadsPerCore = perCore;
            var i = 0;
            foreach (var value in threadLoad.Values)
            {
                var core = i++ / perCore;
                load[core] = load.TryGetValue(core, out var old) ? Math.Max(old, value) : value;
                loadSum[core] = loadSum.GetValueOrDefault(core) + value;
            }
        }
        return new SensorSample(timeUtc, tctl, Shift(ccd, Rebase(ccd.Keys)), package,
            Shift(clock, cores), Shift(effective, cores), load, Shift(power, cores)) { CoreVidV = Shift(vid, cores), CoreLoadSumPct = loadSum, ThreadsPerCore = threadsPerCore };

        static int Int(Match m) => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        static int Rebase(IEnumerable<int> keys) => keys.DefaultIfEmpty(1).Min() == 0 ? 0 : 1;
        static SortedDictionary<int, double> Shift(SortedDictionary<int, double> d, int by) =>
            new(d.ToDictionary(kv => kv.Key - by, kv => kv.Value));
    }

    [GeneratedRegex(@"^CCD(\d{1,2}) \(Tdie\)$")] private static partial Regex CcdName();
    [GeneratedRegex(@"^Core #(\d{1,3})$")] private static partial Regex CoreName();
    [GeneratedRegex(@"^Core #(\d{1,3}) \(Effective\)$")] private static partial Regex EffectiveName();
    [GeneratedRegex(@"^Core #(\d{1,3}) \(SMU\)$")] private static partial Regex CorePowerName();
    [GeneratedRegex(@"^Core #(\d{1,3}) VID$")] private static partial Regex VidName();
    [GeneratedRegex(@"^CPU Core #(\d{1,3})$")] private static partial Regex ThreadLoadName();
}

/// <summary>Werte eines Kerns über die Messpunkte eines Testschritts.</summary>
public sealed record CoreSummary(int Core, double? MaxClockMHz, double? AvgEffectiveMHz, double? MaxEffectiveMHz, double? AvgLoadPct, double? AvgPowerW);

/// <summary>Zusammenfassung der Messpunkte eines Testschritts.</summary>
public sealed record SensorSummary(
    int Samples, int FailedReads, int SamplesWithoutTemperature, double? MaxTctlC, IReadOnlyDictionary<int, double> MaxCcdC,
    double? MaxPackageW, double? AvgPackageW, IReadOnlyList<CoreSummary> Cores, bool ThermalTrip, string? LastError)
{
    /// <summary>
    /// Verwertbar heisst: genug Messpunkte mit Temperatur, und die Messung ist nicht mittendrin ausgefallen.
    /// Nur dann darf ein Testschritt als thermisch überwacht gelten.
    /// </summary>
    public bool Usable(int minSamples) =>
        Samples - SamplesWithoutTemperature >= minSamples && FailedReads + SamplesWithoutTemperature <= Samples / 4;

    /// <summary>Kern mit dem höchsten mittleren effektiven Takt, also der am stärksten arbeitende Kern.</summary>
    public int? BusiestCore => Cores.Where(c => c.AvgEffectiveMHz is not null).OrderByDescending(c => c.AvgEffectiveMHz).Select(c => (int?)c.Core).FirstOrDefault();

    public static SensorSummary From(IReadOnlyList<SensorSample> samples, int failedReads, bool thermalTrip, string? lastError)
    {
        var ccd = new SortedDictionary<int, double>();
        foreach (var s in samples)
        foreach (var (k, v) in s.CcdC) ccd[k] = ccd.TryGetValue(k, out var old) ? Math.Max(old, v) : v;
        var ids = samples.SelectMany(s => s.CoreClockMHz.Keys.Concat(s.CoreEffectiveMHz.Keys).Concat(s.CoreLoadPct.Keys).Concat(s.CorePowerW.Keys))
            .Distinct().OrderBy(k => k);
        var cores = ids.Select(id => new CoreSummary(id,
            Agg(samples, s => s.CoreClockMHz, id, Enumerable.Max), Agg(samples, s => s.CoreEffectiveMHz, id, Enumerable.Average),
            Agg(samples, s => s.CoreEffectiveMHz, id, Enumerable.Max), Agg(samples, s => s.CoreLoadPct, id, Enumerable.Average),
            Agg(samples, s => s.CorePowerW, id, Enumerable.Average))).ToList();
        var power = samples.Where(s => s.PackageW is not null).Select(s => s.PackageW!.Value).ToList();
        var tctl = samples.Where(s => s.TctlC is not null).Select(s => s.TctlC!.Value).ToList();
        return new SensorSummary(samples.Count, failedReads, samples.Count(s => s.MaxTemperatureC is null),
            tctl.Count > 0 ? tctl.Max() : null, ccd, power.Count > 0 ? power.Max() : null, power.Count > 0 ? power.Average() : null,
            cores, thermalTrip, lastError);

        static double? Agg(IReadOnlyList<SensorSample> all, Func<SensorSample, IReadOnlyDictionary<int, double>> pick, int id,
            Func<IEnumerable<double>, double> f)
        {
            var values = all.Select(s => pick(s).TryGetValue(id, out var v) ? (double?)v : null).Where(v => v is not null).Select(v => v!.Value).ToList();
            return values.Count > 0 ? f(values) : null;
        }
    }

    /// <summary>Eine Zeile: Messpunkte, Temperaturen, Leistung.</summary>
    public string Describe()
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.Append(inv, $"{Samples} Messpunkte");
        if (FailedReads > 0) sb.Append(inv, $", {FailedReads} Lesefehler");
        sb.Append(MaxTctlC is { } t ? string.Create(inv, $"; Tctl/Tdie max. {t:F1} °C") : "; Tctl/Tdie nicht gelesen");
        foreach (var (k, v) in MaxCcdC) sb.Append(inv, $", CCD{k} max. {v:F1} °C");
        if (MaxPackageW is { } p) sb.Append(inv, $"; Leistung max. {p:F0} W, Mittel {AvgPackageW:F0} W");
        return sb.ToString();
    }
}

/// <summary>Lesbare Darstellung der Sensorwerte: Gesamtwerte oben, darunter eine Tabelle je Kern, nach CCD gruppiert.</summary>
public static class SensorView
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>Kurzer Zwischenstand für eine Zeile.</summary>
    public static string Line(SensorSample s)
    {
        var sb = new StringBuilder();
        sb.Append(s.TctlC is { } t ? string.Create(Inv, $"Tctl/Tdie {t,5:F1} °C") : "Tctl/Tdie    -   ");
        foreach (var (k, v) in s.CcdC) sb.Append(Inv, $"  CCD{k} {v,5:F1} °C");
        if (s.PackageW is { } p) sb.Append(Inv, $"  {p,4:F0} W");
        if (s.CoreEffectiveMHz.Count > 0)
        {
            var busiest = s.CoreEffectiveMHz.MaxBy(kv => kv.Value);
            sb.Append(Inv, $"  aktivster Kern {busiest.Key} mit {busiest.Value:F0} MHz effektiv");
        }
        return sb.ToString();
    }

    /// <summary>Tabelle eines einzelnen Messpunkts (Augenblickswerte).</summary>
    public static IReadOnlyList<string> Table(SensorSample s, int coresPerCcd) =>
        Table(SensorSummary.From([s], 0, false, null), coresPerCcd, momentary: true);

    /// <summary>Tabelle über einen Testschritt (Höchst- und Mittelwerte).</summary>
    public static IReadOnlyList<string> Table(SensorSummary sum, int coresPerCcd, bool momentary = false)
    {
        var lines = new List<string>();
        var temps = new List<string>();
        if (sum.MaxTctlC is { } t) temps.Add(string.Create(Inv, $"Tctl/Tdie {t:F1} °C"));
        foreach (var (k, v) in sum.MaxCcdC) temps.Add(string.Create(Inv, $"CCD{k} {v:F1} °C"));
        lines.Add((momentary ? "Temperatur:  " : "Temperatur (Höchstwerte):  ") + (temps.Count > 0 ? string.Join("   ", temps) : "nicht gelesen"));
        if (sum.MaxPackageW is { } p)
            lines.Add(momentary ? string.Create(Inv, $"Leistung:    {p:F0} W") : string.Create(Inv, $"Leistung:    Mittel {sum.AvgPackageW:F0} W, Höchstwert {p:F0} W"));
        if (sum.Cores.Count == 0) return lines;

        lines.Add(momentary
            ? "       Kern   Takt MHz   effektiv MHz   Last %   Leistung W"
            : "       Kern   Takt max.   effektiv Mittel   effektiv max.   Last %   Leistung W");
        var busiest = sum.BusiestCore;
        foreach (var c in sum.Cores)
        {
            var ccd = coresPerCcd > 0 && c.Core % coresPerCcd == 0 ? string.Create(Inv, $"CCD{c.Core / coresPerCcd}") : "";
            var row = momentary
                ? string.Create(Inv, $"  {ccd,-4} {c.Core,4}   {Num(c.MaxClockMHz, 8)}   {Num(c.AvgEffectiveMHz, 12)}   {Num(c.AvgLoadPct, 6)}   {Num(c.AvgPowerW, 10, "F1")}")
                : string.Create(Inv, $"  {ccd,-4} {c.Core,4}   {Num(c.MaxClockMHz, 9)}   {Num(c.AvgEffectiveMHz, 15)}   {Num(c.MaxEffectiveMHz, 13)}   {Num(c.AvgLoadPct, 6)}   {Num(c.AvgPowerW, 10, "F1")}");
            lines.Add(row + (c.Core == busiest && sum.Cores.Count > 1 ? "  <" : ""));
        }
        lines.Add("  Kernnummern ab 0. \"<\" markiert den Kern mit dem höchsten effektiven Takt.");
        return lines;

        static string Num(double? v, int width, string format = "F0") => (v?.ToString(format, Inv) ?? "-").PadLeft(width);
    }
}
