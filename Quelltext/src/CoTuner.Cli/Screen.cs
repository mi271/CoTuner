namespace CoTuner.Cli;

/// <summary>Leert das Konsolenfenster samt Verlauf, damit nach der Rückkehr ins Menü nicht zurückgeblättert werden kann.</summary>
public static class Screen
{
    /// <summary>Steuerfolge: Verlauf löschen (ED 3), Cursor nach oben links.</summary>
    public const string EraseScrollback = "\u001b[3J\u001b[H";
    private const int StdOutputHandle = -11;
    private const uint EnableVirtualTerminalProcessing = 0x0004;

    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int handle);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool GetConsoleMode(IntPtr handle, out uint mode);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool SetConsoleMode(IntPtr handle, uint mode);

    private static uint? _originalMode;

    /// <summary>
    /// Sorgt dafür, dass die Konsole Steuerfolgen auswertet, und sagt, ob sie es tut. Gebraucht für den genauen Blauton der
    /// Überschriften. Geprüft wird vor jeder solchen Ausgabe, denn ein anderes Programm im selben Fenster kann die Betriebsart
    /// ändern; ohne sie stünden die Steuerzeichen als Text da. Beim Beenden kommt die ursprüngliche Betriebsart zurück.
    /// </summary>
    public static bool SequencesOn()
    {
        if (!OperatingSystem.IsWindows()) return true;
        try
        {
            var handle = GetStdHandle(StdOutputHandle);
            if (!GetConsoleMode(handle, out var mode)) return false;
            if ((mode & EnableVirtualTerminalProcessing) != 0) return true;
            if (!SetConsoleMode(handle, mode | EnableVirtualTerminalProcessing)) return false;
            if (_originalMode is null)
            {
                _originalMode = mode;
                AppDomain.CurrentDomain.ProcessExit += (_, _) => SetConsoleMode(handle, _originalMode.Value);
            }
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    /// <summary>
    /// Bei umgeleiteter Ausgabe geschieht nichts. Sonst zuerst Console.Clear (im klassischen Konsolenfenster wird damit der
    /// ganze Puffer geleert). Windows Terminal behält dabei unter Umständen den Verlauf, deshalb folgt die Steuerfolge
    /// "Verlauf löschen". Sie wird nur gesendet, wenn die Konsole Steuerfolgen auswertet; dazu wird die Betriebsart nur
    /// für diese eine Ausgabe eingeschaltet und danach zurückgestellt. Schlägt etwas fehl, bleibt es beim einfachen Leeren.
    /// </summary>
    public static void Reset()
    {
        if (Console.IsOutputRedirected) return;
        try { Console.Clear(); } catch (IOException) { /* Anzeige geht auch ohne Leeren */ }
        if (!OperatingSystem.IsWindows()) return; // .NET sendet unter Linux und macOS die Folge bereits mit Console.Clear
        try
        {
            var handle = GetStdHandle(StdOutputHandle);
            if (!GetConsoleMode(handle, out var mode)) return;
            var had = (mode & EnableVirtualTerminalProcessing) != 0;
            if (!had && !SetConsoleMode(handle, mode | EnableVirtualTerminalProcessing)) return;
            Console.Out.Write(EraseScrollback);
            Console.Out.Flush();
            if (!had) SetConsoleMode(handle, mode);
        }
        catch (Exception ex) when (ex is IOException or DllNotFoundException or EntryPointNotFoundException) { /* ohne Folgen */ }
    }
}
