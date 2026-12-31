using CoTuner.Core;
using CoTuner.Zen;

namespace CoTuner.Tests;

/// <summary>Schreibtest für Curve Shaper und Taktgrenze gegen eine nachgebildete CPU.</summary>
public class ZenWriteTestTests
{
    private sealed class FakeCpu : IZenTestPort
    {
        public int Boost = 5750;
        /// <summary>Taktgrenze beim ersten Lesen, wie sie sich der echte Schreibweg merkt.</summary>
        public int BoostStart = 5750;
        public readonly int[] Low = new int[5];
        public int[] High = new int[5];
        public bool IgnoreWrites, BitSevenInReadback, WrongField;
        public int WriteStatus;
        /// <summary>So viele Schreibzugriffe ab dem zweiten bleiben ohne Wirkung (Zurückstellen scheitert).</summary>
        public int IgnoreRestores;
        public readonly List<string> Writes = [];

        public ZenReadout Read() => new("GraniteRidge", 0x00625700, 0x6E, 0, [(uint)Boost, 0, 0, 0, 0, 0], 0x84, 0,
            [.. Enumerable.Range(0, 5).Select(t => ((uint)(byte)(sbyte)High[t] << 24) | ((uint)(byte)(sbyte)Low[t] << 8) | (BitSevenInReadback && Low[t] != 0 ? 0x80u : 0u) | (uint)t), 0]);

        private bool Effective() => !IgnoreWrites && WriteStatus == 0 && !(Writes.Count > 1 && IgnoreRestores-- > 0);

        public int WriteShaperLow(int tier, int low)
        {
            Assert.True(ZenStatesTestPort.IsShaperAllowed(tier, low));
            Writes.Add($"shaper {tier} {low}");
            if (Effective()) { if (WrongField) High[tier] = low; else Low[tier] = low; }
            return WriteStatus;
        }

        public int WriteBoostLimit(int mhz)
        {
            Assert.True(ZenStatesTestPort.IsBoostAllowed(mhz, BoostStart));
            Writes.Add($"takt {mhz}");
            if (Effective()) Boost = mhz;
            return WriteStatus;
        }
    }

    private static (ZenWriteTest Test, List<string> Lines) Make(FakeCpu cpu)
    {
        var lines = new List<string>();
        return (new ZenWriteTest(cpu, lines.Add), lines);
    }

    [Fact]
    public void Beide_Schritte_setzen_lesen_zurueck_und_stellen_zurueck()
    {
        var cpu = new FakeCpu();
        var (test, lines) = Make(cpu);
        var shaper = test.RunShaper();
        var boost = test.RunBoost();
        Assert.True(shaper.Passed);
        Assert.True(boost.Passed);
        Assert.Equal(new[] { "shaper 2 -1", "shaper 2 0", "takt 5775", "takt 5750" }, cpu.Writes);
        Assert.Equal(5750, cpu.Boost);
        Assert.All(cpu.Low, v => Assert.Equal(0, v));
        Assert.Contains(lines, l => l.Contains("Der Wert steht genau dort, wo er erwartet wird."));
        Assert.Contains(lines, l => l.Contains("Gelesene Taktgrenze: 5775 MHz"));
    }

    [Fact]
    public void Gesetztes_Bit_sieben_in_der_Antwort_stoert_die_Auswertung_nicht()
    {
        var cpu = new FakeCpu { BitSevenInReadback = true };
        Assert.True(Make(cpu).Test.RunShaper().Passed);
    }

    [Theory]
    [InlineData(5760, 0)]   // nicht im 25-MHz-Raster
    [InlineData(4400, 0)]   // kein plausibler Ausgangswert
    [InlineData(5975, 0)]   // über der Obergrenze des Programms
    [InlineData(5750, -3)]
    public void Unerwarteter_Ausgangszustand_es_wird_nichts_geschrieben(int boost, int low)
    {
        var cpu = new FakeCpu { Boost = boost };
        cpu.Low[4] = low;
        var (test, lines) = Make(cpu);
        var a = test.RunShaper();
        var b = test.RunBoost();
        Assert.False(a.Attempted);
        Assert.False(b.Attempted);
        Assert.False(a.Passed || b.Passed);
        Assert.Empty(cpu.Writes);
        Assert.Contains(lines, l => l.StartsWith("NICHT geschrieben:"));
    }

    [Fact]
    public void Wirkungsloser_Schreibbefehl_wird_erkannt_und_der_Ausgangszustand_bestaetigt()
    {
        var cpu = new FakeCpu { IgnoreWrites = true };
        var (test, lines) = Make(cpu);
        var a = test.RunShaper();
        Assert.True(a is { Attempted: true, Written: true, Applied: false, Restored: true, Passed: false });
        var b = test.RunBoost();
        Assert.True(b is { Attempted: true, Applied: false, Restored: true, Passed: false });
        Assert.Contains(lines, l => l.Contains("keine sichtbare Wirkung"));
    }

