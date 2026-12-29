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
        Assert.Empty(SystemRequirements.Check(Zen5, 32, 64 * Gib, true));
        Assert.Empty(SystemRequirements.Check(null, 32, 0, null));                      // Angaben nicht lesbar: keine Aussage
        Assert.Empty(SystemRequirements.Check("AMD64, AuthenticAMD", 32, 32 * Gib, true)); // Familie nicht genannt: keine Aussage
    }

    [Theory]
    [InlineData("Intel64 Family 6 Model 183 Stepping 1, GenuineIntel", 32, 64, true, "Kein AMD-Prozessor")]
    [InlineData("AMD64 Family 25 Model 97 Stepping 2, AuthenticAMD", 32, 64, true, "Prozessorfamilie 25")]
    [InlineData(Zen5, 16, 64, true, "16 logische Prozessoren statt 32")]   // SMT aus oder 8 Kerne
    [InlineData(Zen5, 24, 64, true, "24 logische Prozessoren statt 32")]   // 12 Kerne
    [InlineData(Zen5, 32, 16, true, "Zu wenig Arbeitsspeicher")]
    [InlineData(Zen5, 32, 64, false, "Keine Administratorrechte")]
    public void Unpassender_Rechner_wird_mit_verstaendlichem_Grund_abgelehnt(string id, int logical, int gib, bool admin, string expected)
    {
        var problems = SystemRequirements.Check(id, logical, gib * Gib, admin);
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
