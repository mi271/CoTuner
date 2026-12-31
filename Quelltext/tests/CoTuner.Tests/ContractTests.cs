using CoTuner.Cli;
using CoTuner.Core;

namespace CoTuner.Tests;

public class ContractTests
{
    // Ausgabe laut Projektübergabe, Abschnitt 5 (bestätigter Stand vor dem CO-Test).
    private const string OffsetsOutput = "Current PBO offsets:\r\n0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0\r\n";

    [Fact]
    public void Offsets_der_dokumentierten_Ausgabe_werden_gelesen()
    {
        Assert.Equal(new int[16], RyzenSmuCliContract.ParseOffsetsTerse(OffsetsOutput, 16));
        Assert.Equal([-10, 0, 5, -30], RyzenSmuCliContract.ParseOffsetsTerse("Current PBO offsets:\n-10,0,5,-30\n", 4));
    }

    [Theory]
    [InlineData("Current PBO offsets:\n0,0,0\n")]                                       // Kern fehlt stillschweigend
    [InlineData("0,0,0,0\n")]                                                           // Kopfzeile fehlt
    [InlineData("Current PBO offsets:\n0,0,x,0\n")]
    [InlineData("Current PBO offsets:\n\n")]
    [InlineData("Current PBO offsets:\n0,0,0,0\nYou have manually disabled cores. It is not possible to retrieve offset values while they are disabled.\n")]
    public void Unvollstaendige_oder_unerwartete_Offset_Ausgabe_wird_abgelehnt(string output) =>
        Assert.Throws<FormatException>(() => RyzenSmuCliContract.ParseOffsetsTerse(output, 4));

    [Fact]
    public void Scalar_und_Kernliste_werden_gelesen()
    {
        Assert.Equal(1, RyzenSmuCliContract.ParsePboScalar("Current PBO scalar: 1\r\n"));
        Assert.Throws<FormatException>(() => RyzenSmuCliContract.ParsePboScalar("scalar 1"));
        Assert.Equal([true, false, true],
            RyzenSmuCliContract.ParseEnabledCores("Core 0: Enabled\nCore 1: Disabled\nCore 2: Enabled\n"));
        Assert.Throws<FormatException>(() => RyzenSmuCliContract.ParseEnabledCores("Core 0: Enabled\nCore 2: Enabled\n"));
        Assert.Throws<FormatException>(() => RyzenSmuCliContract.ParseEnabledCores(""));
    }

    [Fact]
    public void Offset_Argument_entspricht_dem_Format_der_CLI()
    {
        Assert.Equal("0:-10,1:0,2:-5", RyzenSmuCliContract.FormatOffsetArgument([-10, 0, -5]));
        Assert.Throws<GuardViolationException>(() => RyzenSmuCliContract.FormatOffsetArgument([-51]));
        Assert.Throws<GuardViolationException>(() => RyzenSmuCliContract.FormatOffsetArgument([1]));
        Assert.Throws<GuardViolationException>(() => RyzenSmuCliContract.FormatOffsetArgument([]));
    }

    [Fact]
    public void Preflight_laesst_nur_lesende_Schalter_zu()
    {
        RyzenSmuCliContract.EnsureReadOnly(["--version", "--get-offsets-terse", "--get-pbo-scalar", "--get-enabled-cores", "--get-physical-cores"]);
        foreach (var forbidden in new[] { "--offset", "--set-pbo-scalar", "--disable-cores", "--enable-all-cores", "0:-10" })
            Assert.Throws<GuardViolationException>(() => RyzenSmuCliContract.EnsureReadOnly(["--get-offsets-terse", forbidden]));
        Assert.Empty(RyzenSmuCliContract.ReadOnlySwitches.Intersect(RyzenSmuCliContract.ForbiddenSwitches));
    }