    [Fact]
    public void Abgelehnter_Schreibbefehl_besteht_nicht()
    {
        var cpu = new FakeCpu { WriteStatus = unchecked((int)0x80004005) };
        var a = Make(cpu).Test.RunShaper();
        Assert.True(a is { Attempted: true, Written: false, Applied: false, Restored: true, Passed: false });
        Assert.Contains("abgelehnt", a.Summary);
    }

    [Fact]
    public void Wert_an_unerwarteter_Stelle_besteht_nicht_wird_aber_zurueckgestellt()
    {
        var cpu = new FakeCpu { WrongField = true };
        var (test, lines) = Make(cpu);
        var a = test.RunShaper();
        Assert.True(a is { Written: true, Applied: false, Restored: true });
        Assert.Contains(lines, l => l.Contains("NICHT wie erwartet"));
        Assert.All(cpu.High, v => Assert.Equal(0, v));
    }

    [Fact]
    public void Zurueckstellen_wird_einmal_wiederholt_und_ein_Scheitern_deutlich_gemeldet()
    {
        var once = new FakeCpu { IgnoreRestores = 1 };
        var a = Make(once).Test.RunBoost();
        Assert.True(a.Passed);
        Assert.Equal(new[] { "takt 5775", "takt 5750", "takt 5750" }, once.Writes);

        var never = new FakeCpu { IgnoreRestores = 99 };
        var (test, lines) = Make(never);
        var b = test.RunShaper();
        Assert.True(b is { Attempted: true, Restored: false, Passed: false });
        Assert.Contains("ZURÜCKSTELLEN NICHT BESTÄTIGT", b.Summary);
        Assert.Equal(3, never.Writes.Count);
        // Der zweite Schritt verweigert danach von selbst: Der Curve Shaper steht nicht auf 0.
        var c = test.RunBoost();
        Assert.False(c.Attempted);
        Assert.Equal(3, never.Writes.Count);
        Assert.Contains(lines, l => l.Contains("Der Curve Shaper steht nicht überall auf 0."));
    }

    [Fact]
    public void Schranke_und_Aufbau_des_Schreibarguments()
    {
        Assert.True(ZenStatesTestPort.IsShaperAllowed(2, -1));
        Assert.True(ZenStatesTestPort.IsShaperAllowed(2, 0));
        Assert.False(ZenStatesTestPort.IsShaperAllowed(2, -2));
        Assert.False(ZenStatesTestPort.IsShaperAllowed(2, 1));
        Assert.False(ZenStatesTestPort.IsShaperAllowed(1, -1));
        Assert.False(ZenStatesTestPort.IsShaperAllowed(1, 0));
        Assert.True(ZenStatesTestPort.IsBoostAllowed(5750, 5750));
        Assert.True(ZenStatesTestPort.IsBoostAllowed(5775, 5750));
        Assert.False(ZenStatesTestPort.IsBoostAllowed(5800, 5750));
        Assert.False(ZenStatesTestPort.IsBoostAllowed(5725, 5750));
        // Andere Modelle haben einen anderen Ausgangswert; erlaubt ist immer nur er selbst und 25 MHz darüber.
        Assert.True(ZenStatesTestPort.IsBoostAllowed(5450, 5450));
        Assert.True(ZenStatesTestPort.IsBoostAllowed(5475, 5450));
        Assert.False(ZenStatesTestPort.IsBoostAllowed(5750, 5450));
        Assert.False(ZenStatesTestPort.IsBoostAllowed(5975, 5950));   // nie über die Obergrenze des Programms
        Assert.False(ZenStatesTestPort.IsBoostAllowed(5460, 5460));   // nicht im 25-MHz-Raster
        Assert.False(ZenStatesTestPort.IsBoostAllowed(3000, 3000));   // kein plausibler Ausgangswert
        // Wie SetCurveShaperMargin.cs der Bibliothek: hoch << 24 | mittel << 16 | niedrig << 8 | Bit 7 | Bereich.
        Assert.Equal(0x0000FF82u, ZenStatesTestPort.ShaperArgument(2, -1));
        Assert.Equal(0x00000082u, ZenStatesTestPort.ShaperArgument(2, 0));
        Assert.Equal(new ShaperTier(2, 2, -1, 0, 0, 0x0000FF82), ZenReadout.Decode(2, ZenStatesTestPort.ShaperArgument(2, -1)));
    }
}
