using CoTuner.Cli;
using CoTuner.Core;

namespace CoTuner.Tests;

public sealed class ToolLayoutTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cotuner-layout-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private ToolEntry MakeTool()
    {
        Directory.CreateDirectory(Path.Combine(_root, "ryzen-smu-cli", "sub"));
        File.WriteAllText(Path.Combine(_root, "ryzen-smu-cli", "ryzen-smu-cli.exe"), "exe");
        File.WriteAllText(Path.Combine(_root, "ryzen-smu-cli", "sub", "lib.dll"), "dll");
        var entry = new ToolEntry
        {
            Name = "ryzen-smu-cli", Folder = "ryzen-smu-cli",
            Files = ToolManifest.HashTree(Path.Combine(_root, "ryzen-smu-cli")),
        };
        File.WriteAllText(Path.Combine(_root, ToolLayout.ManifestFileName),
            System.Text.Json.JsonSerializer.Serialize(new ToolManifest { Tools = [entry] }, Json.Options));
        return entry;
    }

    [Fact]
    public void Hilfsprogramme_liegen_als_Unterordner_im_Hauptordner()
    {
        var l = new ToolLayout(_root);
        Assert.Equal(Path.Combine(_root, "ryzen-smu-cli", "ryzen-smu-cli.exe"), l.RyzenSmuCliExe);
        Assert.Equal(Path.Combine(_root, "y-cruncher", "y-cruncher.exe"), l.YCruncherExe);
    }

    [Fact]
    public void Hauptordner_wird_von_einem_Unterordner_aus_gefunden()
    {
        MakeTool();
        var deep = Directory.CreateDirectory(Path.Combine(_root, "app", "x")).FullName;
        Assert.Equal(_root, ToolLayout.Find(deep)!.Root);
        Assert.Null(ToolLayout.Find(Path.GetPathRoot(_root)!));
    }

    [Fact]
    public void Unveraenderter_Ordner_entspricht_dem_Manifest()
    {
        var entry = MakeTool();
        var check = ToolManifest.Verify(ToolManifest.Load(Path.Combine(_root, ToolLayout.ManifestFileName)).Find("ryzen-smu-cli")!, _root);
        Assert.True(check.Ok);
        Assert.Equal(2, check.FilesExpected);
        Assert.Contains("sub/lib.dll", entry.Files.Keys);
    }

    [Fact]
    public void Fehlende_veraenderte_und_zusaetzliche_Dateien_werden_erkannt()
    {
        var entry = MakeTool();
        File.Delete(Path.Combine(_root, "ryzen-smu-cli", "sub", "lib.dll"));
        File.WriteAllText(Path.Combine(_root, "ryzen-smu-cli", "ryzen-smu-cli.exe"), "manipuliert");
        File.WriteAllText(Path.Combine(_root, "ryzen-smu-cli", "fremd.dll"), "x");

        var check = ToolManifest.Verify(entry, _root);

        Assert.False(check.Ok);
        Assert.Equal(["sub/lib.dll"], check.Missing);
        Assert.Equal(["ryzen-smu-cli.exe"], check.Changed);
        Assert.Equal(["fremd.dll"], check.Unexpected);
    }

    /// <summary>
    /// Anlass: Blockiert der Virenschutz eine Datei, darf der Befehl "tools" nicht
    /// mit einer IOException abbrechen. Nachgestellt mit einer exklusiv gesperrten Datei.
    /// </summary>
    [Fact]
    public void Nicht_lesbare_Datei_ist_ein_eigener_Befund_und_bricht_die_Pruefung_nicht_ab()
    {
        var entry = MakeTool();
        File.WriteAllText(Path.Combine(_root, "ryzen-smu-cli", "sub", "lib.dll"), "manipuliert");
        using (new FileStream(Path.Combine(_root, "ryzen-smu-cli", "ryzen-smu-cli.exe"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var check = ToolManifest.Verify(entry, _root); // darf nicht werfen

            Assert.False(check.Ok);
            var unreadable = Assert.Single(check.Unreadable);
            Assert.StartsWith("ryzen-smu-cli.exe (", unreadable);
            Assert.Empty(check.Missing);                    // die Datei ist da, nur nicht lesbar
            Assert.Equal(["sub/lib.dll"], check.Changed);  // die übrigen Dateien wurden weiter geprüft
            Assert.Equal(0, Program.Main(["help"]));
            Assert.Equal(3, Program.Main(["tools", "--root", _root]));     // Befund statt Abbruch (Abbruch wäre 2)
            Assert.Equal(3, Program.Main(["preflight", "--root", _root])); // CLI wird nicht gestartet
        }
        Assert.Empty(ToolManifest.Verify(entry, _root).Unreadable);
    }

    [Fact]
    public void Preflight_startet_die_CLI_nicht_wenn_der_Ordner_vom_Manifest_abweicht()
    {
        MakeTool();
        var marker = Path.Combine(_root, "gestartet.txt");
        // Wäre die "CLI" gestartet worden, hätte das Skript diese Datei angelegt.
        File.WriteAllText(Path.Combine(_root, "ryzen-smu-cli", "ryzen-smu-cli.exe"), $"#!/bin/sh\ntouch '{marker}'\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Path.Combine(_root, "ryzen-smu-cli", "ryzen-smu-cli.exe"), UnixFileMode.UserRead | UnixFileMode.UserExecute);

        Assert.Equal(3, Program.Main(["preflight", "--root", _root]));
        Assert.False(File.Exists(marker));
        Assert.Equal(3, Program.Main(["tools", "--root", _root]));
        Assert.Equal(2, Program.Main(["tools", "--root", Path.Combine(_root, "gibt-es-nicht")]));
    }

    [Fact]
    public void Defektes_Manifest_wird_gemeldet()
    {
        File.WriteAllText(Path.Combine(_root, ToolLayout.ManifestFileName), "{ kaputt");
        Assert.Throws<TunerStartException>(() => ToolManifest.Load(Path.Combine(_root, ToolLayout.ManifestFileName)));
        Assert.Equal(2, Program.Main(["tools", "--root", _root]));
    }

    /// <summary>Prüft das ausgelieferte Paket selbst, sofern die Hilfsprogramme vorhanden sind.</summary>
    [Fact]
    public void Mitgelieferte_Hilfsprogramme_entsprechen_dem_Manifest_und_den_erwarteten_Versionen()
    {
        var layout = ToolLayout.Find(AppContext.BaseDirectory);
        if (layout is null || !Directory.Exists(layout.RyzenSmuCliDir)) return; // Quelltext ohne Hilfsprogramme
        var manifest = ToolManifest.Load(layout.ManifestPath);
        Assert.Equal(["ryzen-smu-cli", "y-cruncher"], manifest.Tools.Select(t => t.Name));
        foreach (var tool in manifest.Tools)
        {
            var check = ToolManifest.Verify(tool, layout.Root);
            Assert.True(check.Ok, $"{tool.Name}: {check.Missing.Count} fehlen, {check.Changed.Count} verändert, {check.Unexpected.Count} zusätzlich");
        }
        Assert.Equal(RyzenSmuCliContract.VerifiedVersion, manifest.Find("ryzen-smu-cli")!.Version);
        Assert.True(File.Exists(layout.RyzenSmuCliExe));
        Assert.True(File.Exists(layout.YCruncherExe));
        Assert.True(File.Exists(Path.Combine(layout.YCruncherDir, "Binaries", "24-ZN5 ~ Komari.exe")));
        // Lizenz und Urheberangabe für die Weitergabe.
        Assert.Contains("GNU GENERAL PUBLIC LICENSE", File.ReadAllText(Path.Combine(layout.Root, "LICENSE")));
        Assert.Contains("Copyright (C) 2026 mi271", Program.LicenseNotice);
        Assert.True(File.Exists(Path.Combine(layout.Root, "lizenzen", "FREMDPROGRAMME.md")));
        // CoreCycler wird nicht benutzt und ist seit 0.20.1 nicht mehr Teil des Pakets.
        Assert.False(Directory.Exists(Path.Combine(layout.Root, "CoreCycler")));
        Assert.DoesNotContain(manifest.Tools.SelectMany(t => t.Files.Keys), f => f.Contains("WinRing0", StringComparison.OrdinalIgnoreCase));
    }
}

public class SystemRequirementsTests
{
    private const string Zen5 = "AMD64 Family 26 Model 68 Stepping 0, AuthenticAMD";
    private const long Gib = 1024L * 1024 * 1024;

    [Fact]
    public void Passender_Rechner_hat_keine_Einwaende_und_Unbekanntes_fuehrt_nicht_zur_Ablehnung()
    {
        Assert.Empty(Check(Zen5, "2x8x2", 64, true));
        Assert.Empty(SystemRequirements.Check(null, CpuLayout.Default, null, 0, null));                      // Angaben nicht lesbar: keine Aussage
        Assert.Empty(SystemRequirements.Check(CpuIdentity.FromProcessorIdentifier("AMD64, AuthenticAMD"), CpuLayout.Default, null, 32 * Gib, true)); // Familie nicht genannt: keine Aussage
    }

    private static List<string> Check(string id, string? layout, int gib, bool admin, string name = "AMD Ryzen 9 9950X3D 16-Core Processor") =>
        SystemRequirements.Check(CpuIdentity.FromProcessorIdentifier(id, name), layout is null ? null : new CpuLayout(int.Parse(layout.Split('x')[0]), int.Parse(layout.Split('x')[1]), int.Parse(layout.Split('x')[2])),
            layout is null ? "nicht gelesen" : null, gib * Gib, admin);

    /// <summary>Alle Aufbauten der Desktop-Reihe Ryzen 9000 werden angenommen; der Speicherbedarf richtet sich nach der Zahl der Threads.</summary>
    [Theory]
    [InlineData("1x6x2", 8, "AMD Ryzen 5 9600X 6-Core Processor")]
    [InlineData("1x8x2", 10, "AMD Ryzen 7 9800X3D 8-Core Processor")]
    [InlineData("2x6x2", 14, "AMD Ryzen 9 9900X 12-Core Processor")]
    [InlineData("2x8x2", 18, "AMD Ryzen 9 9950X 16-Core Processor")]
    [InlineData("2x8x1", 10, "AMD Ryzen 9 9950X3D 16-Core Processor")]   // SMT aus
    [InlineData("1x6x1", 5, "AMD Ryzen 5 9600X 6-Core Processor")]
    public void Jeder_Aufbau_der_Desktop_Reihe_wird_angenommen(string layout, int gib, string name)
    {
        Assert.Empty(Check(Zen5, layout, gib, true, name));
        var tooLittle = Check(Zen5, layout, gib - 1, true, name);
        Assert.Single(tooLittle);
        Assert.Contains("Zu wenig Arbeitsspeicher", tooLittle[0]);
    }

    [Theory]
    [InlineData("AMD64 Family 26 Model 68 Stepping 0, AuthenticAMD", "AMD Ryzen 9 9955HX3D 16-Core Processor", "Notebook-Prozessor")]
    [InlineData("AMD64 Family 26 Model 36 Stepping 0, AuthenticAMD", "AMD Ryzen AI 9 HX 370", "Strix Point")]
    [InlineData("AMD64 Family 26 Model 112 Stepping 0, AuthenticAMD", "AMD Ryzen AI Max+ 395", "Strix Halo")]
    [InlineData("AMD64 Family 26 Model 8 Stepping 1, AuthenticAMD", "AMD Ryzen Threadripper 9980X", "Threadripper 9000")]
    [InlineData("AMD64 Family 26 Model 2 Stepping 1, AuthenticAMD", "AMD EPYC 9755", "EPYC 9005")]
    [InlineData("AMD64 Family 26 Model 200 Stepping 0, AuthenticAMD", "AMD Irgendwas", "Unbekanntes Zen-5-Modell")]
    public void Andere_Zen_5_Reihen_werden_mit_Namen_abgelehnt(string id, string name, string expected)
    {
        var problems = Check(id, "2x8x2", 64, true, name);
        Assert.Single(problems);
        Assert.Contains(expected, problems[0]);
        Assert.Contains("Ryzen 9000", problems[0]);
    }

    [Theory]
    [InlineData("2x4x2", "Unterstützt sind 1 oder 2 CCDs mit je 6 oder 8")]   // Kerne im UEFI abgeschaltet
    [InlineData("4x8x2", "Unterstützt sind 1 oder 2 CCDs mit je 6 oder 8")]
    [InlineData(null, "ließ sich nicht bestimmen: nicht gelesen")]
    public void Nicht_erkannter_oder_fremder_Aufbau_wird_abgelehnt(string? layout, string expected)
    {
        var problems = Check(Zen5, layout, 128, true);
        Assert.Single(problems);
        Assert.Contains(expected, problems[0]);
    }

    /// <summary>
    /// Aufbau aus den APIC-IDs, wie sie die Erkennung liest: Kernkennung = APIC-ID ohne das SMT-Bit, CCD = APIC-ID ohne die
    /// vier Bits innerhalb eines L3-Cache (8 Kernplätze mit je 2 Threads).
    /// </summary>
    [Theory]
    [InlineData(new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11 }, 1, "1x6x2")]
    [InlineData(new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 }, 1, "1x8x2")]
    [InlineData(new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27 }, 1, "2x6x2")]
    [InlineData(new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31 }, 1, "2x8x2")]
    [InlineData(new[] { 0, 2, 4, 6, 8, 10, 12, 14, 16, 18, 20, 22, 24, 26, 28, 30 }, 1, "2x8x1")]              // SMT aus
    [InlineData(new[] { 0, 1, 2, 3, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27 }, 1, "2x6x2")] // Lücken in den Kernplätzen
    public void Aufbau_folgt_aus_den_APIC_Kennungen(int[] apic, int smtShift, string expected)
    {
        var layout = CpuLayout.FromLogical([.. apic.Select(a => (a >> smtShift, a >> 4))], out var problem);
        Assert.Null(problem);
        Assert.Equal(expected, layout!.Code);
        Assert.True(layout.IsSupported);
        Assert.Equal(apic.Length, layout.LogicalProcessors);
    }

    [Fact]
    public void Unregelmaessiger_Aufbau_ergibt_eine_Begruendung_statt_einer_Annahme()
    {
        // CCDs ungleich groß (ein Kern im UEFI abgeschaltet)
        Assert.Null(CpuLayout.FromLogical([.. new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 16, 17, 18, 19 }.Select(a => (a >> 1, a >> 4))], out var unequal));
        Assert.Contains("unterschiedlich viele aktive Kerne", unequal);
        // Threads eines Kerns nicht nebeneinander (erst alle ersten Threads, dann alle zweiten)
        Assert.Null(CpuLayout.FromLogical([.. new[] { 0, 2, 4, 6, 1, 3, 5, 7 }.Select(a => (a >> 1, a >> 4))], out var threads));
        Assert.Contains("nicht nebeneinander", threads);
        // Kerne eines CCD nicht nebeneinander
        Assert.Null(CpuLayout.FromLogical([.. new[] { 0, 16, 2, 18 }.Select(a => (a >> 1, a >> 4))], out var ccds));
        Assert.Contains("nicht nebeneinander", ccds);
        Assert.Null(CpuLayout.FromLogical([], out var none));
        Assert.NotNull(none);
    }

    [Fact]
    public void Aufbau_beschreibt_Kerne_Speicher_und_logische_Prozessoren()
    {
        var twelve = new CpuLayout(2, 6, 2);
        Assert.Equal(12, twelve.CoreCount);
        Assert.Equal(24, twelve.LogicalProcessors);
        Assert.Equal(12L * Gib, twelve.LoadMemoryBytes);
        Assert.Equal("CCD0 = Kerne 0 bis 5, CCD1 = Kerne 6 bis 11", twelve.DescribeCcds());
        Assert.Equal(new[] { 0, 6 }, twelve.ProbeCores);
        Assert.Equal(new[] { 0, 4 }, new CpuLayout(1, 8, 2).ProbeCores);
        Assert.Equal(CpuLayout.Default, CpuLayout.Parse("2x8"));
        Assert.Equal(new CpuLayout(1, 6, 1), CpuLayout.Parse("1x6x1"));
        Assert.Throws<ArgumentException>(() => CpuLayout.Parse("3x8x2"));
        Assert.Throws<ArgumentException>(() => CpuLayout.Parse("acht"));
        // Logische Prozessoren je Kern für das Lastprogramm
        Assert.Equal(new[] { 10, 11 }, YCruncherStressConfig.LogicalCpusOfCore(5, 6, 2));
        Assert.Equal(new[] { 5 }, YCruncherStressConfig.LogicalCpusOfCore(5, 6, 1));
        Assert.Equal(Enumerable.Range(0, 12), YCruncherStressConfig.AllLogicalCpus(12, 1));
        Assert.Throws<GuardViolationException>(() => YCruncherStressConfig.LogicalCpusOfCore(6, 6, 2));
    }

    [Theory]
    [InlineData("Intel64 Family 6 Model 183 Stepping 1, GenuineIntel", 64, true, "Kein AMD-Prozessor")]
    [InlineData("AMD64 Family 25 Model 97 Stepping 2, AuthenticAMD", 64, true, "Prozessorfamilie 25")]
    [InlineData(Zen5, 16, true, "Zu wenig Arbeitsspeicher")]
    [InlineData(Zen5, 64, false, "Keine Administratorrechte")]
    public void Unpassender_Rechner_wird_mit_verstaendlichem_Grund_abgelehnt(string id, int gib, bool admin, string expected)
    {
        var problems = Check(id, "2x8x2", gib, admin);
        Assert.Single(problems);
        Assert.Contains(expected, problems[0]);
    }

    [Fact]
    public void Pruefung_steht_vor_jedem_Befehl_der_etwas_startet_oder_schreibt()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "CoTuner.slnx"))) root = root.Parent;
        var program = File.ReadAllText(Path.Combine(root!.FullName, "src", "CoTuner.Cli", "Program.cs"));
        var gate = program.IndexOf("if (args[0] is \"tune\" or \"burst-check\" or \"stability-test\" or \"stress-check\" or \"write-test\" or \"zen-write-test\"", StringComparison.Ordinal);
        Assert.True(gate > 0 && gate < program.IndexOf("\"tune\" => TuneCommand(opt)", StringComparison.Ordinal));
    }
}
