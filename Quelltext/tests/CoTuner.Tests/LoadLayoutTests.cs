using CoTuner.Core;
using CoTuner.Preflight;
using Xunit;

namespace CoTuner.Tests;

/// <summary>Das Lastprofil auf jedem unterstützten Aufbau: nur vorhandene Kerne, jeder Kern kommt vor, Paare über beide Hälften.</summary>
public class LoadLayoutTests
{
    public static TheoryData<int, int> Layouts => new() { { 6, 6 }, { 8, 8 }, { 12, 6 }, { 16, 8 } };

    private static IEnumerable<LoadLayer> Layers(IEnumerable<LoadStage> stages) => stages.SelectMany(s => s.Layers);

    private static void AssertValid(IReadOnlyList<LoadStage> stages, int coreCount)
    {
        Assert.NotEmpty(stages);
        Assert.All(Layers(stages), l =>
        {
            Assert.NotEmpty(l.Cores);
            Assert.All(l.Cores, c => Assert.InRange(c, 0, coreCount - 1));
            Assert.Equal(l.Cores.Count, l.Cores.Distinct().Count());
            Assert.True(l.Seconds > 0);
        });
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void Volle_Lastwechsel_nutzen_nur_vorhandene_Kerne_und_erreichen_jeden(int coreCount, int coresPerCcd)
    {
        foreach (var seconds in new[] { 120, 480, 1800, 3600 })
            for (var rotate = 0; rotate < 3; rotate++)
                foreach (var shift in new[] { 0, 3, 7 })
                {
                    var stages = LoadChangeProfile.StagesForAllCores(seconds, coreCount, coresPerCcd, rotate: rotate, shift: shift);
                    AssertValid(stages, coreCount);
                    var pairs = Layers(stages).Where(l => l.Cores.Count == 2).ToList();
                    Assert.Equal(Enumerable.Range(0, coreCount), pairs.SelectMany(l => l.Cores).Distinct().Order());
                    // Je ein Kern aus jeder Hälfte; bei zwei CCDs ist das je ein Kern aus jedem CCD.
                    Assert.All(pairs, l => Assert.True(l.Cores.Min() < coreCount / 2 && l.Cores.Max() >= coreCount / 2, string.Join(" ", l.Cores)));
                    // In langen Tests kommt die Treppe dazu; ihre Schichten ergeben zusammen alle Kerne.
                    if (seconds >= 3600) Assert.Contains(stages, s => s.Layers.SelectMany(l => l.Cores).Distinct().Count() == coreCount);
                }
    }

    [Theory]
    [InlineData(6, 6, "1-2-4-6")]
    [InlineData(8, 8, "1-2-4-8")]
    [InlineData(12, 6, "1-2-4-8-12")]
    [InlineData(16, 8, "1-2-4-8-16")]
    public void Treppe_endet_bei_der_Kernzahl_des_Prozessors(int coreCount, int coresPerCcd, string stair)
    {
        Assert.Equal(stair, LoadChangeProfile.StairText(coreCount, coresPerCcd));
        var levels = stair.Split('-').Select(int.Parse).ToArray();
        var stage = LoadChangeProfile.StagesForAllCores(3600, coreCount, coresPerCcd).First(s => s.Layers.Count > 2);
        // Die Schichten der Treppe ergänzen sich zu genau diesen Stufen.
        var active = new HashSet<int>();
        var seen = new List<int>();
        foreach (var layer in stage.Layers.OrderBy(l => l.StartSecond))
        {
            active.UnionWith(layer.Cores);
            seen.Add(active.Count);
        }
        Assert.Equal(levels, seen.Distinct().Order());
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void Vortest_Messung_und_Leerlauf_passen_zum_Aufbau(int coreCount, int coresPerCcd)
    {
        for (var shift = 0; shift < 9; shift += 4)
        {
            var pre = LoadChangeProfile.PretestStages(coreCount, coresPerCcd, wakeCore: coreCount - 1, shift: shift);
            AssertValid(pre, coreCount);
            Assert.Equal(Enumerable.Range(0, coreCount), Layers(pre).SelectMany(l => l.Cores).Distinct().Order());
            var measure = LoadChangeProfile.MeasurementStages(coreCount, coresPerCcd, cycle: shift, shift: shift);
            AssertValid(measure, coreCount);
            Assert.Equal(Enumerable.Range(0, coreCount), Layers(measure).Where(l => l.Cores.Count <= 2).SelectMany(l => l.Cores).Distinct().Order());
        }
        var idle = LoadChangeProfile.IdleStages(900, coreCount);
        AssertValid(idle, coreCount);
        Assert.Equal(Enumerable.Range(0, coreCount), Layers(idle).SelectMany(l => l.Cores).Distinct().Order());
        for (var core = 0; core < coreCount; core++)
        {
            var single = LoadChangeProfile.StagesForCore(core, 600, coreCount, coresPerCcd);
            AssertValid(single, coreCount);
            Assert.Contains(Layers(single), l => l.Cores.Count == 1 && l.Cores[0] == core);
        }
    }

    [Fact]
    public void Logische_Prozessoren_folgen_der_Zahl_der_Threads_je_Kern()
    {
        Assert.Equal(new[] { 10, 11 }, YCruncherStressConfig.LogicalCpusOfCore(5, 6));
        Assert.Equal(new[] { 5 }, YCruncherStressConfig.LogicalCpusOfCore(5, 6, threadsPerCore: 1));
        Assert.Equal(Enumerable.Range(0, 24), YCruncherStressConfig.AllLogicalCpus(12));
        Assert.Equal(Enumerable.Range(0, 12), YCruncherStressConfig.AllLogicalCpus(12, threadsPerCore: 1));
        Assert.Throws<GuardViolationException>(() => YCruncherStressConfig.LogicalCpusOfCore(6, 6));
        // Speicherbedarf der Last: 512 MiB je logischem Prozessor.
        Assert.Equal(12L * 512 * 1024 * 1024, new CpuLayout(1, 6, 2).LoadMemoryBytes);
        Assert.Equal(16L * 512 * 1024 * 1024, new CpuLayout(2, 8, 1).LoadMemoryBytes);
    }
}
