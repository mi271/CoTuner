using CoTuner.Core;
using CoTuner.Preflight;

namespace CoTuner.Tests;

public class PreflightTests
{
    /// <summary>Nachgebildete CLI; Ausgaben gemäss Projektübergabe Abschnitt 5 und Quelltext der CLI.</summary>
    private sealed class FakeCli : ICommandRunner
    {
        public Dictionary<string, CommandResult> Responses { get; } = new()
        {
            ["--version"] = new(0, RyzenSmuCliContract.VerifiedVersion + "\r\n", ""),
            ["--get-enabled-cores"] = new(0, string.Concat(Enumerable.Range(0, 16).Select(i => $"Core {i}: Enabled\r\n")), ""),
            ["--get-pbo-scalar"] = new(0, "Current PBO scalar: 1\r\n", ""),
            ["--get-offsets-terse"] = new(0, "Current PBO offsets:\r\n0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0\r\n", ""),
        };
        public List<string[]> Calls { get; } = [];

        public CommandResult Run(string executable, IReadOnlyList<string> arguments, TimeSpan timeout)
        {
            RyzenSmuCliContract.EnsureReadOnly(arguments);
            Calls.Add(arguments.ToArray());
            return Responses[arguments[0]];
        }
    }

    private static PreflightReport Run(FakeCli cli, TunerConfig? cfg = null) =>
        new SmuPreflight(cli, "ryzen-smu-cli.exe").Run(cfg ?? new TunerConfig());

    [Fact]
    public void Dokumentierter_Ausgangszustand_ist_startbereit()
    {
        var cli = new FakeCli();
        var r = Run(cli);
        Assert.True(r.Ok);
        Assert.Empty(r.Findings);
        Assert.Equal(new int[16], r.Offsets);
        Assert.Equal(1, r.PboScalar);
        Assert.Equal(16, r.EnabledCores!.Length);
        Assert.Contains("Ausgangszustand entspricht", r.Text());
    }

    [Fact]
    public void Es_werden_nur_lesende_Schalter_einzeln_aufgerufen()
    {
        var cli = new FakeCli();
        Run(cli);
        Assert.Equal(4, cli.Calls.Count);
        Assert.All(cli.Calls, c =>
        {
            Assert.Single(c);
            Assert.Contains(c[0], RyzenSmuCliContract.ReadOnlySwitches);
        });
    }

    [Fact]
    public void Abweichende_CO_Werte_blockieren_und_werden_nicht_korrigiert()
    {
        var cli = new FakeCli();
        cli.Responses["--get-offsets-terse"] = new(0, "Current PBO offsets:\n-10,-10,-10,-10,-10,-10,-10,-10,-10,-10,-10,-10,-10,-10,-10,-10\n", "");
        var r = Run(cli);
        Assert.False(r.Ok);
        Assert.Contains(r.Findings, f => f is { Severity: Severity.Blocker, Check: "CO-Werte" });
        Assert.Equal(4, cli.Calls.Count); // kein zusätzlicher Aufruf
    }

    [Fact]
    public void Andere_CLI_Version_blockiert()
    {
        var cli = new FakeCli();
        cli.Responses["--version"] = new(0, "0.1.6.0-sp00n+0000000000000000000000000000000000000000\n", "");
        Assert.Contains(Run(cli).Findings, f => f is { Severity: Severity.Blocker, Check: "Version" });
    }

    [Fact]
    public void Fehlende_Administratorrechte_werden_benannt()
    {
        var cli = new FakeCli();
        foreach (var k in cli.Responses.Keys.ToList())
            cli.Responses[k] = new(1, "", "This application must be run as an administrator.\r\n");
        var r = Run(cli);
        Assert.False(r.Ok);
        Assert.Equal(4, r.Findings.Count);
        Assert.All(r.Findings, f => Assert.Contains("Keine Administratorrechte", f.Message));
        Assert.Null(r.Offsets);
    }

    [Fact]
    public void Unvollstaendige_Offsetliste_deaktivierter_Kern_und_falscher_Scalar_blockieren()
    {
        var cli = new FakeCli();
        cli.Responses["--get-offsets-terse"] = new(0, "Current PBO offsets:\n0,0,0,0,0,0,0,0,0,0,0,0,0,0,0\n", "");
        cli.Responses["--get-enabled-cores"] = new(0, string.Concat(Enumerable.Range(0, 16).Select(i => $"Core {i}: {(i == 5 ? "Disabled" : "Enabled")}\n")), "");
        cli.Responses["--get-pbo-scalar"] = new(0, "Current PBO scalar: 5\n", "");
        var r = Run(cli);
        Assert.Equal(["Kerne", "PBO Scalar", "CO-Werte"], r.Findings.Select(f => f.Check));
        Assert.All(r.Findings, f => Assert.Equal(Severity.Blocker, f.Severity));
    }

