using CoTuner.Core;
using CoTuner.Preflight;

namespace CoTuner.Tests;

/// <summary>Startwert der Suche getrennt vom sicheren Rückfallwert (Beispiel: Start -20, Rückfall 0).</summary>
public class StartOffsetTests
{
    private static TunerConfig Cfg => Harness.Config() with { StartOffset = -20 };

    [Fact]
    public void Suche_beginnt_beim_Startwert_nachdem_dieser_die_eigene_Baseline_bestanden_hat()
    {
        var h = new Harness(bootOffset: -20);
        var s = h.RunToEnd(Cfg);

        Assert.Equal(TrialKind.Baseline, h.Trials[0].Kind);
        Assert.Equal([-20, -20, -20, -20], h.Trials[0].Vector);
        Assert.Equal([-25, -30], h.CandidatesOf(0));
        Assert.Equal(Phase.Done, s.Phase);
        Assert.Equal([-27, -27, -27, -27], s.FinalOffsets!);
    }

    [Fact]
    public void Am_Ende_wird_auf_den_sicheren_Rueckfallwert_gestellt_nicht_auf_den_Startwert()
    {
        var h = new Harness(bootOffset: -20);
        h.RunToEnd(Cfg);
        Assert.Equal([0, 0, 0, 0], h.Offsets);
    }

    [Fact]
    public void Gescheiterte_Baseline_bestaetigt_den_Startwert_nicht()
    {
        var h = new Harness(bootOffset: -20) { Decide = _ => Harness.Fail() };
        var s = h.RunToEnd(Cfg);

        Assert.Equal(HaltReason.BaselineUnstable, s.HaltReason);
        Assert.Contains("-20", s.HaltDetail);
        Assert.All(s.Cores, c => Assert.Empty(c.Passed)); // -20 gilt nicht als bestanden
        Assert.Null(s.FinalOffsets);
        Assert.Equal([0, 0, 0, 0], h.Offsets);            // zurück auf den sicheren Wert
    }

    [Fact]
    public void Aktive_Werte_ungleich_Startwert_stoppen_vor_dem_ersten_Schreibzugriff()
    {
        var h = new Harness(bootOffset: 0); // System steht auf 0, konfiguriert ist Start -20
        var s = h.RunToEnd(Cfg);
        Assert.Equal(HaltReason.PreflightMismatch, s.HaltReason);
        Assert.Empty(h.Writes);
        Assert.Empty(h.Trials);
    }

    [Fact]
    public void Faellt_der_Startwert_spaeter_aus_geht_die_Suche_Richtung_Rueckfallwert_weiter()
    {
        // Kern 1 besteht die Baseline, fällt später im Kombinationstest aber mit einem WHEA-Ereignis
        // (nachgewiesene Zuordnung) aus, solange er negativer als -18 steht.
        var h = new Harness(bootOffset: -20);
        h.Decide = t => t.Kind switch
        {
            TrialKind.PerCore when t.Core == 1 && t.Candidate < -18 => Harness.Fail(),
            TrialKind.Combo or TrialKind.Isolation when t.Vector[1] < -18 => Harness.Fail(OutcomeKind.WheaError, apic: 2),
            _ => Harness.Pass(t),
        };

        var s = h.RunToEnd(Cfg with
        {
            WheaApicMappingVerified = true, ApicToCore = new() { [0] = 0, [2] = 1, [4] = 2, [6] = 3 },
        });

        Assert.Equal(Phase.Done, s.Phase);
        Assert.Contains(-20, s.Cores[1].Failed);
        Assert.Equal(-18, s.Cores[1].Current);
        Assert.Equal(-15, s.FinalOffsets![1]);
        Assert.All(h.Writes, w => Assert.All(w, v => Assert.InRange(v, -30, 0)));
    }

    [Fact]
    public void Startwert_ausserhalb_des_erlaubten_Bereichs_wird_abgelehnt()
    {
        Assert.NotEmpty((new TunerConfig { StartOffset = 1 }).Validate());
        Assert.NotEmpty((new TunerConfig { StartOffset = -31 }).Validate());
        Assert.Empty((new TunerConfig { StartOffset = -20 }).Validate());
        Assert.Equal(0, new TunerConfig().StartOffsetFor(5));
        Assert.NotEqual(new TunerConfig().Hash(), (new TunerConfig { StartOffset = -20 }).Hash());
    }

    private sealed class Cli(string offsets) : ICommandRunner
    {
        public CommandResult Run(string executable, IReadOnlyList<string> arguments, TimeSpan timeout) => arguments[0] switch
        {
            "--version" => new(0, RyzenSmuCliContract.VerifiedVersion + "\n", ""),
            "--get-enabled-cores" => new(0, string.Concat(Enumerable.Range(0, 16).Select(i => $"Core {i}: Enabled\n")), ""),
            "--get-pbo-scalar" => new(0, "Current PBO scalar: 1\n", ""),
            _ => new(0, "Current PBO offsets:\n" + offsets + "\n", ""),
        };
    }

    [Fact]
    public void Preflight_vergleicht_mit_dem_Startwert()
    {
        // Beispielausgabe: alle 16 Kerne auf -20.
        var minus20 = string.Join(",", Enumerable.Repeat("-20", 16));
        Assert.True(new SmuPreflight(new Cli(minus20), "x").Run(new TunerConfig { StartOffset = -20 }).Ok);
        var mismatch = new SmuPreflight(new Cli(minus20), "x").Run(new TunerConfig());
        Assert.False(mismatch.Ok);
        Assert.Contains("Startwert 0", mismatch.Findings.Single().Message);
    }
}
