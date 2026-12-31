using CoTuner.Core;
using CoTuner.Preflight;
using Xunit;

namespace CoTuner.Tests;

public class CrashSiteTests
{
    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cotuner-sites-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static CrashSite Site(int trial, int index, params int[] cores) => new(trial, index, cores, CrashSites.PhasePause, trial.ToString());

    [Fact]
    public void Reihenfolge_der_Paare_wechselt_je_Test_und_jedes_Paar_behaelt_Kerne_und_Rechenverfahren()
    {
        var plain = LoadChangeProfile.PretestStages(16, 8).ToList();
        var firsts = new HashSet<string>();
        for (var shift = 0; shift < 8; shift++)
        {
            var stages = LoadChangeProfile.PretestStages(16, 8, shift: shift).ToList();
            Assert.Equal(8, stages.Count);
            firsts.Add(string.Join("+", stages[0].Layers[0].Cores));
            // dieselben acht Stufen, nur an anderer Stelle beginnend
            for (var p = 0; p < 8; p++)
            {
                var expected = plain[(p + shift) % 8].Layers[0];
                Assert.Equal(expected.Cores, stages[p].Layers[0].Cores);
                Assert.Equal(expected.Test, stages[p].Layers[0].Test);
            }
        }
        Assert.Equal(8, firsts.Count);
        // Der volle Lastwechsel enthält weiter jedes Paar schwer und leicht, und shift 0 ist die bisherige Folge.
        var full = LoadChangeProfile.StagesForAllCores(480, shift: 5);
        Assert.Equal(8, full.Take(8).Select(s => s.Layers[0].Cores[0]).Distinct().Count());
        Assert.Equal(5, full[0].Layers[0].Cores[0]);
        Assert.Equal(LoadChangeProfile.StagesForAllCores(480).Select(s => s.Levels() + s.Label), LoadChangeProfile.StagesForAllCores(480, shift: 0).Select(s => s.Levels() + s.Label));
    }

    [Fact]
    public void Schwerpunkt_stellt_den_Uebergang_nach_vorn_wiederholt_ihn_und_laesst_keine_Stufe_weg()
    {
        var stages = LoadChangeProfile.PretestStages(16, 8, wakeCore: 3, shift: 2);
        var focused = LoadChangeProfile.WithFocus(stages, [12, 4], [5, 13]);
        Assert.Equal(stages.Count + 2 * LoadChangeProfile.FocusRepeats, focused.Count);
        // dreimal der Übergang: erst 4/12, direkt danach 5/13, mit Rechenverfahren und Pause der ursprünglichen Stufen
        var from = stages.Single(st => st.Layers[0].Cores.SequenceEqual(new[] { 4, 12 }));
        var to = stages.Single(st => st.Layers[0].Cores.SequenceEqual(new[] { 5, 13 }));
        for (var i = 0; i <= LoadChangeProfile.FocusRepeats; i++)
        {
            Assert.Equal((from.Layers[0], from.PauseSeconds), (focused[2 * i].Layers[0], focused[2 * i].PauseSeconds));
            Assert.Equal((to.Layers[0], to.PauseSeconds), (focused[2 * i + 1].Layers[0], focused[2 * i + 1].PauseSeconds));
        }
        // alle ursprünglichen Stufen sind weiter enthalten, die beiden des Übergangs genau dreimal
        foreach (var st in stages) Assert.Contains(focused, f => f.Layers[0].Cores.SequenceEqual(st.Layers[0].Cores) && f.Layers[0].Light == st.Layers[0].Light);
        Assert.Equal(LoadChangeProfile.FocusRepeats + 1, focused.Count(f => f.Layers[0].Cores.SequenceEqual(new[] { 4, 12 })));
        Assert.Equal(LoadChangeProfile.FocusRepeats + 1, focused.Count(f => f.Layers[0].Cores.SequenceEqual(new[] { 5, 13 })));
        // Fehlt eine der beiden Stufen in der Folge, ändert sich nichts.
        Assert.Same(stages, LoadChangeProfile.WithFocus(stages, [4, 12], [4, 5]));
        Assert.Same(stages, LoadChangeProfile.WithFocus(stages, [4, 12], [3])); // Aufwecken eines Kerns ist keine schwere Stufe
        Assert.Same(stages, LoadChangeProfile.WithFocus(stages, null, [5, 13]));
        // Auch im vollen Lastwechsel: sechs Stufen vorn, danach alle übrigen.
        var full = LoadChangeProfile.StagesForAllCores(480, shift: 3);
        var fullFocused = LoadChangeProfile.WithFocus(full, [4, 12], [5, 13]);
        Assert.Equal(full.Count + 2 * LoadChangeProfile.FocusRepeats, fullFocused.Count);
        Assert.Equal(new[] { 4, 5, 4, 5, 4, 5 }, fullFocused.Take(6).Select(f => f.Layers[0].Cores[0]));
    }

