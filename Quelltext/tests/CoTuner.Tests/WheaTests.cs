using CoTuner.Cli;
using CoTuner.Core;
using CoTuner.Preflight;

namespace CoTuner.Tests;

/// <summary>
/// WHEA-Abfrage. Die XML-Beispiele folgen dem allgemeinen Windows-Ereignisschema; ein echtes
/// WHEA-Ereignis liegt als Vorlage nicht vor.
/// </summary>
public sealed class WheaTests : IDisposable
{
    private const string Ns = "xmlns='http://schemas.microsoft.com/win/2004/08/events/event'";

    private static string Event(string provider, int id, string time, string data = "") =>
        $"<Event {Ns}><System><Provider Name='{provider}' Guid='{{c26c4f3c-3f66-4e99-8f8a-39405cfed220}}'/><EventID>{id}</EventID>" +
        $"<Level>3</Level><TimeCreated SystemTime='{time}'/><Channel>System</Channel></System><EventData>{data}</EventData></Event>";

    private sealed class FakeLog(Func<bool, DateTime, CommandResult> answer) : IEventLogQuery
    {
        public List<(bool WheaOnly, DateTime Since)> Calls { get; } = [];
        public CommandResult Query(bool wheaOnly, DateTime sinceUtc, int maxEvents)
        {
            Calls.Add((wheaOnly, sinceUtc));
            return answer(wheaOnly, sinceUtc);
        }
    }

    private static CommandResult Ok(string xml) => new(0, xml, "");
    private static readonly string Other = "<Events>" + Event("Service Control Manager", 7036, "2000-01-10T06:00:00.1234567Z") + "</Events>";

    private readonly string _dir = Directory.CreateTempSubdirectory("cotuner-whea-").FullName;
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void Abfragetext_enthaelt_nur_Zeit_und_festen_Anbieter()
    {
        var t = new DateTime(2000, 1, 10, 6, 38, 9, 500, DateTimeKind.Utc);
        Assert.Equal("*[System[Provider[@Name='Microsoft-Windows-WHEA-Logger'] and TimeCreated[@SystemTime>='2000-01-10T06:38:09.500Z']]]",
            SystemEventLog.BuildQuery(true, t));
        Assert.Equal("*[System[TimeCreated[@SystemTime>='2000-01-10T06:38:09.500Z']]]", SystemEventLog.BuildQuery(false, t));
        Assert.Throws<ArgumentException>(() => SystemEventLog.BuildQuery(true, DateTime.Now));
    }

    [Fact]
    public void Ereignisse_werden_mit_Zeit_Kennung_und_APIC_ID_gelesen()
    {
        var xml = "<Events>" +
                  Event(SystemEventLog.WheaProvider, 19, "2000-01-10T06:39:01.0000000Z", "<Data Name='ErrorSource'>1</Data><Data Name='ApicId'>17</Data>") +
                  Event(SystemEventLog.WheaProvider, 18, "2000-01-10T06:39:02.0000000Z", "<Data Name='ProcessorAPICID'>0x10</Data>") +
                  Event(SystemEventLog.WheaProvider, 1, "2000-01-10T06:39:03.0000000Z") + "</Events>";
        var events = SystemEventLog.Parse(xml);
        Assert.Equal([19, 18, 1], events.Select(e => e.EventId));
        Assert.Equal([17, 16, null], events.Select(e => e.ApicId));
        Assert.Equal(new DateTime(2000, 1, 10, 6, 39, 1, DateTimeKind.Utc), events[0].TimeUtc);
        Assert.Equal(DateTimeKind.Utc, events[0].TimeUtc.Kind);
        Assert.Empty(SystemEventLog.Parse(""));
        Assert.Empty(SystemEventLog.Parse("<Events>\r\n</Events>"));
        Assert.Throws<FormatException>(() => SystemEventLog.Parse("<Events>Fehler</Events>"));
        Assert.Throws<FormatException>(() => SystemEventLog.Parse("<Fehler>Zugriff verweigert</Fehler>"));
        // Ohne gemeinsame Wurzel (falls wevtutil die Wurzel nicht schreibt) ebenfalls lesbar.
        Assert.Equal(2, SystemEventLog.Parse(Event("a", 1, "2000-01-10T06:39:03Z") + "\r\n" + Event("b", 2, "2000-01-10T06:39:04Z")).Count);
    }

