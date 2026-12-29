using System.Globalization;
using System.Text;
using CoTuner.Core;

namespace CoTuner.Preflight;

/// <summary>
/// Liest während eines Testschritts in festem Abstand die Sensoren, schreibt jeden Messpunkt in eine
/// CSV-Datei und meldet Übertemperatur. Nur lesend. Ein Lesefehler beendet weder den Recorder noch das
/// Programm; er wird gezählt.
///
/// Übertemperatur: die höchste gelesene Temperatur liegt in <see cref="TripSamples"/> aufeinander
/// folgenden Messpunkten bei oder über dem Grenzwert. Ein einzelner Ausreisser löst nicht aus.
/// </summary>
public sealed class SensorRecorder(ISensorSource source, double limitC, TimeSpan interval, string? csvPath, Func<DateTime>? utcNow = null,
    Action<int, SensorSample>? onSample = null)
{
    public const int TripSamples = 3;

    private readonly List<SensorSample> _samples = [];
    private readonly object _lock = new();
    private readonly ManualResetEventSlim _stop = new(false);
    private Thread? _thread;
    private int _failed, _hot;
    private volatile bool _trip;
    private string? _lastError;

    /// <summary>Grund für einen Abbruch oder null. Wird vom Prozesswächter regelmässig abgefragt.</summary>
    public string? AbortReason => _trip
        ? string.Create(CultureInfo.InvariantCulture, $"Temperatur {TripSamples} Messpunkte in Folge bei oder über {limitC:F0} °C")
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
                    csv = new StreamWriter(new FileStream(csvPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(false));
                    csv.WriteLine("zeit_utc;tctl_c;ccd_c;leistung_w;takt_mhz;takt_effektiv_mhz;last_prozent;kernleistung_w;vid_v");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    lock (_lock) _lastError = "Sensor-CSV nicht schreibbar: " + ex.Message;
                }
            }
            do
            {
                try
                {
                    var sample = SensorMapping.Map(now(), source.Read());
                    int number;
                    lock (_lock)
                    {
                        _samples.Add(sample);
                        number = _samples.Count;
                    }
                    var max = sample.MaxTemperatureC;
                    _hot = max is { } m && m >= limitC ? _hot + 1 : 0;
                    if (_hot >= TripSamples) _trip = true;
                    WriteCsv(csv, sample);
                    onSample?.Invoke(number, sample); // Anzeige; wirft sie, zählt das als Lesefehler und nichts weiter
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
            } while (!_stop.Wait(interval));
        }
        finally
        {
            try { csv?.Dispose(); }
            catch (IOException) { /* Messwerte liegen zusätzlich im Speicher vor */ }
        }
    }

    private void WriteCsv(StreamWriter? csv, SensorSample s)
    {
        if (csv is null) return;
        var inv = CultureInfo.InvariantCulture;
        static string Map(IReadOnlyDictionary<int, double> d) =>
            string.Join(" ", d.Select(kv => string.Create(CultureInfo.InvariantCulture, $"{kv.Key}={kv.Value:F1}")));
        try
        {
            csv.WriteLine(string.Join(";", s.TimeUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", inv),
                s.TctlC?.ToString("F1", inv) ?? "", Map(s.CcdC), s.PackageW?.ToString("F1", inv) ?? "", Map(s.CoreClockMHz), Map(s.CoreEffectiveMHz), Map(s.CoreLoadPct), Map(s.CorePowerW),
                string.Join(" ", s.CoreVidV.Select(kv => string.Create(inv, $"{kv.Key}={kv.Value:F3}")))));
            csv.Flush();
        }
        catch (IOException ex)
        {
            lock (_lock) _lastError = "Sensor-CSV nicht schreibbar: " + ex.Message;
        }
    }
}
