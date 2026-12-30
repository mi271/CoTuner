using CoTuner.Cli;
using CoTuner.Core;
using CoTuner.Preflight;

namespace CoTuner.Tests;

/// <summary>Schreibtest an einem Kern (0 -> -1 -> 0, ein Kern, ohne Last) gegen eine nachgebildete SMU.</summary>
[Collection("Konsolenausgabe")] // leitet Console.Out um; gilt für den ganzen Prozess, daher nie gleichzeitig
public class WriteTestTests
{
    /// <summary>Nachgebildete CPU mit einstellbarem Fehlverhalten.</summary>
    private sealed class FakeCpu : ICommandRunner, ISmuSingleCoreWriter
    {
        public int[] Offsets = new int[16];
        public List<(int Core, int Offset)> Writes { get; } = [];
        public List<string> Log { get; } = [];
        public Func<int, int, bool> Effective = (_, _) => true;   // wirkt der Schreibvorgang?
        public Func<int, int> MapCore = c => c;                    // welcher Kern wird tatsächlich getroffen?
        public int WriteExitCode;
        public string Version = RyzenSmuCliContract.VerifiedVersion;
        public bool Unreadable;

        public CommandResult Run(string executable, IReadOnlyList<string> arguments, TimeSpan timeout)
        {
            RyzenSmuCliContract.EnsureReadOnly(arguments);
            Log.Add(arguments[0]);
            if (arguments[0] == "--version") return new CommandResult(0, Version + "\n", "");
            return Unreadable ? new CommandResult(2, "", "init failed") : new CommandResult(0, "Current PBO offsets:\n" + string.Join(",", Offsets) + "\n", "");
        }

        public CommandResult SetSingleCore(string executable, int core, int offset)
        {
            if (!SmuSingleCoreWriter.IsAllowed(core, offset)) throw new GuardViolationException("nicht freigegeben");
            Writes.Add((core, offset));
            Log.Add($"--offset {core}:{offset}");
            if (Effective(core, offset)) Offsets[MapCore(core)] = offset;
            return new CommandResult(WriteExitCode, $"Set logical core {core}, physical core {core} offset to {offset}!\n", "");
        }
    }

    private static (bool Ok, string Output) Run(FakeCpu cpu, int core = 5)
    {
        var output = new StringWriter();
        return (new SmuWriteTest(cpu, cpu, "cli").Run(core, output), output.ToString());
    }

    [Fact]
    public void Sauberer_Ablauf_schreibt_genau_zweimal_und_endet_auf_null()
    {
        var cpu = new FakeCpu();
        var (ok, output) = Run(cpu);
        Assert.True(ok, output);
        Assert.Equal([(5, -1), (5, 0)], cpu.Writes);
        Assert.Equal(["--version", "--get-offsets-terse", "--offset 5:-1", "--get-offsets-terse", "--offset 5:0", "--get-offsets-terse"], cpu.Log);
        Assert.All(cpu.Offsets, v => Assert.Equal(0, v));
        Assert.Contains("Genau Kern 5 steht auf -1, alle anderen auf 0.", output);
        Assert.Contains("0,0,0,0,0,-1,0,0,0,0,0,0,0,0,0,0", output);
    }

    [Fact]
    public void Ohne_Ausgangszustand_null_oder_mit_fremder_Version_wird_nichts_geschrieben()
    {
        var cpu = new FakeCpu();
        cpu.Offsets[3] = -23;
        Assert.False(Run(cpu).Ok);
        Assert.Empty(cpu.Writes);
        Assert.Equal(-23, cpu.Offsets[3]); // fremder Wert bleibt unangetastet

        cpu = new FakeCpu { Version = "0.1.6.0" };
        Assert.False(Run(cpu).Ok);
        Assert.Empty(cpu.Writes);

        cpu = new FakeCpu { Unreadable = true };
        Assert.False(Run(cpu).Ok);
        Assert.Empty(cpu.Writes);

        cpu = new FakeCpu();
        Assert.False(Run(cpu, core: 16).Ok);
        Assert.Empty(cpu.Writes);
        Assert.Empty(cpu.Log);
    }