    /// <summary>
    /// Der Produktivquelltext darf nur in einer Datei Prozesse starten (ProcessCommandRunner.cs):
    /// ryzen-smu-cli nach Prüfung auf lesende Schalter, y-cruncher mit fester Argumentliste. Native Aufrufe, WMI, Registry,
    /// Netzwerk und Fremdpakete sind nirgends erlaubt. Ein Schreibweg zur CPU existiert damit nicht.
    /// </summary>
    [Fact]
    public void Produktivcode_startet_Prozesse_nur_im_lesenden_Preflight_und_hat_keinen_Schreibweg()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "CoTuner.slnx"))) root = root.Parent;
        Assert.NotNull(root);
        var files = Directory.GetFiles(Path.Combine(root!.FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") &&
                        !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")).ToArray();
        Assert.True(files.Length >= 10);
        string[] processTokens = ["System.Diagnostics", "ProcessStartInfo", "Process.Start"];
        string[] neverAllowed =
        [
            "DllImport", "LibraryImport", "System.Management", "Microsoft.Win32", "DeviceIoControl", "unsafe ", "System.Net",
            "FormatOffsetArgument(", "\"--offset\"",
        ];
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            var text = File.ReadAllText(file);
            var isRunner = name == "ProcessCommandRunner.cs";
            if (name == "CpuTopology.cs")
            {
                // Einzige Ausnahme: eigene Prozessbindung lesen und setzen. Kein Prozessstart, kein Beenden.
                foreach (var token in new[] { "ProcessStartInfo", "Process.Start", ".Kill(", "GetProcesses", "GetProcessById" })
                    Assert.False(text.Contains(token, StringComparison.Ordinal), $"{name} enthält '{token}'");
                Assert.Equal(1, Count(text, "Process."));
                Assert.Contains("Process.GetCurrentProcess()", text);
            }
            else
            foreach (var token in processTokens)
                Assert.True(isRunner || !text.Contains(token, StringComparison.Ordinal), $"{name} enthält '{token}'");
            if (name == "Screen.cs")
            {
                // Eine von zwei Stellen mit Aufrufen der Windows-API: genau drei Funktionen aus kernel32, die nur die Betriebsart des
                // eigenen Konsolenfensters lesen und setzen (Steuerfolge "Verlauf löschen"). Kein Treiber, keine Hardware.
                Assert.Equal(3, Count(text, "DllImport(\"kernel32.dll\")"));
                Assert.Equal(3, Count(text, "extern "));
                foreach (var function in new[] { "GetStdHandle(int", "GetConsoleMode(IntPtr", "SetConsoleMode(IntPtr" })
                    Assert.Contains("extern " + (function.StartsWith("GetStd", StringComparison.Ordinal) ? "IntPtr " : "bool ") + function, text);
                foreach (var token in neverAllowed.Where(t => t != "DllImport"))
                    Assert.False(text.Contains(token, StringComparison.Ordinal), $"{name} enthält '{token}'");
            }
            else
            if (name == "SaveDialog.cs")
            {
                // Zweite Stelle mit Aufrufen der Windows-API: der Speicherdialog. Genau drei Funktionen; geschrieben wird dort nichts.
                Assert.Equal(3, Count(text, "[DllImport("));
                Assert.Equal(3, Count(text, "extern "));
                Assert.Equal(2, Count(text, "DllImport(\"comdlg32.dll\""));
                Assert.Equal(1, Count(text, "DllImport(\"kernel32.dll\""));
                foreach (var function in new[] { "extern bool GetSaveFileName(", "extern int CommDlgExtendedError(", "extern IntPtr GetConsoleWindow(" })
                    Assert.Contains(function, text);
                Assert.DoesNotContain("File.", text.Replace("System.File.", ""));
                foreach (var token in neverAllowed.Where(t => t != "DllImport"))
                    Assert.False(text.Contains(token, StringComparison.Ordinal), $"{name} enthält '{token}'");
            }
            else
            if (name != "RyzenSmuCliContract.cs") // dort ist die Formatfunktion definiert, aber nirgends verwendet
                foreach (var token in neverAllowed)
                    Assert.False(text.Contains(token, StringComparison.Ordinal) && !(isRunner && token == "\"--offset\""), $"{name} enthält '{token}'");
            if (isRunner)
            {
                // Genau ein Prozessstart, erreichbar über genau zwei Eingänge mit eigener Prüfung davor.
                Assert.Equal(1, Count(text, "Process.Start("));
                Assert.Equal(4, Count(text, "ProcessHost.Run("));
                Assert.Contains("internal static class ProcessHost", text);
                var smu = text[text.IndexOf("public sealed class ProcessCommandRunner", StringComparison.Ordinal)..text.IndexOf("public sealed class YCruncherLauncher", StringComparison.Ordinal)];
                var yc = text[text.IndexOf("public sealed class YCruncherLauncher", StringComparison.Ordinal)..text.IndexOf("public interface IEventLogQuery", StringComparison.Ordinal)];
                var ev = text[text.IndexOf("public sealed class EventLogQueryRunner", StringComparison.Ordinal)..text.IndexOf("public interface ISmuSingleCoreWriter", StringComparison.Ordinal)];
                // Einziger Schreibweg: ein Kern, nur die Werte 0 und -1, Prüfung vor dem Start.
                var wr = text[text.IndexOf("public sealed class SmuSingleCoreWriter", StringComparison.Ordinal)..];
                Assert.Equal(1, Count(text, "\"--offset\""));
                // Der freigegebene Umfang steht wörtlich im Quelltext; jede Änderung daran muss hier auffallen.
                Assert.Contains("public const int MaxCore = 15;", wr);
                Assert.Contains("public const int HardFloor = -50;", wr);
                Assert.Contains("core is >= 0 and <= MaxCore && offset is >= HardFloor and <= 0;", wr);
                Assert.True(wr.IndexOf("if (!IsAllowed(core, offset)) throw", StringComparison.Ordinal) < wr.IndexOf("ProcessHost.Run(", StringComparison.Ordinal));
                Assert.Equal(2, Count(wr, "psi.ArgumentList.Add("));
                // wevtutil: nur der lesende Befehl "qe" auf "System", Programm aus dem Windows-Systemordner.
                Assert.Contains("\"qe\", \"System\", \"/q:\" + SystemEventLog.BuildQuery(wheaOnly, sinceUtc), \"/f:xml\"", ev);
                Assert.Contains("Environment.SpecialFolder.System), \"wevtutil.exe\")", ev);
                foreach (var verb in new[] { "\"cl\"", "\"sl\"", "\"im\"", "\"um\"", "\"epl\"", "\"al\"", "clear-log", "set-log" })
                    Assert.DoesNotContain(verb, ev);
                Assert.Contains("RyzenSmuCliContract.EnsureReadOnly(arguments);", smu);
                Assert.True(smu.IndexOf("EnsureReadOnly", StringComparison.Ordinal) < smu.IndexOf("ProcessHost.Run(", StringComparison.Ordinal));
                Assert.True(yc.IndexOf("ist keine vorhandene Datei im mitgelieferten y-cruncher-Ordner", StringComparison.Ordinal) < yc.IndexOf("ProcessHost.Run(", StringComparison.Ordinal));
                // y-cruncher erhält ausschließlich die feste Argumentliste; der Aufrufer kann keine Argumente einschleusen.
                Assert.DoesNotContain("Arguments", yc.Replace("psi.ArgumentList.Add(a)", ""));
                Assert.Contains("UseShellExecute = false", text);
            }
            else
            {
                Assert.False(text.Contains("ProcessHost", StringComparison.Ordinal), $"{name} verwendet ProcessHost");
            }
        }
        // Der Schreibweg wird nur vom Schreibtest benutzt, nicht von Suche, Ablauf oder Lasttest.
        var writerUsers = files.Where(f => File.ReadAllText(f).Contains("SetSingleCore(", StringComparison.Ordinal)).Select(f => Path.GetFileName(f)!).OrderBy(n => n).ToArray();
        Assert.Equal(new[] { "ProcessCommandRunner.cs", "SmuSearchPort.cs", "SmuWriteTest.cs" }, writerUsers);
        var writerCreators = files.Where(f => File.ReadAllText(f).Contains("new SmuSingleCoreWriter(", StringComparison.Ordinal)).Select(f => Path.GetFileName(f)!).ToArray();
        Assert.Equal(new[] { "Program.cs" }, writerCreators);
        // ISmuPort hat genau zwei Implementierungen: die Simulation und den Suchlauf, der nur über den beschränkten Schreibweg schreibt.
        var smuImplementations = files.Where(f => File.ReadAllText(f).Contains(": ISmuPort", StringComparison.Ordinal)).Select(f => Path.GetFileName(f)!).OrderBy(n => n).ToArray();
        Assert.Equal(new[] { "SimWorld.cs", "SmuSearchPort.cs" }, smuImplementations);
        // Der Suchlauf auf der echten CPU wird nur vom Befehl "tune" zusammengesetzt.
        Assert.Equal(new[] { "Program.cs" }, files.Where(f => File.ReadAllText(f).Contains("new CliSmuPort(", StringComparison.Ordinal)).Select(f => Path.GetFileName(f)!).ToArray());
        // Genau eine Fremdbibliothek, auf eine Version festgelegt, in genau einem Projekt (Sensoren, nur lesend).
        foreach (var proj in Directory.GetFiles(Path.Combine(root.FullName, "src"), "*.csproj", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(proj);
            if (Path.GetFileName(proj) == "CoTuner.Sensors.csproj")
            {
                Assert.Equal(1, Count(text, "<PackageReference"));
                Assert.Contains("<PackageReference Include=\"LibreHardwareMonitorLib\" Version=\"[0.9.6]\" />", text);
            }
            else Assert.DoesNotContain("PackageReference", text);
        }
        // Die Sensorbibliothek wird nur in einer Datei verwendet; Suche, Ablauf und SMU-Zugriff kennen sie nicht.
        var lhmUsers = files.Where(f => File.ReadAllText(f).Contains("LibreHardwareMonitor.", StringComparison.Ordinal)).Select(f => Path.GetFileName(f)!).ToArray();
        Assert.Equal(new[] { "LhmCpuSensors.cs" }, lhmUsers);
    }

    private static int Count(string text, string token)
    {
        var n = 0;
        for (var i = text.IndexOf(token, StringComparison.Ordinal); i >= 0; i = text.IndexOf(token, i + 1, StringComparison.Ordinal)) n++;
        return n;
    }

    [Fact]
    public void Kommandozeile_fuehrt_Dry_Run_aus_und_ueberschreibt_keinen_vorhandenen_Lauf()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "CoTuner.slnx"))) root = root.Parent;
        var scenario = Path.Combine(root!.FullName, "scenarios", "beispiel-16-kerne.json");
        var dir = Directory.CreateTempSubdirectory("cotuner-test-").FullName;
        try
        {
            Assert.Equal(0, Program.Main(["dry-run", "--scenario", scenario, "--seed", "1", "--out", dir]));
            foreach (var f in new[] { "checkpoint.json", "events.jsonl", "bericht.txt", "ergebnis.csv", "config.json" })
                Assert.True(File.Exists(Path.Combine(dir, f)), f);
            Assert.Contains("DRY-RUN", File.ReadAllText(Path.Combine(dir, "bericht.txt")));
            Assert.Equal(2, Program.Main(["dry-run", "--scenario", scenario, "--seed", "1", "--out", dir]));
            Assert.Equal(2, Program.Main(["dry-run", "--scenario", scenario, "--apply", "yes"]));
            Assert.Equal(2, Program.Main(["apply"]));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
