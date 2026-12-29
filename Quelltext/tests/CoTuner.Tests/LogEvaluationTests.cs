using System.Text;
using CoTuner.Core;

namespace CoTuner.Tests;

/// <summary>
/// Anlass: Eine noch gesperrte Logdatei darf nie zu einer unbehandelten IOException führen.
/// Die Tests arbeiten mit echten Dateien und echten Dateisperren.
/// </summary>
public sealed class LogEvaluationTests : IDisposable
{
    /// <summary>Frei definiertes Testformat. Es ist NICHT das Format von y-cruncher.</summary>
    private sealed class FakeFormat : ITestLogInterpreter
    {
        public LogVerdict Interpret(string content)
        {
            if (!content.StartsWith("BEGIN\n", StringComparison.Ordinal)) return LogVerdict.Unrecognized;
            if (!content.EndsWith("END\n", StringComparison.Ordinal)) return LogVerdict.Incomplete;
            return content.Contains("ERROR", StringComparison.Ordinal) ? LogVerdict.ComputeError : LogVerdict.Passed;
        }
    }

    private const string PassLog = "BEGIN\niteration 1 ok\nEND\n";
    private readonly string _dir = Directory.CreateTempSubdirectory("cotuner-log-").FullName;
    private readonly List<TimeSpan> _sleeps = [];
    private readonly RetryPolicy _policy = new();
    private Action<int>? _onSleep; // Nummer des Sleep-Aufrufs, ab 1

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string PathOf(string name) => Path.Combine(_dir, name);

    private RobustLogReader Reader() => new(_policy, d =>
    {
        _sleeps.Add(d);
        _onSleep?.Invoke(_sleeps.Count);
    });

    private List<TimeSpan> RetryDelays => _sleeps.Where(s => s != _policy.SettleDelay).ToList();

    private static readonly ProcessOutcome CleanExit = new(ProcessEnd.ExitedCleanly, true, 10, 0);

    [Fact]
    public void Vollstaendiges_Protokoll_wird_im_ersten_Versuch_gelesen()
    {
        File.WriteAllText(PathOf("a.log"), PassLog);
        var r = Reader().Read(PathOf("a.log"), new FakeFormat());
        Assert.Equal(new LogReadResult(LogReadStatus.Complete, LogVerdict.Passed, 1), r);
        Assert.Equal(OutcomeKind.Pass, TrialEvaluator.Evaluate(CleanExit, r).Kind);
    }

