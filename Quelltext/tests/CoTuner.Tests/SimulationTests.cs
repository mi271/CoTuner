using System.Text.Json;
using CoTuner.Core;
using CoTuner.Simulation;

namespace CoTuner.Tests;

public class SimulationTests
{
    private static readonly int[] Single = [-22, -17, -26, -31, -19, -24, -28, -21, -33, -27, -14, -29, -23, -35, -25, -20];
    private static readonly int[] Combo = [-22, -17, -26, -27, -19, -24, -28, -21, -33, -27, -14, -29, -19, -35, -25, -20];

    private static Scenario Stochastic(double noise = 0) => new()
    {
        Name = "test", SingleThreshold = Single, ComboThreshold = Combo, NoiseHazardPerMinute = noise,
    };

    private static Scenario Hard() => Stochastic() with { HazardPerMinuteAtOneStep = 1000, HazardGrowth = 1 };

    public static TheoryData<FineStrategy, bool, double> Matrix()
    {
        var d = new TheoryData<FineStrategy, bool, double>();
        foreach (var s in Enum.GetValues<FineStrategy>())
        foreach (var whea in new[] { false, true })
        foreach (var noise in new[] { 0.0, 0.0002 })
            d.Add(s, whea, noise);
        return d;
    }

    /// <summary>Prüft die Sicherheitsregeln ausschliesslich anhand des Ereignisprotokolls, über viele Seeds.</summary>
    [Theory]
    [MemberData(nameof(Matrix))]
    public void Sicherheitsregeln_gelten_fuer_jeden_Seed(FineStrategy strategy, bool wheaVerified, double noise)
    {
        var cfg = new TunerConfig
        {
            FineStrategy = strategy, PerCoreMinutes = 20, ComboMinutes = 20, BaselineMinutes = 20,
            WheaApicMappingVerified = wheaVerified,
            ApicToCore = wheaVerified ? SimWorld.SimulatedApicMap(16) : new(),
        };
        for (ulong seed = 1; seed <= 60; seed++)
        {
            var r = DryRun.Execute(cfg, Stochastic(noise), seed);
            var ctx = $"{strategy}/whea={wheaVerified}/noise={noise}/seed={seed}";

            Assert.True(r.State.Phase is Phase.Done or Phase.Halted, ctx);
            Assert.Null(r.State.InFlight);
            Assert.True(r.State.TrialsRun <= cfg.MaxTrials + 8, ctx);
            Assert.Equal(cfg.ReferenceVector(), r.World.ReadOffsets()); // Ende immer auf Referenz
            Assert.All(r.World.WriteHistory, w => Assert.All(w, v => Assert.InRange(v, cfg.FloorOffset, cfg.ReferenceOffset)));

            var failBound = new int?[16];
            var passed = Enumerable.Range(0, 16).Select(_ => new HashSet<int> { 0 }).ToArray();
            var lastSeq = 0;
            foreach (var line in r.LogLines)
            {
                var e = JsonDocument.Parse(line).RootElement;
                Assert.Equal(++lastSeq, e.GetProperty("seq").GetInt32()); // lückenloses Protokoll
                var data = e.GetProperty("data");
                switch (e.GetProperty("type").GetString())
                {
                    case "candidate_failed":
                    {
                        int core = data.GetProperty("core").GetInt32(), value = data.GetProperty("value").GetInt32();
                        failBound[core] = Math.Max(failBound[core] ?? int.MinValue, value);
                        break;
                    }
                    case "candidate_passed":
                        passed[data.GetProperty("core").GetInt32()].Add(data.GetProperty("value").GetInt32());
                        break;
                    case "smu_write":
                    {
                        Assert.True(data.GetProperty("ok").GetBoolean(), ctx);
                        var v = data.GetProperty("vector").EnumerateArray().Select(x => x.GetInt32()).ToArray();
                        for (var i = 0; i < 16; i++)
                            if (failBound[i] is { } fb)
                                Assert.True(v[i] > fb, $"{ctx}: Kern {i} auf {v[i]} gesetzt trotz Fehler bei {fb}");
                        break;
                    }
                    case "trial_started" when data.GetProperty("kind").GetString() == "PerCore":
                    {
                        var core = data.GetProperty("core").GetInt32();
                        var v = data.GetProperty("vector").EnumerateArray().Select(x => x.GetInt32()).ToArray();
                        for (var i = 0; i < 16; i++)
                            if (i != core) Assert.Contains(v[i], passed[i]); // alle anderen Kerne auf bestandenem Wert
                        Assert.DoesNotContain(v[core], passed[core]);        // der Kandidat ist neu
                        break;
                    }
                }
            }

            if (r.State.Phase == Phase.Done)
                for (var i = 0; i < 16; i++)
                {
                    Assert.Equal(Math.Min(r.State.Cores[i].Current + cfg.SafetyMargin, 0), r.State.FinalOffsets![i]);
                    Assert.Contains(r.State.Cores[i].Current, passed[i]);
                }
            else Assert.Null(r.State.FinalOffsets);
        }
    }

