using CoTuner.Cli;
using CoTuner.Core;
using CoTuner.Preflight;
using CoTuner.Simulation;

namespace CoTuner.Tests;

/// <summary>CO-Startwert je CCD (Entwurfsvorgabe).</summary>
public class CcdStartTests
{
    // 4 Kerne, 2 je CCD: CCD0 = Kerne 0 und 1, CCD1 = Kerne 2 und 3.
    private static TunerConfig Cfg => Harness.Config() with { CoresPerCcd = 2, StartOffsetPerCcd = [-20, -10] };

    [Fact]
    public void Startvektor_folgt_der_CCD_Zuordnung()
    {
        Assert.Equal([-20, -20, -10, -10], Cfg.StartVector());
        var real = new TunerConfig { StartOffsetPerCcd = [-20, -15] };
        Assert.Empty(real.Validate());
        Assert.Equal(Enumerable.Repeat(-20, 8).Concat(Enumerable.Repeat(-15, 8)), real.StartVector());
        Assert.Equal("CCD0 (Kerne 0 bis 7): -20, CCD1 (Kerne 8 bis 15): -15", real.DescribeStart());
        Assert.NotEqual(new TunerConfig().Hash(), real.Hash());
    }

    [Fact]
    public void Ungueltige_Angaben_je_CCD_werden_abgelehnt()
    {
        Assert.NotEmpty((new TunerConfig { StartOffsetPerCcd = [-20] }).Validate());
        Assert.NotEmpty((new TunerConfig { StartOffsetPerCcd = [-20, -15, -10] }).Validate());
        Assert.NotEmpty((new TunerConfig { StartOffsetPerCcd = [-20, 1] }).Validate());
        Assert.NotEmpty((new TunerConfig { StartOffsetPerCcd = [-31, 0] }).Validate());
        Assert.NotEmpty((new TunerConfig { StartOffset = -5, StartOffsetPerCcd = [-20, -15] }).Validate());
        Assert.NotEmpty((new TunerConfig { CoresPerCcd = 0 }).Validate());
    }

    [Fact]
    public void Suche_beginnt_je_Kern_beim_Startwert_seines_CCD_und_endet_auf_dem_Rueckfallwert()
    {
        var sim = new Scenario
        {
            Name = "ccd", SingleThreshold = [-30, -30, -30, -30], BootOffsetPerCore = [-20, -20, -10, -10],
            NoiseHazardPerMinute = 0,
        };
        var r = DryRun.Execute(Cfg, sim, 1);
        Assert.Equal(Phase.Done, r.State.Phase);
        Assert.Contains(r.LogLines, l => l.Contains("[-20,-20,-10,-10]"));
        Assert.DoesNotContain(r.LogLines, l => l.Contains("[-20,-20,-20,-20]") || l.Contains("[-10,-10,-10,-10]"));
        Assert.Equal([0, 0, 0, 0], r.World.ReadOffsets());
        // Kein Kern wurde je positiver als sein Startwert getestet, ausser beim Zurückstellen auf 0.
        Assert.Equal([-27, -27, -27, -27], r.State.FinalOffsets!);
    }

    [Fact]
    public void Erste_Kandidaten_liegen_einen_Grobschritt_unter_dem_Startwert_des_jeweiligen_CCD()
    {
        var h = new Harness(bootOffsets: [-20, -20, -10, -10]);
        var s = h.RunToEnd(Cfg);
        Assert.Equal(Phase.Done, s.Phase);
        Assert.Equal([-20, -20, -10, -10], h.Trials[0].Vector);
        Assert.Equal(TrialKind.Baseline, h.Trials[0].Kind);
        Assert.Equal(-25, h.CandidatesOf(0).First());
        Assert.Equal(-25, h.CandidatesOf(1).First());
        Assert.Equal(-15, h.CandidatesOf(2).First());
        Assert.Equal(-15, h.CandidatesOf(3).First());
        Assert.Equal([0, 0, 0, 0], h.Offsets);
    }

    [Fact]
    public void Nicht_bestandene_Baseline_bestaetigt_keinen_der_CCD_Startwerte()
    {
        var h = new Harness(bootOffsets: [-20, -20, -10, -10]) { Decide = _ => Harness.Fail() };
        var s = h.RunToEnd(Cfg);
        Assert.Equal(HaltReason.BaselineUnstable, s.HaltReason);
        Assert.Single(h.Trials);
        Assert.Equal([0, 0, 0, 0], h.Offsets);
    }

