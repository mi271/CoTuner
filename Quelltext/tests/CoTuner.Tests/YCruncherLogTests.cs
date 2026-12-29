using CoTuner.Core;

namespace CoTuner.Tests;

/// <summary>Logauswertung gegen nachgebildete y-cruncher-Protokolle (siehe fixtures/ycruncher-nachgebildet/HERKUNFT.txt).</summary>
public class YCruncherLogTests
{
    private static readonly string Dir = Path.Combine(AppContext.BaseDirectory, "fixtures", "ycruncher-nachgebildet");
    private const string StressShort = "stresstest-kurz.txt";
    private const string StressLong = "stresstest-lang.txt";
    private const string PiComplete = "berechnung-vollstaendig.txt";
    private const string PiTruncated = "berechnung-abgeschnitten.txt";

    private static string Text(string name) => File.ReadAllText(Path.Combine(Dir, name));
    private static readonly YCruncherStressLogInterpreter Stress = new();
    private static readonly YCruncherComputationLogInterpreter Pi = new();

    [Fact]
    public void Fehlerfreie_Stresstest_Protokolle_gelten_als_bestanden()
    {
        Assert.Equal(LogVerdict.Passed, Stress.Interpret(Text(StressShort)));
        Assert.Equal(LogVerdict.Passed, Stress.Interpret(Text(StressLong)));
        Assert.Equal(5, YCruncherStressLogInterpreter.CountPassed(Text(StressShort)));
        Assert.Equal(21, YCruncherStressLogInterpreter.CountPassed(Text(StressLong)));
    }

    [Fact]
    public void Vollstaendige_Berechnung_gilt_als_bestanden()
        => Assert.Equal(LogVerdict.Passed, Pi.Interpret(Text(PiComplete)));

    [Fact]
    public void Abgeschnittenes_Protokoll_gilt_als_unvollstaendig()
    {
        Assert.Equal(995, new FileInfo(Path.Combine(Dir, PiTruncated)).Length);
        Assert.Equal(LogVerdict.Incomplete, Pi.Interpret(Text(PiTruncated)));

        // Durch den ganzen Weg: weder bestanden noch Rechenfehler, also keine CO-Korrektur.
        var read = new RobustLogReader(new RetryPolicy(), _ => { }).Read(Path.Combine(Dir, PiTruncated), Pi);
        Assert.Equal(LogReadStatus.Incomplete, read.Status);
        var o = TrialEvaluator.Evaluate(new ProcessOutcome(ProcessEnd.ExitedAbnormally, true, 5), read);
        Assert.Equal(OutcomeKind.ToolError, o.Kind);
    }

    [Fact]
    public void Vollstaendiges_Protokoll_ergibt_ueber_den_ganzen_Weg_bestanden()
    {
        var read = new RobustLogReader(new RetryPolicy(), _ => { }).Read(Path.Combine(Dir, StressShort), Stress);
        Assert.Equal(new LogReadResult(LogReadStatus.Complete, LogVerdict.Passed, 1), read);
        Assert.Equal(OutcomeKind.Pass, TrialEvaluator.Evaluate(new ProcessOutcome(ProcessEnd.ExitedCleanly, true, 5, 0), read).Kind);
    }

    [Fact]
    public void An_jeder_Stelle_abgeschnittenes_Stresstest_Protokoll_ist_nie_bestanden()
    {
        var full = Text(StressShort);
        var finished = full.IndexOf("Test Finished.", StringComparison.Ordinal);
        for (var cut = 0; cut < finished + "Test Finished.".Length; cut += 7)
            Assert.NotEqual(LogVerdict.Passed, Stress.Interpret(full[..cut]));
        Assert.Equal(LogVerdict.Incomplete, Stress.Interpret(full[..finished]));
    }

    [Fact]
    public void An_jeder_Stelle_abgeschnittene_Berechnung_ist_nie_bestanden()
    {
        var full = Text(PiComplete);
        var end = full.IndexOf("Validation File:", StringComparison.Ordinal);
        for (var cut = 0; cut < end; cut += 7)
            Assert.NotEqual(LogVerdict.Passed, Pi.Interpret(full[..cut]));
    }

    [Fact]
    public void Protokolle_werden_nicht_mit_dem_falschen_Auswerter_bestanden()
    {
        Assert.Equal(LogVerdict.Unrecognized, Stress.Interpret(Text(PiComplete)));
        Assert.Equal(LogVerdict.Unrecognized, Pi.Interpret(Text(StressShort)));
        Assert.Equal(LogVerdict.Unrecognized, Stress.Interpret(""));
    }

    // Fehlerbild laut Beschreibung im CoreCycler-Skript; ein echtes Fehlerprotokoll liegt nicht vor.
    [Theory]
    [InlineData("Running N63: Failed  Test Speed:  1.00 * 10^10  bits / sec\r\nErrors encountered. Stopping test...\r\n")]
    [InlineData("Exception Encountered: AlgorithmFailedException\r\n\r\nRedundancy Check Failed\r\n")]
    [InlineData("Error(s) encountered on logical core 4\r\n")]
    [InlineData("Failed  Test Speed:  1.00 * 10^10  bits / sec\r\n")]
    public void Beschriebene_Fehlermarken_ergeben_Rechenfehler_auch_ohne_Abschlusszeile(string errorText)
    {
        var full = Text(StressShort);
        var beforeSecondIteration = full[..full.IndexOf("Iteration: 1", StringComparison.Ordinal)];
        Assert.Equal(LogVerdict.ComputeError, Stress.Interpret(beforeSecondIteration + errorText));
        Assert.Equal(LogVerdict.ComputeError, Stress.Interpret(beforeSecondIteration + errorText + "Test Finished.\r\n"));
    }

    [Fact]
    public void Unbekannte_Ergebniszeile_wird_weder_als_bestanden_noch_als_Rechenfehler_gewertet()
    {
        var odd = Text(StressShort).Replace("Running N63: Passed", "Running N63: Skipped", StringComparison.Ordinal);
        Assert.Equal(LogVerdict.Unrecognized, Stress.Interpret(odd));
        var noTests = string.Join("\n", Text(StressShort).Split('\n').Where(l => !l.StartsWith("Running ", StringComparison.Ordinal)));
        Assert.Equal(LogVerdict.Unrecognized, Stress.Interpret(noTests));
    }

    [Fact]
    public void Fehlgeschlagene_Stichprobe_und_Ausnahme_ergeben_bei_der_Berechnung_Rechenfehler()
    {
        var full = Text(PiComplete);
        Assert.Equal(LogVerdict.ComputeError, Pi.Interpret(full.Replace("Spot Check: Good through 100,000,000", "Spot Check: Failed", StringComparison.Ordinal)));
        var cut = full[..full.IndexOf("Large Division", StringComparison.Ordinal)];
        Assert.Equal(LogVerdict.ComputeError, Pi.Interpret(cut + "Exception Encountered: Coefficient is too large.\r\n"));
    }

}