    [Fact]
    public void Timeout_Startfehler_und_unlesbare_Ausgabe_fuehren_zu_Befunden_statt_Ausnahmen()
    {
        var cli = new FakeCli();
        cli.Responses["--version"] = new(null, "", "", TimedOut: true);
        cli.Responses["--get-enabled-cores"] = new(null, "", "", StartError: "Datei nicht gefunden");
        cli.Responses["--get-pbo-scalar"] = new(0, "irgendetwas\n", "");
        cli.Responses["--get-offsets-terse"] = new(0, "Current PBO offsets:\n0,0\n", "Warnung\n");
        var r = Run(cli);
        Assert.False(r.Ok);
        Assert.Equal(4, r.Findings.Count(f => f.Severity == Severity.Blocker));
        Assert.Single(r.Findings, f => f.Severity == Severity.Warning);
        Assert.Contains("NICHT startbereit", r.Text());
    }

    [Fact]
    public void Prozessstarter_verweigert_jeden_nicht_lesenden_Schalter_vor_dem_Start()
    {
        var runner = new ProcessCommandRunner();
        // Der Pfad existiert nicht: käme es zum Startversuch, gäbe es ein Ergebnis mit StartError statt der Ausnahme.
        foreach (var args in new[]
                 {
                     new[] { "--offset", "0:-10" }, new[] { "--get-offsets-terse", "--offset" }, new[] { "--set-pbo-scalar", "1" },
                     new[] { "--disable-cores", "0" }, new[] { "--enable-all-cores" }, new[] { "--help" }, new[] { "0:-10" },
                 })
            Assert.Throws<GuardViolationException>(() => runner.Run("/nicht/vorhanden/cli", args, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void Prozessstarter_meldet_fehlendes_Programm_ohne_Ausnahme()
    {
        var r = new ProcessCommandRunner().Run(Path.Combine(Path.GetTempPath(), "gibt-es-nicht-" + Guid.NewGuid()), ["--version"], TimeSpan.FromSeconds(5));
        Assert.NotNull(r.StartError);
        Assert.Null(r.ExitCode);
    }

    [Fact]
    public void Prozessstarter_liest_Ausgabe_und_Exit_Code_eines_echten_Prozesses()
    {
        // "dotnet --version" ist plattformneutral verfügbar und verwendet nur einen erlaubten Schalter.
        var r = new ProcessCommandRunner().Run("dotnet", ["--version"], TimeSpan.FromSeconds(60));
        Assert.Null(r.StartError);
        Assert.Equal(0, r.ExitCode);
        Assert.Matches(@"^\d+\.\d+\.\d+", r.StdOut.Trim());
    }

    [Fact]
    public void Prozessstarter_beendet_haengenden_Prozess_nach_Zeitlimit_und_Preflight_laeuft_gegen_nachgebildete_CLI()
    {
        if (OperatingSystem.IsWindows()) return; // nachgebildete CLI ist ein Shell-Skript; Logik siehe Tests mit FakeCli
        var dir = Directory.CreateTempSubdirectory("cotuner-cli-").FullName;
        try
        {
            var script = Path.Combine(dir, "fake-smu-cli");
            File.WriteAllText(script, $$"""
                #!/bin/sh
                [ "$DOTNET_ROLL_FORWARD" = "Major" ] || { echo "roll-forward fehlt" >&2; exit 2; }
                echo "$@" >> "{{dir}}/calls.txt"
                case "$1" in
                  --version) [ -f "{{dir}}/hang" ] && sleep 30; echo "{{RyzenSmuCliContract.VerifiedVersion}}" ;;
                  --get-enabled-cores) i=0; while [ $i -lt 16 ]; do echo "Core $i: Enabled"; i=$((i+1)); done ;;
                  --get-pbo-scalar) echo "Current PBO scalar: 1" ;;
                  --get-offsets-terse) echo "Current PBO offsets:"; echo "0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0" ;;
                  *) exit 4 ;;
                esac
                """.Replace("\r\n", "\n"));
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var ok = new SmuPreflight(new ProcessCommandRunner(), script).Run(new TunerConfig());
            Assert.True(ok.Ok, ok.Text());
            Assert.Equal(["--version", "--get-enabled-cores", "--get-pbo-scalar", "--get-offsets-terse"],
                File.ReadAllLines(Path.Combine(dir, "calls.txt")));

            File.WriteAllText(Path.Combine(dir, "hang"), "");
            var started = DateTime.UtcNow;
            var hung = new ProcessCommandRunner().Run(script, ["--version"], TimeSpan.FromMilliseconds(500));
            Assert.True(hung.TimedOut);
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(15));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
