using System.Text;
using CoTuner.Cli;
using CoTuner.Core;
using CoTuner.Preflight;

namespace CoTuner.Tests;

/// <summary>
/// Der y-cruncher-Adapter gegen einen nachgebildeten y-cruncher. Die Protokolltexte folgen dem Aufbau der
/// nachgebildeten Protokolle unter fixtures; Fehlerbilder sind nachgebildet, nicht gemessen.
/// </summary>
[Collection("Konsolenausgabe")] // leitet Console.Out um; gilt für den ganzen Prozess, daher nie gleichzeitig
public sealed class YCruncherAdapterTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cotuner-yc-").FullName;
    private readonly List<TimeSpan> _sleeps = [];
    private Action<int>? _onSleep;

    public void Dispose()
    {
        foreach (var s in _open) s.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private readonly List<FileStream> _open = [];

    private static string Log(IEnumerable<int> cpus, string body, bool finished = true)
    {
        var sb = new StringBuilder("\r\nComponent Stress Tester\r\n\r\n  0   Start Stress-Testing!\r\n\r\n\r\nAllocating Memory...\r\n");
        foreach (var c in cpus) sb.Append($"  Core {c,3}:   512 MiB  node 0 (100%)\r\n");
        sb.Append("\r\nIteration: 0  Total Elapsed Time: 1.2 seconds  ( 0.020 minutes )\r\n").Append(body);
        if (finished) sb.Append("\r\nTest Finished. Waiting for threads to terminate...\r\n");
        return sb.ToString();
    }

    private const string ThreePassed =
        "Running SVT: Passed  Test Speed:  5.13 * 10^10  bits / sec\r\nRunning N63: Passed  Test Speed:  1.11 * 10^10  bits / sec\r\nRunning VT3: Passed  Test Speed:  1.27 * 10^10  bits / sec\r\n";

    private sealed class FakeLauncher(Func<YCruncherInvocation, YCruncherProcessResult> run) : IYCruncherLauncher
    {
        public List<string> Running { get; } = [];
        public int Calls { get; private set; }
        public YCruncherProcessResult Run(YCruncherInvocation invocation)
        {
            Calls++;
            return run(invocation);
        }
        public IReadOnlyList<string> RunningInstances() => Running;
    }

    private static YCruncherProcessResult Exit(int code, double seconds = 61) => new(code, false, true, null, seconds, "", "", []);

    private static readonly StressRequest Core1 = new()
    {
        LogicalCpus = [2, 3], SecondsPerTest = 20, SecondsTotal = 60, TotalMemoryBytes = 1024L * 1024 * 1024,
    };

    private YCruncherStressAdapter Adapter(FakeLauncher l) => new(l, "unbenutzt", _dir, "t1", new RetryPolicy(), d =>
    {
        _sleeps.Add(d);
        _onSleep?.Invoke(_sleeps.Count);
    });

    private FakeLauncher Writes(string content, int exitCode = 0) => new(inv =>
    {
        File.WriteAllText(inv.LogPath, content);
        return Exit(exitCode);
    });

    [Fact]
    public void Konfigurationsdatei_hat_den_Aufbau_aus_dem_CoreCycler_Skript()
    {
        var text = YCruncherStressConfig.Render(Core1);
        Assert.Equal(
            "{\r\n    Action : \"StressTest\"\r\n    StressTest : {\r\n        AllocateLocally : \"true\"\r\n        LogicalCores : [2 3]\r\n" +
            "        TotalMemory : 1073741824\r\n        SecondsPerTest : 20\r\n        SecondsTotal : 60\r\n        StopOnError : \"true\"\r\n" +
            "        Tests : [\r\n            \"SVT\"\r\n            \"N63\"\r\n            \"VT3\"\r\n        ]\r\n    }\r\n}\r\n", text);
    }

    [Fact]
    public void Ungueltige_Auftraege_werden_abgelehnt()
    {
        Assert.NotEmpty(YCruncherStressConfig.Validate(Core1 with { LogicalCpus = [] }));
        Assert.NotEmpty(YCruncherStressConfig.Validate(Core1 with { LogicalCpus = [2, 2] }));
        Assert.NotEmpty(YCruncherStressConfig.Validate(Core1 with { LogicalCpus = [64] }));
        Assert.NotEmpty(YCruncherStressConfig.Validate(Core1 with { Tests = ["SVT\"\n Action : \"x"] }));
        Assert.NotEmpty(YCruncherStressConfig.Validate(Core1 with { Tests = [] }));
        Assert.NotEmpty(YCruncherStressConfig.Validate(Core1 with { SecondsTotal = 0 }));
        Assert.NotEmpty(YCruncherStressConfig.Validate(Core1 with { TotalMemoryBytes = 1000 }));
        Assert.Empty(YCruncherStressConfig.Validate(Core1));
        Assert.Throws<GuardViolationException>(() => YCruncherStressConfig.Render(Core1 with { Tests = ["XYZ"] }));
        Assert.Throws<GuardViolationException>(() => YCruncherStressConfig.LogicalCpusOfCore(16, 16));
        Assert.Equal([16, 17], YCruncherStressConfig.LogicalCpusOfCore(8, 16));
    }

    [Fact]
    public void Verwendete_Prozessoren_werden_aus_einem_Protokoll_gelesen()
    {
        var file = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "fixtures", "ycruncher-nachgebildet"), "stresstest-*").First();
        Assert.Equal(Enumerable.Range(0, 32), YCruncherStressConfig.ParseAllocatedCpus(File.ReadAllText(file)));
        Assert.Empty(YCruncherStressConfig.ParseAllocatedCpus("kein Protokoll"));
    }

    [Fact]
    public void Sauberer_Lauf_ist_bestanden_und_alle_Dateien_bleiben_erhalten()
    {
        var l = Writes(Log([3, 2], ThreePassed));
        var r = Adapter(l).Run(1, 1, Core1);
        Assert.Equal(OutcomeKind.Pass, r.Observation.Kind);
        Assert.Equal(3, r.PassedTests);
        Assert.Equal([2, 3], r.AllocatedCpus);
        Assert.Equal(Path.Combine(_dir, "t1_trial-0001_attempt-01.log"), r.LogPath);
        Assert.True(File.Exists(r.LogPath));
        Assert.Contains("LogicalCores : [2 3]", File.ReadAllText(r.ConfigPath));
    }

    [Fact]
    public void Lauf_auf_anderen_Prozessoren_als_angefordert_gilt_nicht_als_bestanden()
    {
        var r = Adapter(Writes(Log(Enumerable.Range(0, 32), ThreePassed))).Run(1, 1, Core1);
        Assert.Equal(OutcomeKind.ToolError, r.Observation.Kind);
        Assert.Contains("statt auf [2 3]", r.Observation.Detail);
    }

    [Fact]
    public void Rechenfehler_wird_erkannt_auch_bei_Fehler_Exit_Code_und_falscher_Bindung()
    {
        var body = "Running SVT: Passed  Test Speed:  5.13 * 10^10  bits / sec\r\nRunning N63: Failed  Test Speed:  1.11 * 10^10  bits / sec\r\nErrors encountered. Stopping test...\r\n";
        Assert.Equal(OutcomeKind.ComputeError, Adapter(Writes(Log([2, 3], body, finished: false), exitCode: 1)).Run(1, 1, Core1).Observation.Kind);
        Assert.Equal(OutcomeKind.ComputeError, Adapter(Writes(Log([0, 1], body), exitCode: 0)).Run(2, 1, Core1).Observation.Kind);
    }

    [Fact]
    public void Unerwarteter_Prozessabbruch_ist_weder_bestanden_noch_Rechenfehler()
    {
        // Prozess stirbt mitten im Test: Protokoll ohne Abschlusszeile.
        var r = Adapter(Writes(Log([2, 3], "Running SVT: Passed  Test Speed:  5.13 * 10^10  bits / sec\r\n", finished: false), exitCode: -1073741819)).Run(1, 1, Core1);
        Assert.Equal(OutcomeKind.ToolError, r.Observation.Kind);
        // Vollständiges, fehlerfreies Protokoll, aber Fehler-Exit-Code: ebenfalls nicht bestanden.
        r = Adapter(Writes(Log([2, 3], ThreePassed), exitCode: 5)).Run(2, 1, Core1);
        Assert.Equal(OutcomeKind.ToolError, r.Observation.Kind);
        Assert.Contains("Exit-Code 5", r.Observation.Detail);
    }

    [Fact]
    public void Zeitueberschreitung_Startfehler_und_uebrig_gebliebene_Prozesse()
    {
        var hang = new FakeLauncher(_ => new YCruncherProcessResult(null, true, true, null, 180, "", "", []));
        Assert.Equal(OutcomeKind.Hang, Adapter(hang).Run(1, 1, Core1).Observation.Kind);

        var notKilled = new FakeLauncher(_ => new YCruncherProcessResult(null, true, false, null, 180, "", "", []));
        Assert.Equal(OutcomeKind.ToolError, Adapter(notKilled).Run(2, 1, Core1).Observation.Kind);

        var childLeft = new FakeLauncher(_ => new YCruncherProcessResult(null, true, true, null, 180, "", "", ["24-ZN5 ~ Komari.exe (PID 4711)"]));
        Assert.Equal(OutcomeKind.ToolError, Adapter(childLeft).Run(3, 1, Core1).Observation.Kind);

        var leftoverAfterExit = new FakeLauncher(inv =>
        {
            File.WriteAllText(inv.LogPath, Log([2, 3], ThreePassed));
            return new YCruncherProcessResult(0, false, true, null, 61, "", "", ["x.exe (PID 1)"]);
        });
        Assert.Equal(OutcomeKind.ToolError, Adapter(leftoverAfterExit).Run(4, 1, Core1).Observation.Kind);

        var noStart = new FakeLauncher(_ => new YCruncherProcessResult(null, false, false, "Zugriff verweigert", 0, "", "", []));
        var r = Adapter(noStart).Run(5, 1, Core1);
        Assert.Equal(OutcomeKind.ToolError, r.Observation.Kind);
        Assert.Contains("Zugriff verweigert", r.Observation.Detail);
    }

    [Fact]
    public void Voruebergehend_gesperrtes_Protokoll_wird_nach_Wartezeit_gelesen()
    {
        FileStream? locked = null;
        var l = new FakeLauncher(inv =>
        {
            File.WriteAllText(inv.LogPath, Log([2, 3], ThreePassed));
            locked = new FileStream(inv.LogPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            _open.Add(locked);
            return Exit(0);
        });
        _onSleep = n => { if (n == 2) locked!.Dispose(); };
        var r = Adapter(l).Run(1, 1, Core1);
        Assert.Equal(OutcomeKind.Pass, r.Observation.Kind);
        Assert.True(r.Log!.Attempts > 1);
    }

    [Fact]
    public void Dauerhaft_gesperrtes_fehlendes_und_verzoegert_geschriebenes_Protokoll()
    {
        var locked = new FakeLauncher(inv =>
        {
            File.WriteAllText(inv.LogPath, Log([2, 3], ThreePassed));
            _open.Add(new FileStream(inv.LogPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None));
            return Exit(0);
        });
        var r = Adapter(locked).Run(1, 1, Core1);
        Assert.Equal(OutcomeKind.ToolError, r.Observation.Kind);
        Assert.StartsWith("Dateizugriffsfehler", r.Observation.Detail);

        r = Adapter(new FakeLauncher(_ => Exit(0))).Run(2, 1, Core1);
        Assert.Equal(OutcomeKind.ToolError, r.Observation.Kind);

        // Protokoll ist beim Prozessende erst halb geschrieben; der Rest folgt während der Wartezeit.
        string? path = null;
        var full = Log([2, 3], ThreePassed);
        var late = new FakeLauncher(inv =>
        {
            path = inv.LogPath;
            File.WriteAllText(inv.LogPath, full[..(full.Length / 2)]);
            return Exit(0);
        });
        _sleeps.Clear();
        _onSleep = n => { if (n == 1) File.WriteAllText(path!, full); };
        Assert.Equal(OutcomeKind.Pass, Adapter(late).Run(3, 1, Core1).Observation.Kind);
    }

    [Fact]
    public void Kein_zweiter_Lasttest_und_kein_Ueberschreiben_vorhandener_Protokolle()
    {
        var busy = Writes(Log([2, 3], ThreePassed));
        busy.Running.Add("24-ZN5 ~ Komari.exe (PID 99)");
        var r = Adapter(busy).Run(1, 1, Core1);
        Assert.Equal(OutcomeKind.ToolError, r.Observation.Kind);
        Assert.Equal(0, busy.Calls);

        var l = Writes(Log([2, 3], ThreePassed));
        Assert.Equal(OutcomeKind.Pass, Adapter(l).Run(2, 1, Core1).Observation.Kind);
        var original = File.ReadAllBytes(Path.Combine(_dir, "t1_trial-0002_attempt-01.log"));
        r = Adapter(l).Run(2, 1, Core1);
        Assert.Equal(OutcomeKind.ToolError, r.Observation.Kind);
        Assert.StartsWith("Dateizugriffsfehler", r.Observation.Detail);
        Assert.Equal(1, l.Calls);
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(_dir, "t1_trial-0002_attempt-01.log")));
    }

    // ---- Echter Prozessstart mit einem Skript als Ersatz für y-cruncher (nur unter Linux/macOS) ----

    private (YCruncherLauncher Launcher, string Binary) Script(string body)
    {
        var yc = Path.Combine(_dir, "yc");
        Directory.CreateDirectory(Path.Combine(yc, "Binaries"));
        var bin = Path.Combine(yc, "Binaries", "fake cruncher.sh");
        File.WriteAllText(bin, "#!/bin/sh\nfor a in \"$@\"; do case \"$a\" in logfile:*) log=\"${a#logfile:}\";; esac; done\n" + body);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(bin, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return (new YCruncherLauncher(yc), bin);
    }

    private string RunDir => Path.Combine(_dir, "run");

    [Fact]
    public void Echter_Prozess_wird_gestartet_und_sein_Protokoll_ausgewertet()
    {
        if (OperatingSystem.IsWindows()) return;
        var logText = Log([2, 3], ThreePassed).Replace("\r\n", "\n");
        File.WriteAllText(Path.Combine(_dir, "vorlage.txt"), logText);
        var (launcher, bin) = Script($"cp '{Path.Combine(_dir, "vorlage.txt")}' \"$log\"\necho \"$@\"\nexit 0\n");
        var r = new YCruncherStressAdapter(launcher, bin, RunDir, "real", sleep: _ => { }).Run(1, 1, Core1);
        Assert.Equal(OutcomeKind.Pass, r.Observation.Kind);
        var stdout = File.ReadAllText(Path.ChangeExtension(r.LogPath, null) + ".stdout.txt");
        Assert.StartsWith("skip-warnings pause:-2 priority:-1 colors:0 status:none logfile:", stdout);
        Assert.EndsWith($"config {r.ConfigPath}\n", stdout);
    }

    [Fact]
    public void Haengender_Prozess_wird_samt_Kindprozess_beendet()
    {
        if (OperatingSystem.IsWindows()) return;
        var pidFile = Path.Combine(_dir, "kind.pid");
        var (launcher, bin) = Script($"sleep 300 &\necho $! > '{pidFile}'\nwait\n");
        var r = new YCruncherStressAdapter(launcher, bin, RunDir, "real", sleep: _ => { }, graceSeconds: 1)
            .Run(1, 1, Core1 with { SecondsTotal = 1, SecondsPerTest = 1 });
        Assert.Equal(OutcomeKind.Hang, r.Observation.Kind);
        var pid = File.ReadAllText(pidFile).Trim();
        for (var i = 0; i < 50 && IsAlive(pid); i++) Thread.Sleep(100);
        Assert.False(IsAlive(pid), "Kindprozess läuft noch");

        static bool IsAlive(string pid)
        {
            var stat = $"/proc/{pid}/stat";
            if (!File.Exists(stat)) return false;
            try { return !File.ReadAllText(stat).Contains(") Z ", StringComparison.Ordinal); }
            catch (IOException) { return false; }
        }
    }

    [Fact]
    public void Abgestuerzter_Prozess_und_verweigerte_Starts()
    {
        if (OperatingSystem.IsWindows()) return;
        var (launcher, bin) = Script("printf 'Component Stress Tester\\nRunning SVT: Passed  Test Speed: 1\\n' > \"$log\"\nkill -9 $$\n");
        var r = new YCruncherStressAdapter(launcher, bin, RunDir, "real", sleep: _ => { }).Run(1, 1, Core1);
        Assert.Equal(OutcomeKind.ToolError, r.Observation.Kind);

        // Binary ausserhalb des y-cruncher-Ordners wird nicht gestartet.
        r = new YCruncherStressAdapter(launcher, "/bin/sh", RunDir, "real", sleep: _ => { }).Run(2, 1, Core1);
        Assert.Equal(OutcomeKind.ToolError, r.Observation.Kind);
        Assert.Contains("Start verweigert", r.Observation.Detail);
        Assert.Throws<GuardViolationException>(() => launcher.Run(new YCruncherInvocation(
            Path.Combine(_dir, "yc", "Binaries", "..", "..", "vorlage.txt"), bin, Path.Combine(_dir, "x.log"), TimeSpan.FromSeconds(5))));
        // Vorhandenes Protokoll wird nicht überschrieben.
        File.WriteAllText(Path.Combine(_dir, "alt.log"), "alt");
        Assert.Throws<GuardViolationException>(() => launcher.Run(new YCruncherInvocation(bin, bin, Path.Combine(_dir, "alt.log"), TimeSpan.FromSeconds(5))));
        Assert.Equal("alt", File.ReadAllText(Path.Combine(_dir, "alt.log")));
    }

    // ---- Probelauf ----

    private sealed class FakeSmu(params string[] outputs) : ICommandRunner
    {
        private int _i;
        public List<string> Switches { get; } = [];
        public CommandResult Run(string executable, IReadOnlyList<string> arguments, TimeSpan timeout)
        {
            Switches.AddRange(arguments);
            var o = outputs[Math.Min(_i++, outputs.Length - 1)];
            return new CommandResult(0, "Current PBO offsets:\n" + o + "\n", "");
        }
    }

    private static readonly string Minus20 = string.Join(",", Enumerable.Repeat("-20", 16));

    [Fact]
    public void Probelauf_plant_Volllast_und_danach_einzelne_Kerne()
    {
        var steps = StressCheck.Plan(new StressCheckOptions());
        Assert.Equal(3, steps.Count);
        Assert.Equal(Enumerable.Range(0, 32), steps[0].Request.LogicalCpus);
        Assert.Equal([0, 1], steps[1].Request.LogicalCpus);
        Assert.Equal([16, 17], steps[2].Request.LogicalCpus);
        Assert.All(steps, s => Assert.Equal(20, s.Request.SecondsPerTest));
        Assert.Equal(32L * 512 * 1024 * 1024, steps[0].Request.TotalMemoryBytes);
        Assert.Throws<GuardViolationException>(() => StressCheck.Plan(new StressCheckOptions { Cores = [16] }));
    }

    [Fact]
    public void Probelauf_liest_CO_Werte_nur_und_bricht_nach_dem_ersten_Fehlschlag_ab()
    {
        var steps = StressCheck.Plan(new StressCheckOptions());
        var ok = new FakeLauncher(inv =>
        {
            var cpus = File.ReadAllLines(inv.ConfigPath).First(x => x.Contains("LogicalCores")).Split('[', ']')[1].Split(' ').Select(int.Parse);
            File.WriteAllText(inv.LogPath, Log(cpus, ThreePassed));
            return Exit(0);
        });
        var smu = new FakeSmu(Minus20);
        var output = new StringWriter();
        Assert.True(new StressCheck(Adapter(ok), smu, "cli").Run(steps, output));
        Assert.Equal(3, ok.Calls);
        Assert.Equal(["--get-offsets-terse", "--get-offsets-terse"], smu.Switches);
        Assert.Contains("CO-Werte vor und nach dem Test identisch.", output.ToString());

        var hang = new FakeLauncher(_ => new YCruncherProcessResult(null, true, true, null, 180, "", "", []));
        output = new StringWriter();
        Assert.False(new StressCheck(new YCruncherStressAdapter(hang, "x", Path.Combine(_dir, "b"), "t2", sleep: _ => { }), new FakeSmu(Minus20), "cli").Run(steps, output));
        Assert.Equal(1, hang.Calls);
        Assert.Contains("ZEITÜBERSCHREITUNG", output.ToString());
    }

    [Fact]
    public void Probelauf_gilt_nicht_als_in_Ordnung_wenn_sich_CO_Werte_unterscheiden_oder_unlesbar_sind()
    {
        var steps = StressCheck.Plan(new StressCheckOptions { SecondsAllCore = 0, Cores = [1] });
        FakeLauncher Ok() => Writes(Log([2, 3], ThreePassed));
        var changed = Minus20[..^3] + "-19";
        Assert.False(new StressCheck(new YCruncherStressAdapter(Ok(), "x", Path.Combine(_dir, "c"), "t3", sleep: _ => { }), new FakeSmu(Minus20, changed), "cli").Run(steps, new StringWriter()));
        // Ohne lesbare CO-Werte wird gar nicht erst gestartet.
        var notStarted = Ok();
        Assert.False(new StressCheck(new YCruncherStressAdapter(notStarted, "x", Path.Combine(_dir, "d"), "t4", sleep: _ => { }), new FakeSmu("unlesbar"), "cli").Run(steps, new StringWriter()));
        Assert.Equal(0, notStarted.Calls);
        // Nach dem Test nicht mehr lesbar: nicht in Ordnung.
        Assert.False(new StressCheck(new YCruncherStressAdapter(Ok(), "x", Path.Combine(_dir, "e"), "t5", sleep: _ => { }), new FakeSmu(Minus20, "unlesbar"), "cli").Run(steps, new StringWriter()));
    }

    [Fact]
    public void Kommandozeile_zeigt_ohne_Startfreigabe_nur_den_Plan()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "tools-manifest.json"))) root = root.Parent;
        var before = Directory.Exists(Path.Combine(root!.FullName, "runs"));
        var previous = Console.Out;
        var output = new StringWriter();
        Console.SetOut(output);
        try
        {
            Assert.Equal(0, Program.Main(["stress-check", "--root", root.FullName]));
            Assert.Equal(0, Program.Main(["stress-check", "--root", root.FullName, "--start", "nein"]));
        }
        finally
        {
            Console.SetOut(previous);
        }
        Assert.Contains("Nichts gestartet.", output.ToString());
        Assert.Equal(before, Directory.Exists(Path.Combine(root.FullName, "runs")));
        Assert.Equal(2, Program.Main(["stress-check", "--root", root.FullName, "--cores", "99"]));
    }
}