    [Fact]
    public void Voruebergehend_gesperrte_Datei_wird_mit_wachsender_Wartezeit_erneut_gelesen()
    {
        File.WriteAllText(PathOf("a.log"), PassLog);
        var lockHandle = new FileStream(PathOf("a.log"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        _onSleep = n => { if (n == 3) lockHandle.Dispose(); }; // Sperre fällt vor dem vierten Versuch

        var r = Reader().Read(PathOf("a.log"), new FakeFormat());

        Assert.Equal(LogReadStatus.Complete, r.Status);
        Assert.Equal(4, r.Attempts);
        Assert.Equal([250, 500, 1000], RetryDelays.Select(d => (int)d.TotalMilliseconds));
    }

    [Fact]
    public void Dauerhaft_gesperrte_Datei_ergibt_Werkzeugfehler_statt_Ausnahme()
    {
        File.WriteAllText(PathOf("a.log"), PassLog);
        using var lockHandle = new FileStream(PathOf("a.log"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var r = Reader().Read(PathOf("a.log"), new FakeFormat());
        var o = TrialEvaluator.Evaluate(CleanExit, r);

        Assert.Equal(LogReadStatus.Locked, r.Status);
        Assert.Equal(_policy.MaxAttempts, r.Attempts);
        Assert.Equal([250, 500, 1000, 2000, 4000], RetryDelays.Select(d => (int)d.TotalMilliseconds));
        Assert.Equal(OutcomeKind.ToolError, o.Kind);
        Assert.StartsWith("Dateizugriffsfehler", o.Detail);
    }

    [Fact]
    public void Wartezeit_ist_nach_oben_begrenzt()
    {
        var p = new RetryPolicy { MaxAttempts = 12 };
        Assert.Equal(TimeSpan.FromSeconds(5), p.DelayBefore(12));
        Assert.Equal(TimeSpan.FromMilliseconds(250), p.DelayBefore(2));
    }

    [Fact]
    public void Verzoegert_fertig_geschriebenes_Protokoll_wird_erst_nach_Abschluss_gewertet()
    {
        File.WriteAllText(PathOf("a.log"), "BEGIN\niteration 1 ok\n");
        _onSleep = n => { if (n == 4) File.AppendAllText(PathOf("a.log"), "END\n"); };

        var r = Reader().Read(PathOf("a.log"), new FakeFormat());

        Assert.Equal(LogReadStatus.Complete, r.Status);
        Assert.True(r.Attempts > 1);
    }

    [Fact]
    public void Waehrend_des_Lesens_wachsende_Datei_gilt_als_noch_nicht_fertig()
    {
        // Enthält schon eine Abschlussmarke, wird aber zwischen den beiden Lesevorgängen noch verändert.
        File.WriteAllText(PathOf("a.log"), PassLog);
        _onSleep = n => { if (n == 1) File.WriteAllText(PathOf("a.log"), "BEGIN\niteration 1 ok\nERROR in iteration 2\nEND\n"); };

        var r = Reader().Read(PathOf("a.log"), new FakeFormat());

        Assert.Equal(2, r.Attempts); // erster Versuch: StillChanging
        Assert.Equal(LogVerdict.ComputeError, r.Verdict);
        Assert.Equal(OutcomeKind.ComputeError, TrialEvaluator.Evaluate(CleanExit, r).Kind);
    }

    [Fact]
    public void Unvollstaendiges_Protokoll_ist_weder_bestanden_noch_Rechenfehler()
    {
        File.WriteAllText(PathOf("a.log"), "BEGIN\niteration 1 ok\nERROR half written");
        var r = Reader().Read(PathOf("a.log"), new FakeFormat());
        Assert.Equal(LogReadStatus.Incomplete, r.Status);
        Assert.Equal(OutcomeKind.ToolError, TrialEvaluator.Evaluate(CleanExit, r).Kind);
    }

    [Fact]
    public void Fehlende_Datei_wird_erkannt_und_spaet_erscheinende_Datei_gelesen()
    {
        var r1 = Reader().Read(PathOf("fehlt.log"), new FakeFormat());
        Assert.Equal(LogReadStatus.Missing, r1.Status);
        Assert.Equal(OutcomeKind.ToolError, TrialEvaluator.Evaluate(CleanExit, r1).Kind);
        Assert.Equal(LogReadStatus.Missing, Reader().Read(Path.Combine(_dir, "kein-ordner", "x.log"), new FakeFormat()).Status);

        _sleeps.Clear();
        _onSleep = n => { if (n == 2) File.WriteAllText(PathOf("spaet.log"), PassLog); };
        Assert.Equal(LogReadStatus.Complete, Reader().Read(PathOf("spaet.log"), new FakeFormat()).Status);
    }

    [Theory]
    [InlineData(new byte[] { 0x42, 0x45, 0x47, 0x49, 0x4E, 0x0A, 0xFF, 0xFE, 0x45, 0x4E, 0x44, 0x0A })] // ungültiges UTF-8
    [InlineData(new byte[] { 0x42, 0x45, 0x47, 0x49, 0x4E, 0x0A, 0x00, 0x00, 0x45, 0x4E, 0x44, 0x0A })] // Nullbytes
    [InlineData(new byte[] { 0x78, 0x79, 0x7A, 0x0A })]                                                 // fremdes Format
    [InlineData(new byte[0])]                                                                           // leer
    public void Beschaedigtes_Protokoll_wird_erkannt(byte[] content)
    {
        File.WriteAllBytes(PathOf("a.log"), content);
        var r = Reader().Read(PathOf("a.log"), new FakeFormat());
        Assert.Equal(LogReadStatus.Corrupt, r.Status);
        Assert.Equal(OutcomeKind.ToolError, TrialEvaluator.Evaluate(CleanExit, r).Kind);
    }

    [Fact]
    public void Originalprotokoll_bleibt_unveraendert_erhalten()
    {
        var bytes = Encoding.UTF8.GetBytes("BEGIN\nERROR x\nEND\n");
        File.WriteAllBytes(PathOf("a.log"), bytes);
        var stamp = File.GetLastWriteTimeUtc(PathOf("a.log"));
        Reader().Read(PathOf("a.log"), new FakeFormat());
        Assert.Equal(bytes, File.ReadAllBytes(PathOf("a.log")));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(PathOf("a.log")));
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Fact]
    public void Lesen_sperrt_die_Datei_nicht_fuer_den_Schreiber()
    {
        File.WriteAllText(PathOf("a.log"), "BEGIN\n");
        using var writer = new FileStream(PathOf("a.log"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        _onSleep = n =>
        {
            if (n != 2) return;
            writer.Write("END\n"u8);
            writer.Flush();
        };
        Assert.Equal(LogReadStatus.Complete, Reader().Read(PathOf("a.log"), new FakeFormat()).Status);
    }

    [Fact]
    public void Protokollnamen_sind_je_Test_und_Versuch_eindeutig_und_ueberschreiben_nichts()
    {
        var a = TrialLogNaming.PathFor(_dir, "lauf-20000110", 7, 1);
        var b = TrialLogNaming.PathFor(_dir, "lauf-20000110", 7, 2);
        var c = TrialLogNaming.PathFor(_dir, "lauf-20000110", 8, 1);
        Assert.Equal(3, new[] { a, b, c }.Distinct().Count());
        Assert.EndsWith("lauf-20000110_trial-0007_attempt-01.log", a);
        File.WriteAllText(a, "x");
        Assert.Throws<IOException>(() => TrialLogNaming.PathFor(_dir, "lauf-20000110", 7, 1));
        Assert.Throws<ArgumentException>(() => TrialLogNaming.PathFor(_dir, "../x", 1, 1));
    }

    public static TheoryData<ProcessEnd, bool, LogVerdict?, OutcomeKind> ProcessCases() => new()
    {
        { ProcessEnd.ExitedCleanly, true, LogVerdict.Passed, OutcomeKind.Pass },
        { ProcessEnd.ExitedCleanly, true, LogVerdict.ComputeError, OutcomeKind.ComputeError },
        { ProcessEnd.ExitedAbnormally, true, LogVerdict.ComputeError, OutcomeKind.ComputeError },
        { ProcessEnd.ExitedAbnormally, true, LogVerdict.Passed, OutcomeKind.ToolError },   // Abbruch trotz "ok": nicht eindeutig
        { ProcessEnd.ExitedAbnormally, true, null, OutcomeKind.ToolError },                // unerwarteter Abbruch, Protokoll unvollständig
        { ProcessEnd.ExitedCleanly, false, LogVerdict.Passed, OutcomeKind.ToolError },     // Kindprozess läuft noch
        { ProcessEnd.TimedOutAndTerminated, true, null, OutcomeKind.Hang },
        { ProcessEnd.TerminationFailed, false, LogVerdict.Passed, OutcomeKind.ToolError },
        { ProcessEnd.StartFailed, true, null, OutcomeKind.ToolError },
    };

    [Theory]
    [MemberData(nameof(ProcessCases))]
    public void Prozessende_und_Protokoll_ergeben_nur_bei_eindeutiger_Lage_ein_Stabilitaetsergebnis(
        ProcessEnd end, bool treeGone, LogVerdict? verdict, OutcomeKind expected)
    {
        var log = verdict is null
            ? new LogReadResult(LogReadStatus.Incomplete, LogVerdict.Incomplete, 6)
            : new LogReadResult(LogReadStatus.Complete, verdict, 1);
        Assert.Equal(expected, TrialEvaluator.Evaluate(new ProcessOutcome(end, treeGone, 5, 1), log).Kind);
    }

    [Fact]
    public void Nicht_auswertbares_Protokoll_veraendert_keinen_CO_Wert_und_stoppt_kontrolliert()
    {
        // Durchstich: gesperrtes Protokoll in jedem Einzelkerntest.
        File.WriteAllText(PathOf("a.log"), PassLog);
        using var lockHandle = new FileStream(PathOf("a.log"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var h = new Harness();
        h.Decide = t => t.Kind == TrialKind.PerCore
            ? TrialEvaluator.Evaluate(new ProcessOutcome(ProcessEnd.ExitedCleanly, true, 10, 0), Reader().Read(PathOf("a.log"), new FakeFormat()))
            : Harness.Pass(t);

        var s = h.RunToEnd(Harness.Config());

        Assert.Equal(HaltReason.ToolError, s.HaltReason);
        Assert.All(s.Cores, c => { Assert.Empty(c.Failed); Assert.Equal([0], c.Passed); Assert.Equal(0, c.Current); });
        Assert.Equal([0, 0, 0, 0], h.Offsets);
        Assert.StartsWith("Dateizugriffsfehler", s.HaltDetail);
    }

    [Theory]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(UnauthorizedAccessException))]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(NullReferenceException))]
    public void Unbehandelte_Ausnahme_im_Testadapter_fuehrt_zu_kontrolliertem_Stopp(Type exception)
    {
        var h = new Harness();
        h.Decide = t => t is { Kind: TrialKind.PerCore, Core: 1, Candidate: -10 }
            ? throw (Exception)Activator.CreateInstance(exception, "künstlicher Fehler")!
            : Harness.Pass(t);

        var s = h.RunToEnd(Harness.Config()); // darf nicht werfen

        Assert.Equal(HaltReason.InternalError, s.HaltReason);
        Assert.Contains(exception.Name, s.HaltDetail);
        Assert.Null(s.InFlight);
        Assert.Empty(s.Cores[1].Failed);            // keine CO-Korrektur
        Assert.DoesNotContain(-10, s.Cores[1].Passed); // nicht bestanden
        Assert.Equal(-5, s.Cores[1].Current);       // letzter bestätigter Stand
        Assert.Equal(-5, h.Store.Load()!.Cores[1].Current); // und gesichert
        Assert.Equal([0, 0, 0, 0], h.Offsets);      // Referenz wiederhergestellt
    }
}
