using System.Globalization;
using System.Text;
using CoTuner.Core;

namespace CoTuner.Preflight;

/// <summary>
/// Liest während eines Testschritts in festem Abstand die Sensoren, schreibt jeden Messpunkt in eine
/// CSV-Datei und meldet Übertemperatur. Nur lesend. Ein Lesefehler beendet weder den Recorder noch das
/// Programm; er wird gezählt.
///
/// Übertemperatur: die höchste gelesene Temperatur liegt durchgehend über zwei Messabstände hinweg (bei 2 s Abstand
/// also 4 s lang) und in mindestens <see cref="TripSamples"/> aufeinander folgenden Messpunkten bei oder über dem
/// Grenzwert. Ein einzelner Ausreisser löst nicht aus. Die Regel hängt an der Zeit, damit die schnelle Messung rund um
/// ein Lastende den Schutz weder verschärft noch verzögert.
///
/// Schnelle Messung: Für angemeldete Zeitfenster (<see cref="Fast"/>) wird zusätzlich alle <see cref="FastInterval"/>
/// gelesen. Diese Messpunkte stehen nur in der CSV-Datei (Spalte "art" = schnell) und zählen für den Temperaturschutz;
/// alle Auswertungen (Takt, Zuordnung, Zusammenfassung, Anzeige) sehen weiterhin nur das feste Raster.
/// </summary>
public sealed class SensorRecorder(ISensorSource source, double limitC, TimeSpan interval, string? csvPath, Func<DateTime>? utcNow = null,
    Action<int, SensorSample>? onSample = null)
{
    public const int TripSamples = 3;
    public static readonly TimeSpan FastInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>Ein angemeldetes Zeitfenster für die schnelle Messung, in Ticks der Uhr dieses Recorders.</summary>
    public sealed class FastWindow { internal long From, Until; }

    /// <summary>Gleichmässig laufende Uhr in Millisekunden (unabhängig von der einstellbaren Systemzeit).</summary>
    private static long Ticks => Environment.TickCount64;
    private readonly List<FastWindow> _fast = [];
    private readonly AutoResetEvent _wake = new(false);
    private long _hotSince = -1;
    private int _fastSamples;

    /// <summary>Schnell gemessen wird nur, wenn das feste Raster gröber ist als der schnelle Abstand.</summary>
    public bool FastEnabled => interval > FastInterval;

    /// <summary>Zahl der zusätzlichen schnellen Messpunkte (nur in der CSV-Datei).</summary>
    public int FastSamples => Volatile.Read(ref _fastSamples);

    /// <summary>
    /// Meldet ein Fenster für die schnelle Messung an: Es beginnt in <paramref name="startIn"/> und endet spätestens nach
    /// <paramref name="maxLength"/>, früher mit <see cref="EndFast"/>. Ohne Wirkung, wenn schnell nicht gemessen wird.
    /// </summary>
    public FastWindow? Fast(TimeSpan startIn, TimeSpan maxLength)
    {
        if (!FastEnabled) return null;
        var from = Ticks + Math.Max(0, (long)startIn.TotalMilliseconds);
        var window = new FastWindow { From = from, Until = from + Math.Max(0, (long)maxLength.TotalMilliseconds) };
        lock (_lock) _fast.Add(window);
        _wake.Set();
        return window;
    }

    /// <summary>Lässt ein Fenster noch <paramref name="linger"/> weiterlaufen und beendet es dann.</summary>
    public void EndFast(FastWindow? window, TimeSpan linger)
    {
        if (window is null) return;
        lock (_lock) window.Until = Math.Min(window.Until, Ticks + Math.Max(0, (long)linger.TotalMilliseconds));
        _wake.Set();
    }

    /// <summary>Millisekunden bis zum nächsten schnellen Messpunkt (0 = jetzt im Fenster), oder null ohne anstehendes Fenster.</summary>
    private long? NextFast(long nowMs, out bool inside)
    {
        inside = false;
        long? next = null;
        lock (_lock)
        {
            _fast.RemoveAll(w => w.Until <= nowMs || w.Until <= w.From);
            foreach (var w in _fast)
            {
                if (w.From <= nowMs) { inside = true; return 0; }
                if (next is null || w.From - nowMs < next) next = w.From - nowMs;
            }
        }
        return next;
    }

    private readonly List<SensorSample> _samples = [];
    private readonly object _lock = new();
    private readonly ManualResetEventSlim _stop = new(false);
    private Thread? _thread;
    private int _failed, _hot;
    private FileStream? _file;
    private volatile bool _trip;
    private string? _lastError;

    /// <summary>Grund für einen Abbruch oder null. Wird vom Prozesswächter regelmässig abgefragt.</summary>
    public string? AbortReason => _trip
        ? string.Create(CultureInfo.InvariantCulture, $"Temperatur {Math.Max(TripSamples - 1, 1) * interval.TotalSeconds:0.#} s durchgehend bei oder über {limitC:F0} °C")
        : null;

    public void Start()
    {
        if (_thread is not null) throw new InvalidOperationException("Recorder läuft bereits.");
        _thread = new Thread(Loop) { IsBackground = true, Name = "CoTuner-Sensoren" };
        _thread.Start();
    }

    /// <summary>Beendet die Messung und wartet, bis kein Sensorzugriff mehr läuft.</summary>
    public SensorSummary Stop()
    {
        _stop.Set();
        if (_thread is not null && !_thread.Join(TimeSpan.FromSeconds(30)))
            lock (_lock) _lastError = "Sensorabfrage hat sich nicht beendet";
        lock (_lock) return SensorSummary.From(_samples.ToList(), _failed, _trip, _lastError);
    }

    private void Loop()
    {
        var now = utcNow ?? (() => DateTime.UtcNow);
        StreamWriter? csv = null;
        try
        {
            if (csvPath is not null)
            {
                try
                {
                    _file = new FileStream(csvPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                    csv = new StreamWriter(_file, new UTF8Encoding(false));
                    csv.WriteLine(CsvHeader);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    lock (_lock) _lastError = "Sensor-CSV nicht schreibbar: " + ex.Message;
                }
            }
            var handles = new[] { _stop.WaitHandle, _wake };
            var nextGrid = Ticks;
            var gridMs = (long)interval.TotalMilliseconds;
            while (true)
            {
                var at = Ticks;
                var grid = at >= nextGrid;
                NextFast(at, out var inside);
                if (grid || inside)
                {
                    try
                    {
                        var sample = SensorMapping.Map(now(), source.Read());
                        var max = sample.MaxTemperatureC;
                        if (max is { } m && m >= limitC)
                        {
                            if (_hot == 0) _hotSince = at;
                            _hot++;
                            // Zeitregel: zwei Messabstände durchgehend heiss; die Mindestzahl an Messpunkten verhindert, dass
                            // bei sehr kurzem Raster ein einzelner Ausreisser genügt. Ein Viertel Abstand Spielraum für die Uhr.
                            if (_hot >= TripSamples && at - _hotSince >= (TripSamples - 1) * gridMs - gridMs / 4) _trip = true;
                        }
                        else _hot = 0;
                        WriteCsv(csv, sample, grid);
                        if (grid)
                        {
                            int number;
                            lock (_lock)
                            {
                                _samples.Add(sample);
                                number = _samples.Count;
                            }
                            onSample?.Invoke(number, sample); // Anzeige; wirft sie, zählt das als Lesefehler und nichts weiter
                        }
                        else Interlocked.Increment(ref _fastSamples);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        // Fremdbibliothek: jede Ausnahme ist ein Lesefehler, kein Programmabbruch.
                        lock (_lock)
                        {
                            _failed++;
                            _lastError = ex.GetType().Name + ": " + ex.Message;
                        }
                    }
                    if (grid) nextGrid = Math.Max(nextGrid + gridMs, at); // nie Messpunkte nachholen
                }
                var after = Ticks;
                var wait = Math.Max(0, nextGrid - after);
                if (NextFast(after, out var stillInside) is { } untilFast)
                    wait = Math.Min(wait, stillInside ? Math.Max(1, (long)FastInterval.TotalMilliseconds - (after - at)) : untilFast);
                if (grid && gridMs == 0) wait = 0;
                if (WaitHandle.WaitAny(handles, (int)Math.Min(wait, int.MaxValue)) == 0) break;
            }
        }
        finally
        {
            try { csv?.Dispose(); }
            catch (IOException) { /* Messwerte liegen zusätzlich im Speicher vor */ }
        }
    }

    public const string CsvHeader = "zeit_utc;tctl_c;ccd_c;leistung_w;takt_mhz;takt_effektiv_mhz;last_prozent;kernleistung_w;vid_v;art";
    public const string GridMark = "raster", FastMark = "schnell";

    private void WriteCsv(StreamWriter? csv, SensorSample s, bool grid)
    {
        if (csv is null) return;
        var inv = CultureInfo.InvariantCulture;
        static string Map(IReadOnlyDictionary<int, double> d) =>
            string.Join(" ", d.Select(kv => string.Create(CultureInfo.InvariantCulture, $"{kv.Key}={kv.Value:F1}")));
        try
        {
            csv.WriteLine(string.Join(";", s.TimeUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", inv),
                s.TctlC?.ToString("F1", inv) ?? "", Map(s.CcdC), s.PackageW?.ToString("F1", inv) ?? "", Map(s.CoreClockMHz), Map(s.CoreEffectiveMHz), Map(s.CoreLoadPct), Map(s.CorePowerW),
                string.Join(" ", s.CoreVidV.Select(kv => string.Create(inv, $"{kv.Key}={kv.Value:F3}"))), grid ? GridMark : FastMark));
            csv.Flush();
            // Bis auf den Datenträger: Friert der Rechner im nächsten Augenblick ein, sind die Messpunkte davor erhalten.
            _file?.Flush(flushToDisk: true);
        }
        catch (IOException ex)
        {
            lock (_lock) _lastError = "Sensor-CSV nicht schreibbar: " + ex.Message;
        }
    }
}
