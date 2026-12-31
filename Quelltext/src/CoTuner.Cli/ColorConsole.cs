using System.Text;
using CoTuner.Core;

namespace CoTuner.Cli;

/// <summary>
/// Färbt ganze Zeilen im Konsolenfenster nach ihrer Bedeutung. Benutzt die Farbfunktion der Konsole selbst
/// (Console.ForegroundColor), nur für den Blauton der Überschriften eine Steuerfolge. In Berichte und Dateien geht reiner Text.
/// Aus, wenn die Ausgabe umgeleitet ist oder die Umgebungsvariable NO_COLOR gesetzt ist.
/// </summary>
public sealed class ColorConsole(TextWriter inner) : TextWriter
{
    private readonly object _sync = new();

    public static bool Enabled { get; private set; }

    /// <summary>
    /// Die eingesetzte Instanz. Nötig, weil Console.SetOut den Writer in eine synchronisierende Hülle steckt: Console.Out
    /// ist danach nie vom Typ ColorConsole, und eine Typprüfung darauf schlug in 0.20.0 immer fehl (Menü ohne Farben).
    /// </summary>
    private static ColorConsole? _installed;

    public static void Install()
    {
        if (Console.IsOutputRedirected || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"))) return;
        _installed = new ColorConsole(Console.Out);
        Console.SetOut(_installed);
        Enabled = true;
    }

    /// <summary>
    /// Farbe der Überschriften: ein mittleres Blau (Entwurfsvorgabe, vorher helles Türkis). Der genaue Ton geht als
    /// Steuerfolge an die Konsole, damit er nicht von der Farbtabelle des Fensters abhängt. Versteht sie keine Steuerfolgen,
    /// bleibt DarkCyan; das ist in der Standardpalette heutiger Windows-Konsolen derselbe Ton (#3A96DD).
    /// </summary>
    public const ConsoleColor Accent = ConsoleColor.DarkCyan;
    public const string AccentOn = "\u001b[38;2;58;150;221m", AccentOff = "\u001b[39m";

    /// <summary>
    /// Die ganze Farbpalette. Jede Farbe hat genau eine Bedeutung: Grün = in Ordnung oder liest nur, Gelb = Achtung oder
    /// ändert Werte der CPU, Rot = Fehler, Blau (Accent) = Überschrift, Weiß = wichtig, Grau = alles Übrige. Normaler Text
    /// bleibt in der Farbe des Fensters. Alle Farben sind auf dunklem Hintergrund gut lesbar; das dunkle Standardblau und Magenta entfallen.
    /// </summary>
    public static ConsoleColor? ColorOf(Tone tone) => tone switch
    {
        Tone.Good or Tone.ReadOnly => ConsoleColor.Green,
        Tone.Bad => ConsoleColor.Red,
        Tone.Warn or Tone.Writes or Tone.Setting => ConsoleColor.Yellow,
        Tone.Heading or Tone.Installed => Accent,
        Tone.Strong => ConsoleColor.White,
        // Nebensächliches steht im normalen Grau des Fensters: Dunkelgrau war auf schwarzem Grund zu schwach lesbar.
        // Die Abstufung entsteht dadurch, dass Wichtiges weiß oder farbig ist.
        Tone.Dim => ConsoleColor.Gray,
        _ => null,
    };

    /// <summary>Schreibt Text in einer festen Bedeutung, ohne Zeilenende. Ohne Farbunterstützung erscheint derselbe Text ungefärbt.</summary>
    public static void Write(string text, Tone tone)
    {
        if (_installed is { } c)
        {
            c.Emit(text, ColorOf(tone));
            Transcript?.Write(text); // dieser Weg läuft an Console.Out vorbei, also auch an der Mitschrift dort
        }
        else Console.Write(text);
    }

    /// <summary>
    /// Wie <see cref="Write(string, Tone)"/>, aber ohne Mitschrift: für die Anzeige, die sich laufend selbst überschreibt.
    /// Ihr Inhalt gehört nicht ins Protokoll; dort steht der vollständige Text des Laufs.
    /// </summary>
    public static void WriteRaw(string text, Tone tone)
    {
        if (_installed is { } c) c.Emit(text, ColorOf(tone));
        else Console.Out.Write(text);
    }

    /// <summary>Mitschrift des Menüs (siehe <see cref="Transcript"/>); null, solange nichts mitgeschrieben wird.</summary>
    public static TextWriter? Transcript { get; set; }

    public static void WriteLine(string text, Tone tone) => Write(text + Environment.NewLine, tone);

    public override Encoding Encoding => inner.Encoding;

    /// <summary>Für Tests: eine Instanz mit eigener Farbfunktion statt der Konsole.</summary>
    public static ColorConsole ForTest(TextWriter inner, Action<ConsoleColor?> setColor)
    {
        var c = new ColorConsole(inner) { _setColor = setColor };
        _installed = c;
        return c;
    }

    public static void Uninstall() => _installed = null;

    private Action<ConsoleColor?>? _setColor;

    private void Emit(string text, ConsoleColor? color)
    {
        if (_setColor is { } set)
        {
            lock (_sync) { set(color); inner.Write(text); set(null); }
            return;
        }
        lock (_sync)
        {
            if (color is not { } c) { inner.Write(text); return; }
            if (c == Accent && Screen.SequencesOn()) { inner.Write(AccentOn + text + AccentOff); return; }
            var before = Console.ForegroundColor;
            try
            {
                Console.ForegroundColor = c;
                inner.Write(text);
            }
            finally
            {
                Console.ForegroundColor = before;
            }
        }
    }

    public override void Write(char value) { lock (_sync) inner.Write(value); }

    public override void Write(string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        var start = 0;
        while (start < value.Length)
        {
            var end = value.IndexOf('\n', start);
            if (end < 0) { Emit(value[start..], null); return; } // angefangene Zeile (Eingabeaufforderung): sofort und ungefärbt
            var line = value[start..(end + 1)];
            Emit(line, ColorOf(LineTone.Classify(line)));
            start = end + 1;
        }
    }

    public override void WriteLine(string? value) => Write((value ?? "") + Environment.NewLine);
    public override void WriteLine() { lock (_sync) inner.WriteLine(); }
    public override void Flush() { lock (_sync) inner.Flush(); }
}

/// <summary>
/// Mitschrift: reicht alles an die eigentliche Ausgabe weiter und schreibt denselben Text in eine Datei. Das Menü leert
/// das Fenster bei der Rückkehr; ohne Mitschrift wären Meldungen eines Laufs danach nicht mehr weiterzugeben.
/// Fehler beim Schreiben der Datei dürfen die Ausgabe am Bildschirm nie stören.
/// </summary>
public sealed class TranscriptTee(TextWriter inner, TextWriter file) : TextWriter
{
    public override Encoding Encoding => inner.Encoding;
    private void Copy(string text)
    {
        try { lock (file) file.Write(text); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException) { /* Bildschirm geht vor */ }
    }
    public override void Write(char value) { inner.Write(value); Copy(value.ToString()); }
    public override void Write(string? value) { if (string.IsNullOrEmpty(value)) return; inner.Write(value); Copy(value); }
    public override void WriteLine(string? value) { inner.WriteLine(value); Copy((value ?? "") + Environment.NewLine); }
    public override void WriteLine() { inner.WriteLine(); Copy(Environment.NewLine); }
    public override void Flush() => inner.Flush();
}