    [Fact]
    public void Haeufung_braucht_3_von_3_oder_4_von_5_am_selben_Uebergang_und_zaehlt_Uebergang_und_Stelle_getrennt()
    {
        // Pause nach 4/12, als Nächstes hätte 5/13 begonnen
        CrashSite After(int trial, int index, int[] ended, int[]? next) => new(trial, index, ended, CrashSites.PhasePause, trial.ToString(), Next: next);
        // Last auf 5/13 lief schon, davor endete 4/12
        CrashSite During(int trial, int index, int[] running, int[]? previous) => new(trial, index, running, CrashSites.PhaseLoad, trial.ToString(), Previous: previous);
        // Vermerk stand auf dem Beginn von 5/13, die Last lief aber noch nicht (Schreibweise seit 0.31.0)
        CrashSite Between(int trial, int index, int[] ended, int[] starting) => new(trial, index, ended, CrashSites.PhasePause, trial.ToString(), starting);

        Assert.Null(CrashSites.Focus([After(1, 5, [4, 12], [5, 13]), During(2, 3, [5, 13], [4, 12])]));
        // Pause, Lastbeginn und laufende Last zählen zum selben Übergang.
        var three = new[] { After(1, 5, [4, 12], [5, 13]), During(2, 3, [5, 13], [4, 12]), Between(3, 7, [12, 4], [13, 5]) };
        var focus = CrashSites.Focus(three)!;
        Assert.Equal(("4+12", "5+13", 3, 3), (string.Join("+", focus.From), string.Join("+", focus.To), focus.Count, focus.Of));
        // 3 von 4 reicht nicht, 4 von 5 reicht
        var four = new[] { three[0], three[1], three[2], After(4, 2, [0, 8], [1, 9]) };
        Assert.Null(CrashSites.Focus(four));
        Assert.Equal(4, CrashSites.Focus([.. four, After(5, 3, [4, 12], [5, 13])])!.Count);
        // Nur die letzten fünf zählen: Eine alte Häufung verfällt, wenn die Abstürze woanders liegen.
        Assert.Null(CrashSites.Focus([.. four, After(5, 3, [4, 12], [5, 13]), After(6, 1, [1, 9], [2, 10]), After(7, 1, [2, 10], [3, 11])]));
        // Gleiches endendes Paar, aber verschiedene folgende Paare: kein gemeinsamer Übergang.
        Assert.Null(CrashSites.Focus([After(1, 5, [4, 12], [5, 13]), After(2, 5, [4, 12], [6, 14]), After(3, 5, [4, 12], [7, 15])]));
        // Einträge, die nur eine Seite kennen, zählen mit, wenn sie passt; allein begründen sie keinen Übergang.
        Assert.Null(CrashSites.Focus([After(1, 5, [4, 12], null), After(2, 5, [4, 12], null), After(3, 5, [4, 12], null)]));
        Assert.NotNull(CrashSites.Focus([After(1, 5, [4, 12], null), During(2, 1, [5, 13], null), After(3, 5, [4, 12], [5, 13])]));
        Assert.Null(CrashSites.Focus([After(1, 5, [3, 11], null), During(2, 1, [5, 13], null), After(3, 5, [4, 12], [5, 13])]));
        // Gleiche Stelle, wechselnde Übergänge: keine Häufung am Übergang, aber eine nach Stelle.
        var position = new[] { After(1, 5, [4, 12], [5, 13]), After(2, 5, [5, 13], [6, 14]), After(3, 5, [6, 14], [7, 15]) };
        Assert.Null(CrashSites.Focus(position));
        Assert.Equal(5, CrashSites.PositionCluster(position)!.Value.Index);
        Assert.Null(CrashSites.PositionCluster(three));
        Assert.Empty(CrashSites.Summary([]));
        Assert.Contains(CrashSites.Summary(position), l => l.Contains("Stelle im Ablauf"));
        Assert.Contains(CrashSites.Summary(three), l => l.Contains("zwischen der Last auf Kern 4 und 12 und der Last auf Kern 5 und 13"));
    }