    [Theory]
    [InlineData(FineStrategy.TowardZeroFromFailure)]
    [InlineData(FineStrategy.FromLastPass)]
    [InlineData(FineStrategy.Bisect)]
    public void Bei_harter_Grenze_wird_exakt_die_simulierte_Grenze_gefunden(FineStrategy strategy)
    {
        var cfg = new TunerConfig { FineStrategy = strategy, MaxSystemCrashes = 200, MaxFailuresPerCore = 50 };
        for (ulong seed = 1; seed <= 25; seed++)
        {
            var r = DryRun.Execute(cfg, Hard(), seed);
            Assert.Equal(Phase.Done, r.State.Phase);
            for (var i = 0; i < 16; i++)
            {
                var truth = Math.Max(Math.Max(Single[i], Combo[i]), cfg.FloorOffset);
                Assert.Equal(truth, r.State.Cores[i].Current);
            }
        }
    }

    [Fact]
    public void Gleicher_Seed_und_gleiche_Konfiguration_ergeben_identisches_Protokoll()
    {
        var cfg = new TunerConfig();
        var a = DryRun.Execute(cfg, Stochastic(0.0002), 42);
        var b = DryRun.Execute(cfg, Stochastic(0.0002), 42);
        var c = DryRun.Execute(cfg, Stochastic(0.0002), 43);

        Assert.Equal(a.LogHash, b.LogHash);
        Assert.Equal(a.LogLines, b.LogLines);
        Assert.NotEqual(a.LogHash, c.LogHash);
    }

    [Fact]
    public void Dateibasierter_Lauf_ist_identisch_zum_Lauf_im_Speicher()
    {
        var dir = Directory.CreateTempSubdirectory("cotuner-test-").FullName;
        try
        {
            var cfg = new TunerConfig();
            var mem = DryRun.Execute(cfg, Stochastic(), 7);
            var file = DryRun.Execute(cfg, Stochastic(), 7,
                new FileCheckpointStore(Path.Combine(dir, "checkpoint.json")), Path.Combine(dir, "events.jsonl"));

            Assert.True(mem.State.SystemCrashes > 0); // der Lauf enthält Resume über die Checkpoint-Datei
            Assert.Equal(mem.LogHash, file.LogHash);
            Assert.Equal(mem.LogLines, File.ReadAllLines(Path.Combine(dir, "events.jsonl")));
            Assert.Equal(mem.State.FinalOffsets, new FileCheckpointStore(Path.Combine(dir, "checkpoint.json")).Load()!.FinalOffsets);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Simulierter_Neustart_setzt_die_CO_Register_zurueck()
    {
        var w = new SimWorld(Stochastic(), 1);
        w.WriteOffsets(Enumerable.Repeat(-10, 16).ToArray());
        w.Reboot();
        Assert.All(w.ReadOffsets(), v => Assert.Equal(0, v));
    }

    [Fact]
    public void Simulierte_Readback_Abweichung_stoppt_den_Lauf()
    {
        var sc = Stochastic();
        var world = new SimWorld(sc, 3) { CorruptWriteNumber = 5 };
        var r = DryRun.Execute(new TunerConfig(), sc, 3, world: world);
        Assert.Equal(HaltReason.ReadbackMismatch, r.State.HaltReason);
        Assert.Null(r.State.FinalOffsets);
    }

    [Fact]
    public void Zufallsgenerator_liefert_die_Referenzfolge_von_SplitMix64()
    {
        // Referenzwerte der veröffentlichten SplitMix64-Implementierung für Seed 1234567.
        var rng = new SplitMix64(1234567);
        Assert.Equal(6457827717110365317UL, rng.NextUInt64());
        Assert.Equal(3203168211198807973UL, rng.NextUInt64());
        Assert.Equal(9817491932198370423UL, rng.NextUInt64());
        Assert.InRange(new SplitMix64(1).NextDouble(), 0.0, 1.0);
    }
}