    [Fact]
    public void Lauf_startet_nicht_wenn_die_aktiven_Werte_nicht_zu_den_CCD_Startwerten_passen()
    {
        var h = new Harness(bootOffset: -20); // alle Kerne -20, erwartet ist CCD1 = -10
        var s = h.RunToEnd(Cfg);
        Assert.Equal(HaltReason.PreflightMismatch, s.HaltReason);
        Assert.Empty(h.Writes);
        Assert.Empty(h.Trials);
    }

    [Fact]
    public void Abfrage_beim_Start_liefert_Werte_je_CCD()
    {
        var cfg = new TunerConfig();
        var output = new StringWriter();
        Assert.True(StartValues.Resolve(ref cfg, new Dictionary<string, string>(), new StringReader("-20\n -15 \n"), output));
        Assert.Equal([-20, -15], cfg.StartOffsetPerCcd);
        Assert.Contains("CCD0 (Kerne 0 bis 7): ", output.ToString());
        Assert.Contains("CCD1 (Kerne 8 bis 15): ", output.ToString());
    }

    [Fact]
    public void Abfrage_wiederholt_bei_falscher_Eingabe_und_gibt_nach_drei_Versuchen_auf()
    {
        var cfg = new TunerConfig();
        Assert.True(StartValues.Resolve(ref cfg, new Dictionary<string, string>(), new StringReader("\nabc\n-12\n"), new StringWriter()));
        Assert.Equal([0, -12], cfg.StartOffsetPerCcd);

        cfg = new TunerConfig();
        Assert.Throws<ArgumentException>(() => StartValues.Resolve(ref cfg, new Dictionary<string, string>(), new StringReader("5\n-31\n1.5\n-20\n"), new StringWriter()));
        Assert.Throws<ArgumentException>(() => StartValues.Resolve(ref cfg, new Dictionary<string, string>(), new StringReader("-20\n"), new StringWriter()));
        Assert.Empty(cfg.StartOffsetPerCcd);
    }

    [Fact]
    public void Optionen_gehen_vor_und_ohne_Eingabemoeglichkeit_wird_nicht_gefragt()
    {
        var cfg = new TunerConfig { StartOffset = -20 };
        Assert.True(StartValues.Resolve(ref cfg, new Dictionary<string, string> { ["start-ccd0"] = "-18", ["start-ccd1"] = "-12" }, null, new StringWriter()));
        Assert.Equal([-18, -12], cfg.StartOffsetPerCcd);
        Assert.Null(cfg.StartOffset);

        cfg = new TunerConfig();
        Assert.Throws<ArgumentException>(() => StartValues.Resolve(ref cfg, new Dictionary<string, string> { ["start-ccd0"] = "-18" }, null, new StringWriter()));
        Assert.Throws<ArgumentException>(() => StartValues.Resolve(ref cfg, new Dictionary<string, string> { ["start-ccd0"] = "-18", ["start-ccd1"] = "-40" }, null, new StringWriter()));
        Assert.False(StartValues.Resolve(ref cfg, new Dictionary<string, string>(), null, new StringWriter()));

        // Konfiguration mit eigenem Startwert: keine Abfrage.
        cfg = new TunerConfig { StartOffset = -20 };
        Assert.False(StartValues.Resolve(ref cfg, new Dictionary<string, string>(), new StringReader("-5\n-5\n"), new StringWriter()));
        Assert.Equal(-20, cfg.StartOffset);
    }

    private sealed class Cli(string offsets) : ICommandRunner
    {
        public CommandResult Run(string executable, IReadOnlyList<string> arguments, TimeSpan timeout) => arguments[0] switch
        {
            "--version" => new CommandResult(0, RyzenSmuCliContract.VerifiedVersion + "\n", ""),
            "--get-enabled-cores" => new CommandResult(0, string.Concat(Enumerable.Range(0, 16).Select(i => $"Core {i}: Enabled\n")), ""),
            "--get-pbo-scalar" => new CommandResult(0, "Current PBO scalar: 1\n", ""),
            _ => new CommandResult(0, "Current PBO offsets:\n" + offsets + "\n", ""),
        };
    }

    [Fact]
    public void Preflight_vergleicht_mit_den_Startwerten_je_CCD()
    {
        var cfg = new TunerConfig { StartOffsetPerCcd = [-20, -15] };
        var match = string.Join(",", Enumerable.Repeat("-20", 8).Concat(Enumerable.Repeat("-15", 8)));
        var all20 = string.Join(",", Enumerable.Repeat("-20", 16));
        Assert.True(new SmuPreflight(new Cli(match), "x").Run(cfg).Ok);
        var report = new SmuPreflight(new Cli(all20), "x").Run(cfg);
        Assert.False(report.Ok);
        Assert.Contains("CCD1 (Kerne 8 bis 15): -15", report.Text());
    }
}