    [Fact]
    public void Unlesbare_Ausgabe_wird_nie_als_null_Ereignisse_gewertet()
    {
        Assert.Throws<FormatException>(() => SystemEventLog.Parse("<Events><Event"));
        Assert.Throws<FormatException>(() => SystemEventLog.Parse("Zugriff verweigert."));
        Assert.Throws<FormatException>(() => SystemEventLog.Parse("<Events><Event><System><EventID>x</EventID></System></Event></Events>"));

        Assert.False(new WheaMonitor(new FakeLog((_, _) => new CommandResult(5, "", "Zugriff verweigert"))).WheaSince(DateTime.UtcNow).Readable);
        Assert.False(new WheaMonitor(new FakeLog((_, _) => new CommandResult(null, "", "", TimedOut: true))).WheaSince(DateTime.UtcNow).Readable);
        Assert.False(new WheaMonitor(new FakeLog((_, _) => new CommandResult(null, "", "", StartError: "fehlt"))).WheaSince(DateTime.UtcNow).Readable);
        Assert.False(new WheaMonitor(new FakeLog((_, _) => Ok("kein xml"))).WheaSince(DateTime.UtcNow).Readable);
        // Filter wirkungslos (fremde Anbieter in der WHEA-Abfrage): nicht verwertbar.
        Assert.False(new WheaMonitor(new FakeLog((_, _) => Ok(Other))).WheaSince(DateTime.UtcNow).Readable);
        var none = new WheaMonitor(new FakeLog((_, _) => Ok("<Events></Events>"))).WheaSince(DateTime.UtcNow);
        Assert.True(none.Readable);
        Assert.Empty(none.Events!);
    }

    [Fact]
    public void Abfrage_unter_Linux_meldet_fehlendes_Werkzeug_statt_abzustuerzen()
    {
        if (OperatingSystem.IsWindows()) return;
        var r = new WheaMonitor(new EventLogQueryRunner()).WheaSince(DateTime.UtcNow);
        Assert.False(r.Readable);
        Assert.Equal(3, Program.Main(["whea-check"]));
    }

    // ---- Einbindung in den Probelauf ----

    private static readonly string Minus23 = string.Join(",", Enumerable.Repeat("-23", 16));

    private sealed class Smu : ICommandRunner
    {
        public CommandResult Run(string executable, IReadOnlyList<string> arguments, TimeSpan timeout) =>
            new(0, "Current PBO offsets:\n" + Minus23 + "\n", "");
    }

    private sealed class Launcher(string dir) : IYCruncherLauncher
    {
        public int Calls;
        public YCruncherProcessResult Run(YCruncherInvocation inv)
        {
            Calls++;
            // Nachgebildetes Protokoll (Kern 0).
            File.Copy(Path.Combine(dir, "stress_trial-0002_attempt-01.log"), inv.LogPath);
            return new YCruncherProcessResult(0, false, true, null, 60.7, "", "", []);
        }
        public IReadOnlyList<string> RunningInstances() => [];
    }

    private (bool Ok, string Output, Launcher Launcher) RunCheck(FakeLog log)
    {
        var fixtures = Path.Combine(AppContext.BaseDirectory, "fixtures", "stress-check-nachgebildet");
        var launcher = new Launcher(fixtures);
        var steps = StressCheck.Plan(new StressCheckOptions { SecondsAllCore = 0, Cores = [0, 0] });
        var output = new StringWriter();
        var adapter = new YCruncherStressAdapter(launcher, "x", Path.Combine(_dir, Guid.NewGuid().ToString("N")), "w", sleep: _ => { });
        var ok = new StressCheck(adapter, new Smu(), "cli", whea: new WheaMonitor(log),
            utcNow: () => new DateTime(2000, 1, 10, 6, 40, 0, DateTimeKind.Utc)).Run(steps, output);
        return (ok, output.ToString(), launcher);
    }

    [Fact]
    public void Probelauf_ohne_WHEA_Ereignis_besteht()
    {
        var log = new FakeLog((wheaOnly, _) => Ok(wheaOnly ? "<Events></Events>" : Other));
        var (ok, output, launcher) = RunCheck(log);
        Assert.True(ok, output);
        Assert.Equal(2, launcher.Calls);
        Assert.Contains("0 Ereignisse während des Schritts", output);
        Assert.False(log.Calls[0].WheaOnly); // zuerst die Funktionsprobe
        Assert.Equal(new DateTime(2000, 1, 10, 6, 39, 58, DateTimeKind.Utc), log.Calls[1].Since);
    }

