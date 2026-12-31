using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace CoTuner.Cli;

/// <summary>Ausgang des Speicherdialogs: gewählter Pfad, abgebrochen (beides null) oder nicht verfügbar (Grund).</summary>
public readonly record struct SaveChoice(string? Path, string? Problem);

/// <summary>
/// Der Speicherdialog von Windows (GetSaveFileNameW aus comdlg32). Direkt aufgerufen statt über Windows Forms, weil das eine
/// zusätzliche .NET-Laufzeit (Desktop) verlangen würde. Der Dialog wählt nur einen Pfad; geschrieben wird hier nichts.
/// </summary>
public static class SaveDialog
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct OpenFileName
    {
        public int StructSize;
        public IntPtr Owner, Instance;
        [MarshalAs(UnmanagedType.LPWStr)] public string Filter;
        public IntPtr CustomFilter;
        public int MaxCustomFilter, FilterIndex;
        public IntPtr File;
        public int MaxFile;
        public IntPtr FileTitle;
        public int MaxFileTitle;
        [MarshalAs(UnmanagedType.LPWStr)] public string? InitialDir;
        [MarshalAs(UnmanagedType.LPWStr)] public string Title;
        public int Flags;
        public short FileOffset, FileExtension;
        [MarshalAs(UnmanagedType.LPWStr)] public string DefaultExtension;
        public IntPtr CustomData, Hook, TemplateName, Reserved;
        public int ReservedInt, FlagsEx;
    }

    private const int OverwritePrompt = 0x2, HideReadOnly = 0x4, NoChangeDir = 0x8, PathMustExist = 0x800, Explorer = 0x80000;
    private const int MaxPath = 32768;

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetSaveFileNameW")] private static extern bool GetSaveFileName(ref OpenFileName options);
    [DllImport("comdlg32.dll")] private static extern int CommDlgExtendedError();
    [DllImport("kernel32.dll")] private static extern IntPtr GetConsoleWindow();

    /// <summary>
    /// Zeigt den Dialog und wartet, bis er geschlossen ist. Wirft nie: Jeder Fehler kommt als Text zurück, damit er weder das
    /// Menü noch das bereits gespeicherte Blatt im Laufordner berührt.
    /// </summary>
    public static SaveChoice Ask(string title, string suggestedName)
    {
        if (!OperatingSystem.IsWindows()) return new(null, "Den Speicherdialog gibt es nur unter Windows.");
        var result = new SaveChoice(null, null);
        try
        {
            // Der Dialog der Windows-Oberfläche verlangt einen Thread im Modus STA; der Hauptthread der Konsole ist keiner.
            var thread = new Thread(() =>
            {
                try { if (OperatingSystem.IsWindows()) result = Show(title, suggestedName); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { result = new(null, ex.GetType().Name + ": " + ex.Message); }
            }) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return new(null, ex.GetType().Name + ": " + ex.Message); }
        return result;
    }

    [SupportedOSPlatform("windows")]
    private static SaveChoice Show(string title, string suggestedName)
    {
        var buffer = Marshal.AllocHGlobal(MaxPath * sizeof(char));
        try
        {
            var name = (suggestedName + "\0").ToCharArray();
            Marshal.Copy(name, 0, buffer, name.Length);
            var options = new OpenFileName
            {
                StructSize = Marshal.SizeOf<OpenFileName>(),
                Owner = GetConsoleWindow(), // damit der Dialog vor dem Fenster des Programms erscheint
                Filter = "Textdatei (*.txt)\0*.txt\0Alle Dateien (*.*)\0*.*\0",
                FilterIndex = 1,
                File = buffer,
                MaxFile = MaxPath,
                InitialDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Title = title,
                Flags = Explorer | OverwritePrompt | PathMustExist | HideReadOnly | NoChangeDir,
                DefaultExtension = "txt",
            };
            if (GetSaveFileName(ref options)) return new(Marshal.PtrToStringUni(buffer), null);
            var error = CommDlgExtendedError();
            return error == 0 ? new(null, null) : new(null, $"Windows meldet Fehler 0x{error:X4} beim Öffnen des Speicherdialogs.");
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
}
