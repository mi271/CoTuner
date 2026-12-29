using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CoTuner.Core;

/// <summary>
/// Checkpoint als JSON-Datei. Geschrieben wird in eine temporäre Datei, auf den Datenträger geleert und
/// dann per Umbenennen ersetzt, damit nie ein halb geschriebener Checkpoint entsteht.
/// </summary>
public sealed class FileCheckpointStore(string path) : ICheckpointStore
{
    public TunerState? Load()
    {
        if (!File.Exists(path)) return null;
        try
        {
            var state = JsonSerializer.Deserialize<TunerState>(File.ReadAllText(path), Json.Options)
                        ?? throw new JsonException("leer");
            if (state.SchemaVersion != 1) throw new JsonException($"unbekannte SchemaVersion {state.SchemaVersion}");
            return state;
        }
        catch (JsonException ex)
        {
            // Ein unlesbarer Checkpoint wird nie stillschweigend durch einen Neustart ersetzt.
            throw new TunerStartException($"Checkpoint '{path}' ist nicht lesbar ({ex.Message}). Manuelle Prüfung nötig.");
        }
    }

    public void Save(TunerState state)
    {
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(JsonSerializer.SerializeToUtf8Bytes(state, Json.Options));
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }
}

public sealed class InMemoryCheckpointStore : ICheckpointStore
{
    private string? _json;
    public int Saves { get; private set; }
    public TunerState? Load() => _json is null ? null : JsonSerializer.Deserialize<TunerState>(_json, Json.Options);
    public void Save(TunerState state)
    {
        _json = JsonSerializer.Serialize(state, Json.Options);
        Saves++;
    }
}

/// <summary>
/// Ereignisprotokoll im JSON-Lines-Format: eine Zeile je Ereignis mit laufender Nummer und Zeitpunkt.
/// Über alle Zeilen wird ein SHA-256 gebildet; zwei Läufe mit gleicher Konfiguration und gleichem Seed
/// müssen denselben Hash liefern.
/// </summary>
public sealed class JsonlEventLog : IEventLog, IDisposable
{
    private readonly IClock _clock;
    private readonly FileStream? _file;
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private int _seq;

    public List<string> Lines { get; } = [];

    public JsonlEventLog(IClock clock, string? path = null)
    {
        _clock = clock;
        if (path is not null) _file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
    }

    public void Write(string type, object data)
    {
        var line = JsonSerializer.Serialize(
            new { seq = ++_seq, tMinutes = Math.Round(_clock.NowMinutes, 3), type, data }, Json.Compact);
        Lines.Add(line);
        _hash.AppendData(Encoding.UTF8.GetBytes(line + "\n"));
        if (_file is not null)
        {
            // Bis auf den Datenträger schreiben: Nach einem Einfrieren des Rechners muss der Eintrag noch da sein.
            _file.Write(Encoding.UTF8.GetBytes(line + "\n"));
            _file.Flush(flushToDisk: true);
        }
    }

    public string HashHex() => Convert.ToHexString(_hash.GetCurrentHash()).ToLowerInvariant();

    public void Dispose()
    {
        _file?.Dispose();
        _hash.Dispose();
    }
}