    [Fact]
    public void Absturzstelle_wird_aus_dem_Vermerk_gelesen_einmal_festgehalten_und_vor_Lastbeginn_der_Pause_davor_zugeordnet()
    {
        var dir = NewDir();
        try
        {
            var marker = Path.Combine(dir, "testteil.txt");
            // Vermerk "Pause nach Stufe 3, Kerne 4 und 12"
            File.WriteAllText(marker, "17;Lastwechsel;;3;4+12;P;3+11;5+13");
            Assert.Equal("Lastwechsel", HardwareStressPort.ReadMarker(marker, 17));
            Assert.Null(HardwareStressPort.ReadMarkerCore(marker, 17));
            Assert.Null(CrashSites.Record(marker, 18)); // anderer Test
            var site = CrashSites.Record(marker, 17)!;
            Assert.Equal((3, CrashSites.PhasePause), (site.Index, site.Phase));
            Assert.Equal([4, 12], site.Cores);
            Assert.Equal(("4+12", "5+13"), (string.Join("+", site.From!), string.Join("+", site.To!))); // die folgende Stufe steht im Vermerk
            CrashSites.Record(marker, 17); // derselbe Vermerk noch einmal: kein zweiter Eintrag
            Assert.Single(CrashSites.Read(dir));

            // Vermerk "Last von Stufe 4 beginnt", der letzte Messpunkt zeigt aber noch keinen ihrer Kerne unter Last.
            File.WriteAllText(marker, "18;Lastwechsel;;4;5+13;L;4+12");
            File.SetLastWriteTimeUtc(marker, DateTime.UtcNow.AddSeconds(5));
            var head = "zeit_utc;tctl_c;ccd_c;leistung_w;takt_mhz;takt_effektiv_mhz;last_prozent;kernleistung_w;vid_v;art";
            string Row(string load) => $"2000-01-01T00:00:00.000Z;50.0;0=40.0;45.0;0=5000.0;0=100.0;{load};0=1.0;0=0.400;schnell";
            File.WriteAllLines(Path.Combine(dir, "sensoren_test-0018-stufen.csv"), [head, Row("4=99.0 5=1.0 12=98.0 13=0.0"), Row("4=2.0 5=3.0 9=60.0 12=1.0 13=0.0"), "2000-01-01T00:00:01.0"]);
            var before = CrashSites.Record(marker, 18)!;
            Assert.Equal((3, CrashSites.PhasePause), (before.Index, before.Phase));
            Assert.Equal([4, 12], before.Cores);
            Assert.Equal([5, 13], before.Other!); // nicht eindeutig: Pause nach 4/12 oder Beginn von 5/13

            // Lief die Last schon, gilt die Stufe selbst.
            File.WriteAllText(marker, "19;Lastwechsel;;4;5+13;L;4+12;6+14");
            File.SetLastWriteTimeUtc(marker, DateTime.UtcNow.AddSeconds(10));
            File.WriteAllLines(Path.Combine(dir, "sensoren_test-0019-stufen.csv"), [head, Row("4=2.0 5=97.0 12=1.0 13=99.0")]);
            var during = CrashSites.Record(marker, 19)!;
            Assert.Equal((4, CrashSites.PhaseLoad), (during.Index, during.Phase));
            Assert.Equal([5, 13], during.Cores);
            Assert.Equal(("4+12", "5+13"), (string.Join("+", during.From!), string.Join("+", during.To!)));
            // Alle drei Einträge beschreiben denselben Übergang und überstehen Schreiben und Lesen.
            Assert.All(CrashSites.Read(dir), x => Assert.Equal(("4+12", "5+13"), (string.Join("+", x.From!), string.Join("+", x.To!))));
            Assert.NotNull(CrashSites.Focus(CrashSites.Read(dir)));
            // Ein Eintrag in der Schreibweise von 0.31.0 (ohne die neuen Felder) bleibt lesbar.
            File.AppendAllText(Path.Combine(dir, CrashSites.FileName), "{\"Trial\":9,\"Index\":2,\"Cores\":[1,9],\"Phase\":\"Pause\",\"MarkerUtc\":\"x\",\"Other\":null}\n");
            Assert.Null(CrashSites.Read(dir)[^1].To);
            File.WriteAllLines(Path.Combine(dir, CrashSites.FileName), File.ReadAllLines(Path.Combine(dir, CrashSites.FileName)).SkipLast(1));

            Assert.Equal(3, CrashSites.Read(dir).Count);
            // Der Vermerk des Leerlaufs mit gewecktem Kern bleibt lesbar wie bisher.
            File.WriteAllText(marker, "20;Leerlauf;11");
            Assert.Equal(11, HardwareStressPort.ReadMarkerCore(marker, 20));
            Assert.Null(CrashSites.Record(marker, 20));
            // Eine abgeschnittene Zeile in der Liste stört nicht.
            File.AppendAllText(Path.Combine(dir, CrashSites.FileName), "{\"Trial\":21,\"Ind");
            Assert.Equal(3, CrashSites.Read(dir).Count);
        }
        finally { Directory.Delete(dir, true); }
    }
}