    [Fact]
    public void WHEA_Ereignis_waehrend_eines_Schritts_macht_ihn_zum_Fehler_und_beendet_den_Probelauf()
    {
        var log = new FakeLog((wheaOnly, _) => Ok(wheaOnly
            ? "<Events>" + Event(SystemEventLog.WheaProvider, 19, "2000-01-10T06:40:30Z", "<Data Name='ApicId'>1</Data>") + "</Events>"
            : Other));
        var (ok, output, launcher) = RunCheck(log);
        Assert.False(ok);
        Assert.Equal(1, launcher.Calls);
        Assert.Contains("WHEA-FEHLER", output);
        Assert.Contains("ID 19 um 06:40:30 UTC, APIC-ID 1", output);
    }

    [Fact]
    public void Ohne_lesbares_Ereignisprotokoll_startet_kein_Lasttest_und_nichts_gilt_als_bestanden()
    {
        var (ok, output, launcher) = RunCheck(new FakeLog((_, _) => new CommandResult(5, "", "Zugriff verweigert")));
        Assert.False(ok);
        Assert.Equal(0, launcher.Calls);
        Assert.Contains("Abbruch vor dem Start", output);

        // Protokoll leer (unplausibel): ebenfalls kein Start.
        (ok, _, launcher) = RunCheck(new FakeLog((_, _) => Ok("<Events></Events>")));
        Assert.False(ok);
        Assert.Equal(0, launcher.Calls);

        // Funktionsprobe gelingt, WHEA-Abfrage nach dem Schritt scheitert: nicht bestanden.
        (ok, output, launcher) = RunCheck(new FakeLog((wheaOnly, _) => wheaOnly ? new CommandResult(1, "", "Fehler") : Ok(Other)));
        Assert.False(ok);
        Assert.Equal(1, launcher.Calls);
        Assert.Contains("NICHT AUSWERTBAR", output);
    }

    // ---- Nachgebildete Protokolle eines Probelaufs ----

    [Fact]
    public void Protokolle_eines_Probelaufs_sind_vollstaendig_und_nennen_die_angeforderten_Prozessoren()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "fixtures", "stress-check-nachgebildet");
        var expected = new Dictionary<string, int[]>
        {
            ["0001"] = Enumerable.Range(0, 32).ToArray(), ["0002"] = [0, 1], ["0003"] = [16, 17],
        };
        foreach (var (trial, cpus) in expected)
        {
            var log = File.ReadAllText(Path.Combine(dir, $"stress_trial-{trial}_attempt-01.log"));
            Assert.Equal(LogVerdict.Passed, new YCruncherStressLogInterpreter().Interpret(log));
            Assert.Equal(3, YCruncherStressLogInterpreter.CountPassed(log));
            Assert.Equal(cpus, YCruncherStressConfig.ParseAllocatedCpus(log));
            // Die abgelegte Konfiguration entspricht dem, was der aktuelle Code erzeugt.
            var cfg = File.ReadAllText(Path.Combine(dir, $"stress_trial-{trial}_attempt-01.cfg"));
            Assert.Equal(cfg, YCruncherStressConfig.Render(new StressRequest
            {
                LogicalCpus = cpus, SecondsPerTest = 20, SecondsTotal = 60, TotalMemoryBytes = 512L * 1024 * 1024 * cpus.Length,
            }));
        }
    }

    [Fact]
    public void Topologie_liefert_je_zugeteiltem_Prozessor_eine_APIC_ID_und_stellt_die_Bindung_wieder_her()
    {
        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) || !System.Runtime.Intrinsics.X86.X86Base.IsSupported) return;
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var before = self.ProcessorAffinity;
        // Unter Linux wirkt die Prozessbindung nur auf den Hauptthread; im Testprozess kann sie deshalb
        // wirkungslos bleiben. Dann muss das Ergebnis verworfen werden, statt falsche Werte zu liefern.
        try
        {
            var cpus = CpuTopology.Read();
            Assert.NotEmpty(cpus);
            Assert.Equal(cpus.Count, cpus.Select(c => c.ApicId).Distinct().Count());
            Assert.Equal(cpus.Count, cpus.Select(c => c.Index).Distinct().Count());
        }
        catch (InvalidOperationException ex)
        {
            Assert.Contains("nicht wirksam", ex.Message);
        }
        self.Refresh();
        Assert.Equal(before, self.ProcessorAffinity);
    }
}
