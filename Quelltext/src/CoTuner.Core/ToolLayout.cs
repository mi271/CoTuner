using System.Security.Cryptography;
using System.Text.Json;

namespace CoTuner.Core;

/// <summary>
/// Feste Ordnerstruktur des Pakets: Jedes Hilfsprogramm liegt in einem eigenen Unterordner des
/// Hauptordners. Der Hauptordner wird an der Datei tools-manifest.json erkannt.
/// </summary>
public sealed class ToolLayout(string root)
{
    public const string ManifestFileName = "tools-manifest.json";

    public string Root { get; } = Path.GetFullPath(root);
    public string ManifestPath => Path.Combine(Root, ManifestFileName);
    public string RyzenSmuCliDir => Path.Combine(Root, "ryzen-smu-cli");
    public string RyzenSmuCliExe => Path.Combine(RyzenSmuCliDir, "ryzen-smu-cli.exe");
    public string YCruncherDir => Path.Combine(Root, "y-cruncher");
    public string YCruncherExe => Path.Combine(YCruncherDir, "y-cruncher.exe");
    /// <summary>Zen-5-Binary; dieselbe, die die Protokolle eines Ryzen 9 9950X3D ausweisen.</summary>
    /// <summary>
    /// Binary für die leichte Last: x64 mit SSE3, ohne AVX. Laut Beschreibung im Projekt CoreCycler (sp00n, Version 0.11.0.3) erzeugen die
    /// alten Binaries am wenigsten Wärme und damit den höchsten Takt. Die 32-Bit-Binary "00-x86" wird nicht verwendet,
    /// weil sie eine zusätzliche 32-Bit-Laufzeitbibliothek voraussetzen kann.
    /// </summary>
    public string YCruncherLightBinary => Path.Combine(YCruncherDir, "Binaries", "05-A64 ~ Kasumi.exe");
    public string YCruncherZen5Binary => Path.Combine(YCruncherDir, "Binaries", "24-ZN5 ~ Komari.exe");

    /// <summary>Sucht vom Startordner aufwärts nach dem Hauptordner.</summary>
    public static ToolLayout? Find(string startDirectory)
    {
        for (var dir = new DirectoryInfo(Path.GetFullPath(startDirectory)); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, ManifestFileName)))
                return new ToolLayout(dir.FullName);
        return null;
    }
}

public sealed record ToolEntry
{
    public string Name { get; init; } = "";
    /// <summary>Unterordner im Hauptordner.</summary>
    public string Folder { get; init; } = "";
    public string Version { get; init; } = "";
    public string Source { get; init; } = "";
    public string License { get; init; } = "";
    /// <summary>Gegenüber der Quelle bewusst weggelassene Dateien oder Ordner, jeweils mit Begründung.</summary>
    public List<string> Removed { get; init; } = [];
    /// <summary>Relativer Pfad (mit '/') -> SHA-256 in Kleinbuchstaben.</summary>
    public SortedDictionary<string, string> Files { get; init; } = new(StringComparer.Ordinal);
}

/// <param name="Unreadable">
/// Vorhandene Dateien, die sich nicht lesen liessen (gesperrt, Zugriff verweigert, vom Virenschutz
/// blockiert), jeweils mit der Meldung des Betriebssystems. Über ihren Inhalt ist nichts bekannt.
/// </param>
public sealed record ToolCheck(string Tool, int FilesExpected, List<string> Missing, List<string> Changed,
    List<string> Unexpected, List<string> Unreadable)
{
    public bool Ok => Missing.Count == 0 && Changed.Count == 0 && Unexpected.Count == 0 && Unreadable.Count == 0;
}

/// <summary>
/// Verzeichnis aller mitgelieferten Dateien der Hilfsprogramme mit Prüfsummen. Damit lässt sich jederzeit
/// feststellen, ob die Dateien im Paket noch denen aus der angegebenen Quelle entsprechen.
/// </summary>
public sealed record ToolManifest
{
    public int SchemaVersion { get; init; } = 1;
    public string Note { get; init; } = "";
    public List<ToolEntry> Tools { get; init; } = [];

    public static ToolManifest Load(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<ToolManifest>(File.ReadAllText(path), Json.Options)
                   ?? throw new JsonException("leer");
        }
        catch (JsonException ex)
        {
            throw new TunerStartException($"Manifest '{path}' ist nicht lesbar: {ex.Message}");
        }
    }

    public ToolEntry? Find(string name) => Tools.FirstOrDefault(t => t.Name == name);

    /// <summary>
    /// Vergleicht einen Ordner Datei für Datei mit dem Manifest. Liest nur, ändert nichts und wirft
    /// bei nicht lesbaren Dateien nicht: Diese werden als eigener Befund gemeldet, die übrigen weiter geprüft.
    /// </summary>
    public static ToolCheck Verify(ToolEntry entry, string root)
    {
        var (actual, unreadable) = ScanTree(Path.Combine(root, entry.Folder));
        var unreadablePaths = unreadable.Keys.ToHashSet(StringComparer.Ordinal);
        var missing = entry.Files.Keys.Where(f => !actual.ContainsKey(f) && !unreadablePaths.Contains(f)).ToList();
        var changed = entry.Files.Where(f => actual.TryGetValue(f.Key, out var h) && h != f.Value).Select(f => f.Key).ToList();
        var unexpected = actual.Keys.Concat(unreadablePaths).Where(f => !entry.Files.ContainsKey(f)).OrderBy(f => f, StringComparer.Ordinal).ToList();
        return new ToolCheck(entry.Name, entry.Files.Count, missing, changed, unexpected,
            unreadable.Select(u => $"{u.Key} ({u.Value})").ToList());
    }

    public static SortedDictionary<string, string> HashTree(string directory) => ScanTree(directory).Hashes;

    public static (SortedDictionary<string, string> Hashes, SortedDictionary<string, string> Unreadable) ScanTree(string directory)
    {
        var hashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var unreadable = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (!Directory.Exists(directory)) return (hashes, unreadable);

        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            string[] files, subdirs;
            try
            {
                files = Directory.GetFiles(dir);
                subdirs = Directory.GetDirectories(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                unreadable[Relative(directory, dir) + "/"] = ex.Message.Trim();
                continue;
            }
            foreach (var sub in subdirs) pending.Push(sub);
            foreach (var file in files)
            {
                var rel = Relative(directory, file);
                try
                {
                    using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                    hashes[rel] = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Zum Beispiel: von einem anderen Prozess gesperrt oder vom Virenschutz blockiert.
                    unreadable[rel] = ex.Message.Trim();
                }
            }
        }
        return (hashes, unreadable);
    }

    private static string Relative(string root, string path) =>
        Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
}