    [Fact]
    public void Unwirksamer_Schreibvorgang_wird_trotz_Exit_Code_0_erkannt()
    {
        var cpu = new FakeCpu { Effective = (_, offset) => offset == 0 };
        var (ok, output) = Run(cpu);
        Assert.False(ok);
        Assert.Contains("Kein Kern hat sich geändert", output);
        Assert.Equal([(5, -1), (5, 0)], cpu.Writes); // zurückgestellt wird trotzdem
        Assert.All(cpu.Offsets, v => Assert.Equal(0, v));
    }

    [Fact]
    public void Trifft_der_Schreibvorgang_einen_anderen_Kern_wird_das_gemeldet_und_dieser_zurueckgestellt()
    {
        var cpu = new FakeCpu { MapCore = c => c == 5 ? 9 : c };
        var (ok, output) = Run(cpu);
        Assert.False(ok);
        Assert.Contains("Geändert haben sich Kern(e) 9 auf -1; erwartet war nur Kern 5 auf -1.", output);
        // Kern 5 auf 0 trifft in der Nachbildung wieder Kern 9; es darf kein Wert ausser 0 und -1 geschrieben worden sein.
        Assert.All(cpu.Writes, w => Assert.Contains(w.Offset, new[] { 0, -1 }));
        Assert.Single(cpu.Writes, w => w.Offset == -1);
        Assert.All(cpu.Offsets, v => Assert.Equal(0, v));
    }

    [Fact]
    public void Laesst_sich_der_Wert_nicht_zuruecksetzen_wird_das_deutlich_gemeldet()
    {
        var cpu = new FakeCpu { Effective = (_, offset) => offset == -1 };
        var (ok, output) = Run(cpu);
        Assert.False(ok);
        Assert.Equal(-1, cpu.Offsets[5]);
        Assert.Contains("ACHTUNG: Der Endzustand ist nicht nachweislich CO 0 auf allen Kernen.", output);
        Assert.Contains("PC ausschalten und neu starten", output);
        Assert.Equal(1, cpu.Writes.Count(w => w.Offset == -1));
    }

    [Fact]
    public void Fehler_Exit_Code_beim_Schreiben_ist_kein_bestandener_Test_auch_wenn_der_Wert_stimmt()
    {
        var cpu = new FakeCpu { WriteExitCode = 4 };
        var (ok, output) = Run(cpu);
        Assert.False(ok);
        Assert.Contains("Exit-Code 4", output);
        Assert.All(cpu.Offsets, v => Assert.Equal(0, v));
    }

    [Fact]
    public void Schreibweg_laesst_nur_vorhandene_Kerne_und_Werte_im_Wertebereich_zu()
    {
        var writer = new SmuSingleCoreWriter();
        foreach (var core in new[] { 0, 3, 15 })
            foreach (var offset in new[] { -51, -60, -1000, 1, 5, 30 })
                Assert.Throws<GuardViolationException>(() => writer.SetSingleCore("gibt-es-nicht", core, offset));
        Assert.Throws<GuardViolationException>(() => writer.SetSingleCore("gibt-es-nicht", 16, -1));
        Assert.Throws<GuardViolationException>(() => writer.SetSingleCore("gibt-es-nicht", -1, 0));
        // Zulässige Angaben scheitern hier erst am nicht vorhandenen Programm, ohne Ausnahme.
        Assert.NotNull(writer.SetSingleCore("/gibt/es/nicht/ryzen-smu-cli.exe", 0, -1).StartError);
    }

    [Fact]
    public void Kommandozeile_zeigt_ohne_Startfreigabe_nur_den_Plan()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "tools-manifest.json"))) root = root.Parent;
        var previous = Console.Out;
        var output = new StringWriter();
        Console.SetOut(output);
        try
        {
            Assert.Equal(0, Program.Main(["write-test", "--root", root!.FullName, "--core", "3"]));
            Assert.Equal(2, Program.Main(["write-test", "--root", root.FullName, "--core", "16"]));
        }
        finally
        {
            Console.SetOut(previous);
        }
        Assert.Contains("ryzen-smu-cli --offset 3:-1", output.ToString());
        Assert.Contains("Nichts gestartet und nichts geschrieben.", output.ToString());
    }
}
