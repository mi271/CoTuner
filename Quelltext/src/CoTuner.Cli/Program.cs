using System.Globalization;
using System.Text.Json;
using CoTuner.Core;
using CoTuner.Preflight;
using CoTuner.Sensors;
using CoTuner.Simulation;
using CoTuner.Zen;

namespace CoTuner.Cli;

public static class Program
{
    public const string Banner =
        "*** DRY-RUN: simulierte CPU, synthetische Ergebnisse. Kein Hardwarezugriff, keine Messwerte. ***";

    public static int Main(string[] args)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        if (!ColorConsole.Enabled) ColorConsole.Install();
        try
        {
            if (args.Length == 0 && StartedAsOwnProgram)
            {
                // Doppelklick auf CoTuner.exe: Menü zeigen und das Fenster am Ende offen halten, damit Meldungen lesbar bleiben.
                int code;
                try { code = MenuCommand([]); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { code = Fail(ex.GetType().Name + ": " + ex.Message); }
                Console.WriteLine();
                Console.Write("CoTuner ist beendet. Fenster schliessen mit der Eingabetaste ...");
                Console.Out.Flush();
                Console.ReadLine();
                return code;
            }
            if (args.Length == 0 || args[0] is "help" or "--help" or "-h") return Help();
            if (args[0] == "menu") return MenuCommand(args.Skip(1).ToArray());
            var opt = ParseOptions(args.Skip(1).ToArray());
            // Vor jedem Lauf, der etwas startet oder schreibt: passt der Rechner? Sonst hier enden, bevor irgendetwas geschieht.
            if (args[0] is "tune" or "burst-check" or "stability-test" or "stress-check" or "write-test" or "zen-write-test"
                && opt.GetValueOrDefault("start") == "ja" && OperatingSystem.IsWindows() && SystemProblems() is { Count: > 0 } problems)
            {
                foreach (var p in problems) Console.Error.WriteLine("Fehler: Voraussetzung nicht erfüllt: " + p);
                Console.Error.WriteLine("Es wurde nichts gestartet und nichts geschrieben. Die Voraussetzungen stehen in der Erklärung (Menüpunkt 1) und in README.md.");
                return 3;
            }
            return args[0] switch
            {
                "dry-run" => RunDry(opt),
                "compare" => Compare(opt),
                "preflight" => Preflight(opt),
                "tools" => Tools(opt),
                "stress-check" => StressCheckCommand(opt),
                "whea-check" => WheaCheck(opt),
                "topology" => Topology(),
                "sensors" => SensorsCommand(opt),
                "write-test" => WriteTestCommand(opt),
                "tune" => TuneCommand(opt),
                "burst-check" => BurstCheckCommand(opt),
                "zen-read" => ZenReadCommand(opt),
                "phase-sim" => PhaseSimCommand(opt),
                "zen-write-test" => ZenWriteTestCommand(opt),
                "stability-test" => StabilityTestCommand(opt),
                "show" => ShowCommand(opt),
                _ => Fail($"Unbekannter Befehl '{args[0]}'."),
            };
        }
        catch (Exception ex) when (ex is TunerStartException or GuardViolationException or ArgumentException or PlatformNotSupportedException or InvalidOperationException
                                       or IOException or JsonException or FormatException)
        {
            return Fail(ex.Message);
        }
    }

    /// <summary>true, wenn das Programm über CoTuner.exe gestartet wurde und nicht über "dotnet cotuner.dll".</summary>
    private static bool StartedAsOwnProgram =>
        Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "").Equals("CoTuner", StringComparison.OrdinalIgnoreCase);

    /// <summary>Liest die Angaben für <see cref="SystemRequirements.Check"/> aus Windows; verändert nichts.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static List<string> SystemProblems()
    {
        bool? admin = null;
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            admin = new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException) { /* unbekannt: keine Aussage */ }
        return SystemRequirements.Check(Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"), Environment.ProcessorCount,
            GC.GetGCMemoryInfo().TotalAvailableMemoryBytes, admin);
    }

    private static int Help()
    {
        Console.WriteLine(LicenseNotice);
        Console.WriteLine("""
            cotuner 0.21.0 (Arbeitstitel) - Dry-Run eines Curve-Optimizer-Auto-Tuners
            CO-Werte schreiben nur zwei Befehle, beide nur mit "--start ja": "write-test" (ein Kern auf -1
            und zurück auf 0) und "tune" (Abstiegssuche über alle Kerne, Werte von -50 bis 0).
            Positive Werte und Werte unter -50 (Wertebereich des Curve Optimizer) schreibt das Programm nicht. Curve Shaper und
            Taktgrenze liest "zen-read --start ja". Geschrieben werden sie von "zen-write-test --start ja" (nur die Werte des
            Schreibtests) und von "tune --start ja" in den Phasen 2 und 3 (Curve Shaper -50 bis 0, in den Taktbereichen Minimum
            und Niedrig bis +15, Taktgrenze 5750 bis 5950 MHz). "stability-test" und "show" schreiben nichts.
            Ohne Parameter bedienen: Doppelklick auf "CoTuner.exe" im Hauptordner (fragt nach Administratorrechten, zeigt das
            Auswahlmenü; entspricht "cotuner menu"). Ersatzweg: "CoTuner starten.cmd" (öffnet PowerShell 7, sonst 5.1). Farben im Fenster sind Zusatz und lassen sich mit der Umgebungsvariable NO_COLOR abschalten.
            Scalar und Leistungsgrenzen fasst das Programm nicht an. "dry-run", "compare" und "phase-sim" sind Simulation.
            Weitere Prozesse starten "preflight" (ryzen-smu-cli,
            lesend), "stress-check --start ja" (y-cruncher als Lasttest) sowie "whea-check" und
            "stress-check" (Windows-eigenes wevtutil.exe). "sensors" und "stress-check" lesen CPU-Sensoren
            über LibreHardwareMonitorLib und den installierten Treiber PawnIO.

            Befehle:
              dry-run  --scenario <datei> [--config <datei>] [--seed <n>] [--strategy <s>] [--out <ordner>]
                       [--start-ccd0 <n> --start-ccd1 <n>]
                       Simuliert einen vollständigen Lauf. Mit --out werden Checkpoint, Ereignisprotokoll,
                       Bericht und CSV geschrieben.
              compare  --scenario <datei> [--config <datei>] [--seeds <n>]
                       Vergleicht die drei Feinsuch-Strategien über n Seeds (Standard 200).

              tools    [--root <hauptordner>]
                       Prüft die mitgelieferten Hilfsprogramme (ryzen-smu-cli, y-cruncher)
                       Datei für Datei gegen tools-manifest.json. Startet nichts.
              preflight [--root <hauptordner>] [--config <datei>] [--scalar <n>] [--start-ccd0 <n> --start-ccd1 <n>]
                       Liest Version, aktive Kerne, PBO Scalar und CO-Werte über die mitgelieferte
                       ryzen-smu-cli und vergleicht sie mit der Konfiguration. Schreibt nichts.
                       Startet nur, wenn der Ordner ryzen-smu-cli dem Manifest entspricht.
                       Erfordert eine Administrator-Sitzung.

              stress-check [--root <hauptordner>] [--seconds <n>] [--core-seconds <n>] [--cores <liste|all|none>]
                       [--memory-mb <n>] [--temp-limit <grad>] [--sensors aus] [--start ja]
                       Probelauf des y-cruncher-Lasttests OHNE Änderung der CO-Werte: erst alle Kerne,
                       dann einzelne Kerne (Standard: 60 s Volllast, danach Kern 0 und Kern 8 je 60 s,
                       512 MiB je Thread). Ohne "--start ja" wird nur der Plan angezeigt.
                       Liest dabei alle 2 s Temperatur, Takt und Leistung und beendet den Lasttest, wenn
                       die Temperatur dreimal in Folge den Grenzwert erreicht (Standard 95 Grad, 70..100).
                       Ohne lesbare Sensoren startet kein Lasttest, ausser mit "--sensors aus".
                       Erfordert eine Administrator-Sitzung (für das Lesen der CO-Werte).

              whea-check [--days <n>]
                       Liest WHEA-Hardwarefehler der letzten n Tage (Standard 30) aus dem Windows-
                       Ereignisprotokoll "System" und prüft vorher, ob das Protokoll überhaupt lesbar ist.
                       Nur lesend, über das Windows-eigene wevtutil.exe.
              sensors  [--samples <n>] [--raw ja]
                       Zeigt die CPU-Sensoren: Gesamtwerte, eine Tabelle je Kern nach CCD und einen Verlauf
                       (Standard 5 Messpunkte im Abstand von 2 s). Mit "--raw ja" zusätzlich alle Rohwerte
                       der Bibliothek. Nur lesend. Erfordert PawnIO und eine Administrator-Sitzung.
              write-test [--root <hauptordner>] [--core <n>] [--start ja]
                       Schreibtest an EINEM Kern (Standard Kern 0): von CO 0 auf -1, zurücklesen, wieder
                       auf 0, zurücklesen. Ohne Last. Einziger Befehl, der einen CO-Wert schreibt, und nur
                       die Werte 0 und -1. Läuft nur, wenn alle Kerne auf 0 stehen. Ohne "--start ja" wird
                       nur der Plan angezeigt.
              zen-read [--start ja]
                       Liest die Taktgrenze und die Werte des Curve Shapers aus der CPU, über die Bibliothek
                       ZenStates-Core und den installierten Treiber PawnIO. NUR LESEND: gesendet werden genau zwei
                       Lesebefehle (0x6E und 0x84), und nur auf einer Granite-Ridge-CPU. Zeigt je Taktbereich die drei
                       Temperaturwerte und die Rohantworten. Ohne "--start ja" nur der Plan.
                       Erfordert PawnIO und eine Administrator-Sitzung.
              zen-write-test [--schritt shaper|takt|beide] [--start ja]
                       Schreibtest OHNE Last für Curve Shaper und Taktgrenze:
                       Schritt "shaper": ein Curve-Shaper-Wert (Taktbereich Mittel, niedrige Temperatur) 0 -> -1 -> 0.
                       Schritt "takt": Taktgrenze 5750 -> 5775 -> 5750 MHz. Standard ist "beide", erst shaper, dann takt.
                       Jeder Schritt liest vorher, schreibt nur aus dem erwarteten Ausgangszustand (Taktgrenze 5750 MHz,
                       Curve Shaper überall 0), liest zurück und stellt immer zurück. Der Schritt "takt" läuft nur, wenn
                       der Curve Shaper nachweislich auf 0 steht. Andere Werte kann der Befehl nicht schreiben.
                       Ohne "--start ja" nur der Plan. Administrator-Sitzung.
              phase-sim [--scenario <datei>] [--seed <n>] [--minutes <n>] [--final-minutes <n>] [--min-gain <MHz>] [--out <ordner>]
                       Simulation der Phasen 2 (Curve Shaper) und 3 (Taktgrenze mit CO-Nachtest) gegen eine
                       nachgebildete CPU. Kein Hardwarezugriff. Ohne --scenario läuft ein eingebautes Beispiel.
              menu [--root <hauptordner>]
                       Auswahlmenü ohne Parameter; dasselbe startet ein Doppelklick auf "CoTuner.exe".
                       Jeder Punkt zeigt zuerst seinen Plan und startet erst nach der Eingabe von "ja".
              stability-test [--root <hauptordner>] [--minutes <n>] [--temp-limit <°C>] [--start ja]
                       Reiner Stabilitätstest für Werte, die im UEFI eingetragen sind. Schreibt NICHTS auf die CPU.
                       Liest CO, Taktgrenze und Curve Shaper, vergleicht sie mit dem letzten vollständigen
                       Suchergebnis (Satz A und Satz B) und prüft dann in Zyklen von 20 min: Volllast, Lastwechsel
                       mit schwerer und leichter Last, Leerlauf mit kurzem Aufwecken. Standard 120 min (20 bis 1440).
                       Nach einem Einfrieren nennt der nächste Start den Zyklus und Testteil, in dem der Test stehen blieb.
              show [--root <hauptordner>] [--start ja]
                       Zeigt die aktiven Werte (CO, Taktgrenze, Curve Shaper) und den Vergleich mit dem letzten Ergebnis. Nur lesend.
              burst-check [--root <hauptordner>] [--seconds <n>] [--core <n>] [--temp-limit <°C>] [--start ja]
                       Probelauf der Lasten OHNE Änderung an der CPU: Kernpaare unter schwerer und unter leichter
                       Last, Teillast (1, 2, 4, 8 Kerne) und Volllast mit direkten Übergängen, erst über alle Kerne
                       (Standard 240 s), dann mit einem Kern im Mittelpunkt (Standard Kern 0, halbe Zeit), dann 60 s
                       Leerlauf mit kurzem Aufwecken. Zeigt je Kern den Takt unter schwerer und unter leichter Last.
                       CO-Werte werden nur gelesen.
              tune [--root <hauptordner>] [--start-ccd0 <n> --start-ccd1 <n>] [--floor <wert>] [--minutes <n>]
                   [--final-minutes <n>] [--step <n>] [--min-gain <MHz>] [--load wechsel|dauer] [--temp-limit <°C>]
                   [--phasen alle|co] [--start ja]
              tune --resume <ordner des laufs|letzter> --start ja
                       Abstiegssuche auf der echten CPU über alle 16 Kerne. Startwert je CCD (Option oder
                       Abfrage), danach sinken alle noch offenen Kerne nach jeder bestandenen Runde um einen
                       Punkt (--step). Es gibt keine gewählte Untergrenze: Ein Kern sinkt, bis er nicht mehr stabil
                       ist oder den Wertebereich des Curve Optimizer (-50) ausschöpft; --floor begrenzt einen Lauf.
                       Ein zuordenbarer Fehler nimmt nur den betroffenen Kern zurück, die anderen sinken
                       weiter; ohne Zuordnung wird der Auslöser durch Halbieren gesucht. Je Runde Standard
                       12 min (halb Volllast, halb Lastwechsel), Endprüfung 60 min (--final-minutes).
                       Je Runde wird je Kern der Takt unter Last auf 2 Kernen gemessen, nur im eingeschwungenen
                       Zustand. Steigt er über drei Runden um weniger als die Messschwelle, sinkt dieser Kern nicht
                       weiter. Die Messschwelle bestimmt der Lauf am Anfang selbst aus der Wiederholstreuung (rund
                       10 min, ohne Schreibzugriff); --min-gain <MHz> legt sie stattdessen fest, 0 = aus.
                       Zuerst Prüfung der Kernzuordnung (rund 30 min). Der Lauf beginnt nur mit CO 0 auf
                       allen Kernen und stellt am Ende alle Kerne auf 0. Ohne "--start ja" nur der Plan.
                       Danach (Standard "--phasen alle") Phase 2: Curve Shaper je Taktbereich schrittweise tiefer,
                       solange der Test besteht und ein Gewinn messbar ist; Phase 3: Taktgrenze in 25-MHz-Schritten
                       höher, übernommen nur bei bestandenem Test und gemessenem Taktgewinn, mit CO-Rücknahme am
                       betroffenen Kern; dann eine Schlussprüfung. Mit "--phasen co" endet der Lauf nach Phase 1.
                       Am Ende stehen CO 0 und die beim Start gelesenen Werte von Taktgrenze und Curve Shaper.
                       Nach einem Einfrieren: PC aus- und einschalten, dann "tune --resume letzter --start ja".
              tune --kurz ja [--minutes <n>] [--floor <wert>] [--load dauer|wechsel] [--start ja]
                       Kurzer Lauf zur Ablaufprüfung: nur Kern 0 und Kern 8, 5er-Schritte bis höchstens -20.
              topology Zeigt je logischem Prozessor die APIC-ID (CPUID). Bindet dazu den eigenen Prozess
                       kurz nacheinander an jeden Prozessor; verändert nichts am System.

            Startwerte: dry-run und preflight fragen beim Start den CO-Startwert je CCD ab (CCD0 = Kerne 0 bis 7,
            CCD1 = Kerne 8 bis 15), wenn weder --start-ccd0/--start-ccd1 noch ein Startwert in der
            Konfiguration angegeben ist. Leere Eingabe = Rückfallwert. Die Werte werden nie geschrieben.

            Strategien: TowardZeroFromFailure (Standard), FromLastPass, Bisect
            """);
        return 0;
    }

    private static int RunDry(Dictionary<string, string> opt)
    {
        var (cfg, scenario) = Load(opt);
        if (StartValues.Resolve(ref cfg, opt, Console.IsInputRedirected ? null : Console.In, Console.Out))
        {
            // Die simulierte CPU startet mit den eingegebenen Werten, so als wären sie im UEFI eingestellt.
            scenario = scenario with { BootOffsetPerCore = cfg.StartVector() };
            Console.WriteLine($"Startwerte: {cfg.DescribeStart()}. Die simulierte CPU startet mit diesen Werten.");
        }
        var seed = ulong.Parse(opt.GetValueOrDefault("seed", "1"), CultureInfo.InvariantCulture);
        ICheckpointStore? store = null;
        string? logPath = null, outDir = opt.GetValueOrDefault("out");
        if (outDir is not null)
        {
            Directory.CreateDirectory(outDir);
            var checkpoint = Path.Combine(outDir, "checkpoint.json");
            logPath = Path.Combine(outDir, "events.jsonl");
            if (File.Exists(checkpoint) || File.Exists(logPath))
                return Fail($"'{outDir}' enthält bereits einen Lauf. Bitte einen leeren Ordner angeben.");
            store = new FileCheckpointStore(checkpoint);
        }

        var result = DryRun.Execute(cfg, scenario, seed, store, logPath);
        var text = Report.Text(cfg, result.State, Banner)
                   + $"\nSzenario:          {scenario.Name}\nSeed:              {seed}"
                   + $"\nKonfigurations-Hash: {cfg.Hash()}\nProtokoll-Hash:      {result.LogHash}\n";
        Console.WriteLine(text);
        if (outDir is not null)
        {
            File.WriteAllText(Path.Combine(outDir, "bericht.txt"), text);
            File.WriteAllText(Path.Combine(outDir, "ergebnis.csv"), Report.Csv(result.State));
            File.WriteAllText(Path.Combine(outDir, "config.json"), JsonSerializer.Serialize(cfg, Json.Options));
            Console.WriteLine($"Dateien geschrieben nach: {Path.GetFullPath(outDir)}");
        }
        return result.State.Phase == Phase.Done ? 0 : 3;
    }

    private static ToolLayout Layout(Dictionary<string, string> opt)
    {
        var layout = opt.TryGetValue("root", out var root)
            ? (File.Exists(Path.Combine(root, ToolLayout.ManifestFileName)) ? new ToolLayout(root) : null)
            : ToolLayout.Find(AppContext.BaseDirectory) ?? ToolLayout.Find(Directory.GetCurrentDirectory());
        return layout ?? throw new ArgumentException(
            $"Hauptordner nicht gefunden: {ToolLayout.ManifestFileName} fehlt. Mit --root angeben.");
    }

    private static int Tools(Dictionary<string, string> opt)
    {
        var layout = Layout(opt);
        var manifest = ToolManifest.Load(layout.ManifestPath);
        Console.WriteLine($"Hauptordner: {layout.Root}");
        var allOk = true;
        foreach (var tool in manifest.Tools)
        {
            var check = ToolManifest.Verify(tool, layout.Root);
            allOk &= check.Ok;
            Console.WriteLine();
            Console.WriteLine($"{tool.Name} {tool.Version}  [{tool.Folder}{Path.DirectorySeparatorChar}]");
            Console.WriteLine($"  Quelle:  {tool.Source}");
            Console.WriteLine($"  Lizenz:  {tool.License}");
            foreach (var removed in tool.Removed) Console.WriteLine($"  Weggelassen: {removed}");
            Console.WriteLine($"  Dateien: {check.FilesExpected} erwartet, {check.Missing.Count} fehlen, {check.Changed.Count} verändert, {check.Unexpected.Count} zusätzlich, {check.Unreadable.Count} nicht lesbar -> {(check.Ok ? "unverändert" : "ABWEICHUNG")}");
            foreach (var (label, list) in new[] { ("fehlt", check.Missing), ("verändert", check.Changed), ("zusätzlich", check.Unexpected), ("nicht lesbar", check.Unreadable) })
            foreach (var f in list.Take(20)) Console.WriteLine($"    {label}: {f}");
            if (check.Unreadable.Count > 0)
                Console.WriteLine("    Hinweis: Nicht lesbare Dateien sind gesperrt oder wurden vom Virenschutz blockiert. Sie werden von CoTuner nicht verwendet, solange sie nicht zu ryzen-smu-cli gehören.");
        }
        return allOk ? 0 : 3;
    }

    private static int Preflight(Dictionary<string, string> opt)
    {
        var layout = Layout(opt);
        var cfg = LoadConfig(opt);
        if (StartValues.Resolve(ref cfg, opt, Console.IsInputRedirected ? null : Console.In, Console.Out))
            Console.WriteLine($"Startwerte: {cfg.DescribeStart()}. Der Preflight vergleicht nur; er schreibt nichts.");
        var scalar = int.Parse(opt.GetValueOrDefault("scalar", "1"), CultureInfo.InvariantCulture);
        var entry = ToolManifest.Load(layout.ManifestPath).Find("ryzen-smu-cli")
                    ?? throw new ArgumentException("Manifest enthält keinen Eintrag für ryzen-smu-cli.");
        var check = ToolManifest.Verify(entry, layout.Root);
        if (!check.Ok)
        {
            Console.Error.WriteLine("Fehler: Ordner ryzen-smu-cli entspricht nicht dem Manifest; die CLI wird nicht gestartet. Details: cotuner tools");
            return 3;
        }
        var report = new SmuPreflight(new ProcessCommandRunner(), layout.RyzenSmuCliExe).Run(cfg, scalar);
        Console.WriteLine(report.Text());
        return report.Ok ? 0 : 3;
    }

    private static int WheaCheck(Dictionary<string, string> opt)
    {
        var days = int.Parse(opt.GetValueOrDefault("days", "30"), CultureInfo.InvariantCulture);
        if (days is < 1 or > 3650) throw new ArgumentException("--days ausserhalb 1..3650.");
        var monitor = new WheaMonitor(new EventLogQueryRunner());
        var since = DateTime.UtcNow.AddDays(-days);
        Console.WriteLine($"WHEA-Prüfung (nur lesend), Zeitraum: letzte {days} Tage.");
        var probe = monitor.AnySince(since);
        if (!probe.Readable)
        {
            Console.WriteLine("Ereignisprotokoll \"System\": NICHT lesbar: " + probe.Error);
            return 3;
        }
        if (probe.Events!.Count == 0)
        {
            Console.WriteLine("Ereignisprotokoll \"System\": lesbar, aber ohne ein einziges Ereignis im Zeitraum. Das ist unplausibel; die Abfrage gilt als nicht bestätigt.");
            return 3;
        }
        var newest = probe.Events[0];
        Console.WriteLine($"Ereignisprotokoll \"System\": lesbar. Neuestes Ereignis: {newest.TimeUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}, Anbieter {newest.Provider}, ID {newest.EventId}.");
        var whea = monitor.WheaSince(since);
        if (!whea.Readable)
        {
            Console.WriteLine("WHEA-Ereignisse: NICHT lesbar: " + whea.Error);
            return 3;
        }
        Console.WriteLine($"WHEA-Ereignisse ({SystemEventLog.WheaProvider}): {whea.Events!.Count}{(whea.Events.Count == WheaMonitor.MaxEvents ? " oder mehr" : "")}");
        foreach (var e in whea.Events.Take(50))
            Console.WriteLine($"  {e.TimeUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}  ID {e.EventId}  APIC-ID {e.ApicId?.ToString(CultureInfo.InvariantCulture) ?? "unbekannt"}");
        return 0;
    }

    /// <summary>Eigene Methode, damit auch Ladefehler der Fremdbibliothek abgefangen werden können.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static ISensorSource CreateLhm() =>
        OperatingSystem.IsWindows() ? new LhmCpuSensors() : throw new SensorUnavailableException("Sensoren werden nur unter Windows unterstützt.");

    private static ISensorSource OpenSensors()
    {
        try
        {
            return CreateLhm();
        }
        catch (SensorUnavailableException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new SensorUnavailableException("Sensorbibliothek nicht ladbar: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static int SensorsCommand(Dictionary<string, string> opt)
    {
        var count = int.Parse(opt.GetValueOrDefault("samples", "5"), CultureInfo.InvariantCulture);
        if (count is < 1 or > 1000) throw new ArgumentException("--samples ausserhalb 1..1000.");
        var showRaw = opt.GetValueOrDefault("raw", "nein") == "ja";
        ISensorSource sensors;
        try
        {
            sensors = OpenSensors();
        }
        catch (SensorUnavailableException ex)
        {
            Console.WriteLine("Sensoren NICHT verfügbar: " + ex.Message);
            return 3;
        }
        using (sensors)
        {
            Console.WriteLine("CPU-Sensoren (nur gelesen): " + sensors.Description);
            var good = 0;
            for (var i = 0; i <= count; i++)
            {
                IReadOnlyList<SensorValue> raw;
                try
                {
                    raw = sensors.Read();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Console.WriteLine($"  Lesefehler: {ex.GetType().Name}: {ex.Message}");
                    Thread.Sleep(2000);
                    continue;
                }
                if (i == 0)
                {
                    // Der erste Aufruf liefert bei Leistung und Takt noch keine Differenzwerte; er dient als Bezug.
                    Thread.Sleep(2000);
                    continue;
                }
                if (i == 1 && showRaw)
                {
                    Console.WriteLine("Rohwerte der Bibliothek (Art; Name; Wert):");
                    foreach (var v in raw) Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {v.Kind}; {v.Name}; {v.Value:F3}"));
                }
                var s = SensorMapping.Map(DateTime.UtcNow, raw);
                if (s.MaxTemperatureC is not null) good++;
                if (i == 1)
                {
                    Console.WriteLine();
                    foreach (var line in SensorView.Table(s, 8)) Console.WriteLine(line);
                    Console.WriteLine();
                    Console.WriteLine("Verlauf:");
                }
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {DateTime.Now:HH:mm:ss}  {SensorView.Line(s)}"));
                if (i < count) Thread.Sleep(2000);
            }
            Console.WriteLine(good == count
                ? "Ergebnis: Sensoren lesbar, jeder Messpunkt mit plausibler Temperatur."
                : $"Ergebnis: NICHT in Ordnung, nur {good} von {count} Messpunkten mit plausibler Temperatur.");
            return good == count ? 0 : 3;
        }
    }

    private static int ZenReadCommand(Dictionary<string, string> opt)
    {
        Console.WriteLine("Auslesen von Taktgrenze und Curve Shaper (nur lesend)");
        Console.WriteLine("  Weg: ZenStates-Core, Klasse RyzenSmu, PawnIO-Modul RyzenSMU (dasselbe Modul nutzt die Sensorabfrage).");
        Console.WriteLine("  Gesendet werden genau zwei Befehle: 0x6E (Taktgrenze lesen) und 0x84 (Curve Shaper lesen).");
        Console.WriteLine("  Davor liest das Modul CPU-Generation, SMU-Version und die Lage der Messwerttabelle.");
        Console.WriteLine("  Es wird nichts geschrieben. Auf einer anderen CPU-Generation als Granite Ridge wird nichts gesendet.");
        if (opt.GetValueOrDefault("start", "nein") != "ja")
        {
            Console.WriteLine("Nichts gestartet. Zum Ausführen denselben Befehl mit \"--start ja\" wiederholen.");
            return 0;
        }
        ZenReadout readout;
        try
        {
            readout = new ZenStatesReader().Read();
        }
        catch (ZenUnavailableException ex)
        {
            Console.WriteLine("Auslesen NICHT möglich: " + ex.Message);
            return 3;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Die Bibliothek lief auf diesem System noch nie. Jeder Fehler wird vollständig gezeigt statt das Programm abstürzen zu lassen.
            Console.WriteLine("Auslesen FEHLGESCHLAGEN (Fehler in oder unter der Bibliothek ZenStates-Core):");
            Console.WriteLine(ex.ToString());
            return 3;
        }
        Console.WriteLine();
        foreach (var line in readout.Describe()) Console.WriteLine(line);
        Console.WriteLine();
        return readout.BoostLimitMHz is null || readout.CurveShaperStatus != 0 ? 4 : 0;
    }

    private static int ZenWriteTestCommand(Dictionary<string, string> opt)
    {
        var which = opt.GetValueOrDefault("schritt", "beide");
        if (which is not ("shaper" or "takt" or "beide")) throw new ArgumentException("--schritt erwartet shaper, takt oder beide.");
        Console.WriteLine("Schreibtest für Curve Shaper und Taktgrenze, OHNE Last. Dieser Befehl schreibt auf die CPU.");
        Console.WriteLine("Plan:");
        if (which != "takt")
        {
            Console.WriteLine("  Schritt shaper: lesen; Curve Shaper, Taktbereich Mittel, niedrige Temperatur von 0 auf -1 setzen (Befehl 0xA6);");
            Console.WriteLine("                  zurücklesen; wieder auf 0 setzen; zurücklesen.");
        }
        if (which != "shaper")
        {
            Console.WriteLine("  Schritt takt:   lesen; Taktgrenze von 5750 auf 5775 MHz setzen (Befehl 0x70); zurücklesen;");
            Console.WriteLine("                  wieder auf 5750 MHz setzen; zurücklesen. Läuft nur, wenn der Curve Shaper überall auf 0 steht.");
        }
        Console.WriteLine("Geschrieben wird nur, wenn vorher die Taktgrenze auf 5750 MHz und der Curve Shaper überall auf 0 steht.");
        Console.WriteLine("Andere Werte als die genannten lehnt das Programm ab. Kein Lasttest, keine Sensorabfrage.");
        Console.WriteLine("Vorher: offene Arbeit speichern.");
        Console.WriteLine("Nicht belegt auf dieser CPU: ob die Schreibbefehle angenommen werden und wie sie wirken. Die Befehle und ihr");
        Console.WriteLine("Aufbau stammen aus dem Quelltext von ZenStates-Core; RyzenPboStudio schreibt den Curve Shaper auf demselben Weg.");
        Console.WriteLine("Falls der PC hängt: ausschalten (nicht nur neu starten), einschalten, dann \"zen-read --start ja\" ausführen");
        Console.WriteLine("und die Ausgabe melden. Dass die Werte beim Ausschalten verfallen, ist bei CO beobachtet, hier nur vermutet.");
        if (opt.GetValueOrDefault("start") != "ja")
        {
            Console.WriteLine();
            Console.WriteLine("Nichts gestartet und nichts geschrieben. Zum Ausführen denselben Befehl mit \"--start ja\" wiederholen.");
            return 0;
        }
        Console.WriteLine();
        // Jede Zeile geht sofort auch auf den Datenträger: Nach einem Hänger zeigt die Datei, wie weit der Test kam.
        var dir = Path.Combine(Layout(opt).Root, "runs");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "zen-write-test-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".txt");
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        void Emit(string line)
        {
            Console.WriteLine(line);
            file.Write(System.Text.Encoding.UTF8.GetBytes(line + Environment.NewLine));
            file.Flush(flushToDisk: true);
        }
        Emit("Protokoll: " + path);
        var results = new List<ZenWriteStepResult>();
        try
        {
            using var port = new ZenStatesTestPort();
            var test = new ZenWriteTest(port, Emit);
            if (which != "takt") results.Add(test.RunShaper());
            if (which != "shaper")
            {
                if (results.Count > 0 && results[0].Attempted && !results[0].Restored)
                    Emit("Schritt takt wird NICHT ausgeführt: Der Curve Shaper ist nicht nachweislich zurückgestellt.");
                else
                {
                    Emit("");
                    results.Add(test.RunBoost());
                }
            }
        }
        catch (ZenUnavailableException ex)
        {
            Emit("Schreibtest NICHT möglich: " + ex.Message);
            return 3;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Emit("Schreibtest ABGEBROCHEN durch einen Fehler in oder unter der Bibliothek ZenStates-Core:");
            Emit(ex.ToString());
            Emit("Der Zustand der CPU ist damit unklar. Bitte \"zen-read --start ja\" ausführen und beide Ausgaben melden.");
            return 4;
        }
        Emit("");
        foreach (var r in results) Emit($"Gesamtergebnis {(r.Step == ZenWriteStep.Shaper ? "shaper" : "takt")}: {r.Summary}");
        if (results.Any(r => r.Attempted && !r.Restored))
        {
            Emit("ACHTUNG: Ein Wert ist nicht nachweislich zurückgestellt. Keinen Lasttest und keinen weiteren Schreibtest starten.");
            Emit("PC herunterfahren und ausschalten, wieder einschalten, \"zen-read --start ja\" ausführen und die Ausgabe melden.");
            return 5;
        }
        Emit("Bitte die vollständige Ausgabe zurückmelden.");
        return results.Count > 0 && results.All(r => r.Passed) ? 0 : 3;
    }

    private static int PhaseSimCommand(Dictionary<string, string> opt)
    {
        var scenario = opt.TryGetValue("scenario", out var file) ? Scenario.Load(file) : PlatformDryRun.Example();
        var errors = scenario.Validate();
        if (errors.Count > 0) throw new ArgumentException("Ungültiges Szenario: " + string.Join(" ", errors));
        var seed = ulong.Parse(opt.GetValueOrDefault("seed", "1"), CultureInfo.InvariantCulture);
        var cfg = new PlatformConfig
        {
            // Ausgangspunkt: das Ergebnis, das Phase 1 im Idealfall liefert (Grenze je Kern im Kombinationstest).
            StartCo = Enumerable.Range(0, scenario.CoreCount).Select(scenario.EffectiveComboThreshold).ToArray(),
            Minutes = double.Parse(opt.GetValueOrDefault("minutes", "10"), CultureInfo.InvariantCulture),
            FinalMinutes = double.Parse(opt.GetValueOrDefault("final-minutes", "60"), CultureInfo.InvariantCulture),
            MinGainMHz = double.Parse(opt.GetValueOrDefault("min-gain", "5"), CultureInfo.InvariantCulture),
        };
        string? logPath = null;
        if (opt.TryGetValue("out", out var dir))
        {
            Directory.CreateDirectory(dir);
            logPath = Path.Combine(dir, "ereignisse.jsonl");
        }
        Console.WriteLine($"SIMULATION, kein Hardwarezugriff. Szenario: {scenario.Name}. {scenario.Description}");
        var result = PlatformDryRun.Execute(cfg, scenario, seed, logPath: logPath);
        var report = PlatformReport.Render(result.State, cfg, ZenReadout.Tiers);
        Console.WriteLine(report);
        Console.WriteLine($"Simulierte Neustarts: {result.World.Reboots}. Am Ende aktiv: CO [{string.Join(" ", result.World.ReadOffsets())}], " +
                          $"Taktgrenze {result.World.Read().BoostLimitMHz} MHz, Curve Shaper [{string.Join(" ", result.World.Read().Shaper)}].");
        if (dir is not null) File.WriteAllText(Path.Combine(dir, "bericht.txt"), report);
        return result.State.Phase == PlatformPhase.Done ? 0 : 1;
    }

    private static int Topology()
    {
        IReadOnlyList<LogicalCpu> cpus;
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) cpus = CpuTopology.Read();
        else throw new PlatformNotSupportedException("Prozessbindung wird auf dieser Plattform nicht unterstützt.");
        Console.WriteLine("Logischer Prozessor -> APIC-ID -> Kennung des physischen Kerns laut CPUID (nur gelesen)");
        foreach (var c in cpus) Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {c.Index,3}  {c.ApicId,4}  {c.CoreId,4}"));
        var pairs = cpus.GroupBy(c => c.CoreId).ToList();
        var regular = cpus.Count % 2 == 0 && pairs.All(g => g.Count() == 2 && g.Min(c => c.Index) % 2 == 0 && g.Max(c => c.Index) == g.Min(c => c.Index) + 1);
        Console.WriteLine($"{cpus.Count} logische Prozessoren, {pairs.Count} physische Kerne.");
        Console.WriteLine(regular
            ? "Die logischen Prozessoren 2k und 2k+1 teilen sich jeweils einen Kern."
            : "ACHTUNG: Die Annahme \"Kern k = logische Prozessoren 2k und 2k+1\" trifft hier NICHT zu.");
        return 0;
    }

    private static int WriteTestCommand(Dictionary<string, string> opt)
    {
        var layout = Layout(opt);
        var core = int.Parse(opt.GetValueOrDefault("core", "0"), CultureInfo.InvariantCulture);
        if (core is < 0 or > SmuSingleCoreWriter.MaxCore) throw new ArgumentException("--core ausserhalb 0..15.");
        Console.WriteLine("Schreibtest an einem Kern. Dies ist der einzige Befehl, der einen CO-Wert schreibt.");
        Console.WriteLine($"Hauptordner: {layout.Root}");
        Console.WriteLine("Plan:");
        Console.WriteLine("  1. Version und CO-Werte lesen. Nur wenn alle 16 Kerne auf 0 stehen, geht es weiter.");
        Console.WriteLine($"  2. Kern {core} auf -1 setzen (ryzen-smu-cli --offset {core}:-1).");
        Console.WriteLine($"  3. Zurücklesen: genau Kern {core} muss auf -1 stehen, alle anderen auf 0.");
        Console.WriteLine($"  4. Kern {core} auf 0 zurückstellen (ryzen-smu-cli --offset {core}:0).");
        Console.WriteLine("  5. Zurücklesen: alle Kerne müssen wieder auf 0 stehen.");
        Console.WriteLine("Kein Lasttest, keine Sensorabfrage.");
        Console.WriteLine("Falls der PC dabei hängt: ausschalten und neu starten; mit UEFI-Standard ist danach wieder CO 0 aktiv.");
        if (opt.GetValueOrDefault("start") != "ja")
        {
            Console.WriteLine();
            Console.WriteLine("Nichts gestartet und nichts geschrieben. Zum Ausführen denselben Befehl mit \"--start ja\" wiederholen.");
            return 0;
        }
        var entry = ToolManifest.Load(layout.ManifestPath).Find("ryzen-smu-cli")
                    ?? throw new ArgumentException("Manifest enthält keinen Eintrag für ryzen-smu-cli.");
        if (!ToolManifest.Verify(entry, layout.Root).Ok)
        {
            Console.Error.WriteLine("Fehler: Ordner ryzen-smu-cli entspricht nicht dem Manifest; es wird nichts gestartet. Details: cotuner tools");
            return 3;
        }
        Console.WriteLine();
        using var report = new StringWriter();
        var tee = new TeeWriter(Console.Out, report);
        var ok = new SmuWriteTest(new ProcessCommandRunner(), new SmuSingleCoreWriter(), layout.RyzenSmuCliExe).Run(core, tee);
        tee.WriteLine();
        tee.WriteLine(ok ? "Gesamtergebnis: Schreibtest bestanden." : "Gesamtergebnis: Schreibtest NICHT bestanden. Bitte die vollständige Ausgabe weitergeben.");
        try
        {
            var dir = Path.Combine(layout.Root, "runs");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "write-test-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".txt"), report.ToString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Hinweis: Bericht konnte nicht gespeichert werden: " + ex.Message);
        }
        return ok ? 0 : 3;
    }

    private static int TuneCommand(Dictionary<string, string> opt)
    {
        var layout = Layout(opt);
        var inv = CultureInfo.InvariantCulture;
        var resumeDir = opt.GetValueOrDefault("resume");
        SearchPlan? plan = null;
        var shortRun = opt.GetValueOrDefault("kurz") == "ja";
        Console.WriteLine((shortRun ? "Kurzer Suchlauf" : "Abstiegssuche über alle Kerne") + " auf der ECHTEN CPU. Dieser Befehl schreibt CO-Werte" +
                          (shortRun || opt.GetValueOrDefault("phasen", "alle") == "co" ? "." : ", danach Curve Shaper und Taktgrenze."));
        Console.WriteLine($"Hauptordner: {layout.Root}");
        if (resumeDir == "letzter")
        {
            var runs = Path.Combine(layout.Root, "runs");
            resumeDir = (Directory.Exists(runs) ? Directory.GetDirectories(runs, "tune-*") : [])
                .Where(d => File.Exists(Path.Combine(d, "lauf.json"))).OrderBy(d => d, StringComparer.Ordinal).LastOrDefault()
                ?? throw new ArgumentException("Unter runs liegt kein begonnener Lauf.");
        }
        if (resumeDir is null)
        {
            LoadStyle Style(string fallback) => opt.GetValueOrDefault("load", fallback) switch
            {
                "dauer" => LoadStyle.Steady,
                "wechsel" => LoadStyle.Mixed,
                _ => throw new ArgumentException("--load erwartet \"dauer\" oder \"wechsel\"."),
            };
            var limit0 = double.Parse(opt.GetValueOrDefault("temp-limit", "95"), inv);
            if (shortRun)
            {
                plan = new SearchPlan
                {
                    Minutes = double.Parse(opt.GetValueOrDefault("minutes", "5"), inv),
                    Floor = int.Parse(opt.GetValueOrDefault("floor", "-20"), inv),
                    TemperatureLimitC = limit0, LoadStyle = Style("dauer"),
                };
                if (plan.MappingProbeOffset < plan.Floor) plan = plan with { MappingProbeOffset = plan.Floor };
            }
            else
            {
                var floor = int.Parse(opt.GetValueOrDefault("floor", SmuSingleCoreWriter.HardFloor.ToString(inv)), inv);
                if (floor is < SmuSingleCoreWriter.HardFloor or > -5)
                    throw new ArgumentException($"--floor muss zwischen {SmuSingleCoreWriter.HardFloor} und -5 liegen.");
                var input = Console.IsInputRedirected ? null : Console.In;
                plan = SearchPlan.ForDescent(StartFor(0, floor, opt, input), StartFor(1, floor, opt, input), floor) with
                {
                    Minutes = double.Parse(opt.GetValueOrDefault("minutes", "12"), inv),
                    FinalMinutes = double.Parse(opt.GetValueOrDefault("final-minutes", "60"), inv),
                    Step = int.Parse(opt.GetValueOrDefault("step", "1"), inv),
                    // Ohne Angabe bestimmt der Lauf die Messstreuung selbst und leitet die Schwellen daraus ab.
                    MinGainMHz = double.Parse(opt.GetValueOrDefault("min-gain", "5"), inv),
                    MeasureScatter = !opt.ContainsKey("min-gain"),
                    TemperatureLimitC = limit0, LoadStyle = Style("wechsel"),
                    PlatformPhases = opt.GetValueOrDefault("phasen", "alle") switch
                    {
                        "alle" => true,
                        "co" => false,
                        _ => throw new ArgumentException("--phasen erwartet \"alle\" oder \"co\"."),
                    },
                };
            }
            var errors = plan.Validate();
            if (errors.Count > 0) throw new ArgumentException(string.Join(" ", errors));
            Console.WriteLine("Plan:");
            Console.Write(plan.Describe());
        }
        else Console.WriteLine($"Fortsetzen des Laufs in: {Path.GetFullPath(resumeDir)}");
        Console.WriteLine("Offene Arbeit vorher speichern.");
        Console.WriteLine("Ein Einfrieren oder Absturz ist möglich. Dann: PC ausschalten, einschalten (danach ist CO 0 aktiv) und");
        Console.WriteLine("den Lauf mit \"tune --resume letzter --start ja\" fortsetzen. Beim Fortsetzen liest das Programm zuerst CO,");
        Console.WriteLine("Taktgrenze und Curve Shaper und setzt nur fort, wenn jeder Wert der Ausgangswert oder ein Wert dieses Laufs ist.");
        Console.WriteLine("Abbrechen mit Strg+C: Der laufende Test wird beendet, alle Kerne werden auf 0 gestellt, Taktgrenze und");
        Console.WriteLine("Curve Shaper auf die beim Start gelesenen Werte.");
        if (opt.GetValueOrDefault("start") != "ja")
        {
            Console.WriteLine();
            Console.WriteLine("Nichts gestartet und nichts geschrieben. Zum Ausführen denselben Befehl mit \"--start ja\" wiederholen.");
            return 0;
        }

        var manifest = ToolManifest.Load(layout.ManifestPath);
        foreach (var name in new[] { "ryzen-smu-cli", "y-cruncher" })
        {
            var entry = manifest.Find(name) ?? throw new ArgumentException($"Manifest enthält keinen Eintrag für {name}.");
            if (!ToolManifest.Verify(entry, layout.Root).Ok)
            {
                Console.Error.WriteLine($"Fehler: Ordner {name} entspricht nicht dem Manifest; es wird nichts gestartet. Details: cotuner tools");
                return 3;
            }
        }
        var reader = new ProcessCommandRunner();
        var version = reader.Run(layout.RyzenSmuCliExe, ["--version"], TimeSpan.FromSeconds(30));
        if (version.ExitCode != 0 || version.StdOut.Trim() != RyzenSmuCliContract.VerifiedVersion)
        {
            Console.Error.WriteLine("Fehler: Die CLI meldet nicht die geprüfte Version " + RyzenSmuCliContract.VerifiedVersion + "; es wird nichts geschrieben.");
            return 3;
        }
        ISensorSource sensors;
        try
        {
            sensors = OpenSensors();
        }
        catch (SensorUnavailableException ex)
        {
            Console.Error.WriteLine("Fehler: Sensoren nicht verfügbar: " + ex.Message + " Der Suchlauf startet nicht ohne Temperaturüberwachung.");
            return 3;
        }
        using var sensorScope = sensors;

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", inv);
        var runDir = resumeDir is null ? Path.Combine(layout.Root, "runs", "tune-" + stamp) : Path.GetFullPath(resumeDir);
        Console.WriteLine($"Ablage:      {runDir}");
        Console.WriteLine();
        string? cancel = null;
        ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; cancel = "Abbruch durch Benutzer (Strg+C)"; };
        Console.CancelKeyPress += onCancel;
        using var report = new StringWriter();
        var tee = new TeeWriter(Console.Out, report);
        var whea = new WheaMonitor(new EventLogQueryRunner());
        var limit = plan?.TemperatureLimitC;
        bool ok;
        try
        {
            var smu = new CliSmuPort(reader, new SmuSingleCoreWriter(), layout.RyzenSmuCliExe);
            var run = new SearchRun(runDir, smu, () => new MonitoredLoad(
                    new YCruncherStressAdapter(new YCruncherLauncher(layout.YCruncherDir), layout.YCruncherZen5Binary, runDir, "tune-" + stamp, lightBinaryPath: layout.YCruncherLightBinary),
                    whea, sensors, limit ?? ReadPlan(runDir).TemperatureLimitC, runDir, tee, externalAbort: () => cancel),
                whea, sensors, tee, Version, platform: OperatingSystem.IsWindows() ? new ZenPlatformPort() : null);
            ok = run.Execute(plan);
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
        tee.WriteLine();
        tee.WriteLine(ok ? "Gesamtergebnis: Suchlauf vollständig durchgelaufen." : "Gesamtergebnis: Suchlauf NICHT regulär beendet. Nach einem Einfrieren oder Abbruch: \"tune --resume letzter --start ja\".");
        try
        {
            Directory.CreateDirectory(runDir);
            File.AppendAllText(Path.Combine(runDir, "bericht-" + stamp + ".txt"), report.ToString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Hinweis: Bericht konnte nicht gespeichert werden: " + ex.Message);
        }
        return ok ? 0 : 3;
    }

    /// <summary>Startwert eines CCD aus der Option, sonst per Abfrage. Hier wird nichts geschrieben.</summary>
    private static int StartFor(int ccd, int floor, Dictionary<string, string> opt, TextReader? input)
    {
        var inv = CultureInfo.InvariantCulture;
        static int? Parse(string text, int floor) =>
            int.TryParse(text.Trim().Replace('\u2212', '-'), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v) && v >= floor && v <= 0 ? v : null;
        if (opt.TryGetValue($"start-ccd{ccd}", out var given))
            return Parse(given, floor) ?? throw new ArgumentException($"--start-ccd{ccd}: ganze Zahl zwischen {floor} und 0 erwartet.");
        if (input is null) throw new ArgumentException("Bitte --start-ccd0 und --start-ccd1 angeben (Startwert je CCD).");
        for (var attempt = 1; attempt <= StartValues.MaxAttempts; attempt++)
        {
            Console.Write(string.Create(inv, $"Startwert für CCD{ccd} (Kerne {ccd * 8} bis {ccd * 8 + 7}), ganze Zahl zwischen {floor} und 0: "));
            var line = input.ReadLine() ?? throw new ArgumentException("Eingabe beendet, bevor alle Startwerte angegeben waren.");
            if (Parse(line, floor) is { } v) return v;
            Console.WriteLine("  Ungültig.");
        }
        throw new ArgumentException($"Kein gültiger Startwert für CCD{ccd}.");
    }

    private static int BurstCheckCommand(Dictionary<string, string> opt)
    {
        var layout = Layout(opt);
        var inv = CultureInfo.InvariantCulture;
        var seconds = int.Parse(opt.GetValueOrDefault("seconds", "240"), inv);
        var core = int.Parse(opt.GetValueOrDefault("core", "0"), inv);
        var limit = double.Parse(opt.GetValueOrDefault("temp-limit", "95"), inv);
        if (seconds is < 30 or > 1800) throw new ArgumentException("--seconds ausserhalb 30..1800.");
        if (core is < 0 or > 15) throw new ArgumentException("--core ausserhalb 0..15.");
        if (limit is < 70 or > 100) throw new ArgumentException("--temp-limit ausserhalb 70..100.");
        var all = LoadChangeProfile.StagesForAllCores(seconds);
        var single = LoadChangeProfile.StagesForCore(core, Math.Max(30, seconds / 2));
        Console.WriteLine("Probelauf der mehrstufigen Lastwechsel OHNE Änderung an der CPU. Es werden keine CO-Werte geschrieben.");
        Console.WriteLine($"Hauptordner: {layout.Root}");
        Console.WriteLine("Plan (Zahl der belasteten Kerne im Zeitverlauf; 0 bedeutet Leerlauf zwischen den Folgen):");
        Console.WriteLine($"  1. Alle Kerne: {all.Count} Stufenfolgen, zusammen rund {LoadChangeProfile.NominalSeconds(all)} s (je Art eine Zeile):");
        foreach (var st in all.GroupBy(s => s.Label).Select(g => g.First())) Console.WriteLine($"       {st.Label}: {st.Levels()} Kerne, {st.Seconds} s, dann {st.PauseSeconds} s Pause");
        Console.WriteLine($"  2. Kern {core} im Mittelpunkt: {single.Count} Stufenfolgen, zusammen rund {LoadChangeProfile.NominalSeconds(single)} s:");
        foreach (var st in single.Take(5)) Console.WriteLine($"       {st.Label}: {st.Levels()} Kerne, {st.Seconds} s, dann {st.PauseSeconds} s Pause");
        Console.WriteLine("  3. Leerlauf mit kurzem Aufwecken eines Kerns alle 15 s, 60 s.");
        Console.WriteLine("Jede Lastschicht ist ein eigener y-cruncher-Lauf auf festen Kernen; mehrere laufen gleichzeitig.");
        Console.WriteLine("Schwere Last: Zen-5-Binary auf beiden Threads des Kerns. Leichte Last: Binary ohne AVX, skalarer Test, ein Thread je Kern.");
        if (opt.GetValueOrDefault("start") != "ja")
        {
            Console.WriteLine();
            Console.WriteLine("Nichts gestartet. Zum Ausführen denselben Befehl mit \"--start ja\" wiederholen.");
            return 0;
        }
        var manifest = ToolManifest.Load(layout.ManifestPath);
        foreach (var name in new[] { "ryzen-smu-cli", "y-cruncher" })
        {
            var entry = manifest.Find(name) ?? throw new ArgumentException($"Manifest enthält keinen Eintrag für {name}.");
            if (!ToolManifest.Verify(entry, layout.Root).Ok)
            {
                Console.Error.WriteLine($"Fehler: Ordner {name} entspricht nicht dem Manifest; es wird nichts gestartet. Details: cotuner tools");
                return 3;
            }
        }
        ISensorSource sensors;
        try
        {
            sensors = OpenSensors();
        }
        catch (SensorUnavailableException ex)
        {
            Console.Error.WriteLine("Fehler: Sensoren nicht verfügbar: " + ex.Message);
            return 3;
        }
        using var sensorScope = sensors;
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", inv);
        var runDir = Path.Combine(layout.Root, "runs", "burst-check-" + stamp);
        Console.WriteLine($"Ablage:      {runDir}");
        Console.WriteLine();
        string? cancel = null;
        ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; cancel = "Abbruch durch Benutzer (Strg+C)"; };
        Console.CancelKeyPress += onCancel;
        using var report = new StringWriter();
        var tee = new TeeWriter(Console.Out, report);
        var ok = false;
        try
        {
            var reader = new ProcessCommandRunner();
            string Offsets()
            {
                var r = reader.Run(layout.RyzenSmuCliExe, ["--get-offsets-terse"], TimeSpan.FromSeconds(30));
                return r.ExitCode == 0 ? string.Join(",", RyzenSmuCliContract.ParseOffsetsTerse(r.StdOut, 16)) : "nicht lesbar";
            }
            var before = Offsets();
            tee.WriteLine("CO-Werte vor dem Test (nur gelesen):  " + before);
            var whea = new WheaMonitor(new EventLogQueryRunner());
            if (!whea.AnySince(DateTime.UtcNow.AddDays(-30)).Readable) tee.WriteLine("Abbruch: Ereignisprotokoll nicht lesbar.");
            else if (before == "nicht lesbar") tee.WriteLine("Abbruch: CO-Werte nicht lesbar.");
            else
            {
                var load = new MonitoredLoad(new YCruncherStressAdapter(new YCruncherLauncher(layout.YCruncherDir), layout.YCruncherZen5Binary, runDir, "burst-" + stamp, lightBinaryPath: layout.YCruncherLightBinary),
                    whea, sensors, limit, runDir, tee, liveEverySamples: 5, externalAbort: () => cancel);
                tee.WriteLine();
                tee.WriteLine($"Schritt 1 von 3: Lastwechsel über alle Kerne, {all.Count} Stufenfolgen ...");
                var first = load.RunStages(1, all);
                var second = first;
                if (first.Observation.IsPass)
                {
                    string Row(double?[] v) => string.Join(" ", v.Select(x => x is { } m ? m.ToString("F0", inv).PadLeft(5) : "    -"));
                    tee.WriteLine("  Takt je Kern 0 bis 15 in MHz in den Fenstern der Kernpaare. Gewertet sind nur Messpunkte im eingeschwungenen");
                    tee.WriteLine("  Zustand, umgerechnet auf die arbeitenden Threads (die Tabelle oben mittelt über beide Threads und die ganze Zeit):");
                    tee.WriteLine("    schwere Last: " + Row(LightLoadClock.PerCore(first.Samples, 16, windows: first.Windows)));
                    tee.WriteLine("    leichte Last: " + Row(LightLoadClock.PerCore(first.Samples, 16, windows: first.Windows, light: true)));
                    tee.WriteLine("  \"-\" bedeutet: zu wenige gültige Messpunkte. Die Wiederholstreuung bestimmt der Suchlauf am Anfang selbst.");
                    tee.WriteLine("  Zum Vergleich: Die Taktgrenze zeigt \"zen-read --start ja\" (zuletzt 5750 MHz).");
                    tee.WriteLine();
                    tee.WriteLine($"Schritt 2 von 3: Lastwechsel mit Kern {core} im Mittelpunkt, {single.Count} Stufenfolgen ...");
                    second = load.RunStages(2, single);
                }
                if (second.Observation.IsPass)
                {
                    tee.WriteLine();
                    tee.WriteLine("Schritt 3 von 3: Leerlauf mit kurzem Aufwecken, 60 s ...");
                    second = load.RunStages(3, LoadChangeProfile.IdleStages(60), suffix: "-leerlauf");
                }
                var after = Offsets();
                tee.WriteLine();
                tee.WriteLine("CO-Werte nach dem Test (nur gelesen): " + after);
                ok = first.Observation.IsPass && second.Observation.IsPass && before == after;
            }
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
        tee.WriteLine();
        tee.WriteLine(ok ? "Gesamtergebnis: Lastwechsel funktionieren, alle Stufenfolgen bestanden." : "Gesamtergebnis: NICHT in Ordnung. Bitte Ausgabe und Ordner der Ablage weitergeben.");
        try
        {
            Directory.CreateDirectory(runDir);
            File.WriteAllText(Path.Combine(runDir, "bericht.txt"), report.ToString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Hinweis: Bericht konnte nicht gespeichert werden: " + ex.Message);
        }
        return ok ? 0 : 3;
    }

    private const string Version = "0.21.0";

    /// <summary>Kurzer Lizenzhinweis für Menü und Hilfe; der volle Text steht in der Datei LICENSE im Hauptordner.</summary>
    public const string LicenseNotice =
        "Copyright (C) 2026 mi271. GPL-3.0-or-later, ohne Gewährleistung; siehe LICENSE.";

    private static int StabilityTestCommand(Dictionary<string, string> opt)
    {
        var layout = Layout(opt);
        var inv = CultureInfo.InvariantCulture;
        var minutes = double.Parse(opt.GetValueOrDefault("minutes", "120"), inv);
        var limit = double.Parse(opt.GetValueOrDefault("temp-limit", "95"), inv);
        if (minutes is < 20 or > 1440) throw new ArgumentException("--minutes ausserhalb 20..1440.");
        if (limit is < 70 or > 100) throw new ArgumentException("--temp-limit ausserhalb 70..100.");
        var runs = Path.Combine(layout.Root, "runs");
        Console.WriteLine("Stabilitätstest für die im UEFI eingetragenen Werte. Dieser Befehl schreibt NICHTS auf die CPU.");
        Console.WriteLine($"Hauptordner: {layout.Root}");
        Console.Write(StabilityTest.Plan(minutes));
        if (StabilityTest.UnfinishedNote(runs) is { } note)
        {
            Console.WriteLine("ACHTUNG: " + note);
            Console.WriteLine("  Die Werte stehen im UEFI und bleiben nach dem Ausschalten erhalten. Wenn der Rechner eingefroren ist: im UEFI auf");
            Console.WriteLine("  Satz B wechseln (oder die Werte zurücknehmen) und erneut prüfen. Einfrieren im Leerlauf: untere Taktbereiche des");
            Console.WriteLine("  Curve Shapers anheben.");
        }
        Console.WriteLine("Offene Arbeit vorher speichern.");
        if (opt.GetValueOrDefault("start") != "ja")
        {
            Console.WriteLine();
            Console.WriteLine("Nichts gestartet. Zum Ausführen denselben Befehl mit \"--start ja\" wiederholen.");
            return 0;
        }
        var manifest = ToolManifest.Load(layout.ManifestPath);
        foreach (var name in new[] { "ryzen-smu-cli", "y-cruncher" })
        {
            var entry = manifest.Find(name) ?? throw new ArgumentException($"Manifest enthält keinen Eintrag für {name}.");
            if (!ToolManifest.Verify(entry, layout.Root).Ok)
            {
                Console.Error.WriteLine($"Fehler: Ordner {name} entspricht nicht dem Manifest; es wird nichts gestartet. Details: cotuner tools");
                return 3;
            }
        }
        ISensorSource sensors;
        try { sensors = OpenSensors(); }
        catch (SensorUnavailableException ex)
        {
            Console.Error.WriteLine("Fehler: Sensoren nicht verfügbar: " + ex.Message + " Der Test startet nicht ohne Temperaturüberwachung.");
            return 3;
        }
        using var sensorScope = sensors;
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", inv);
        var runDir = Path.Combine(layout.Root, "runs", "stability-test-" + stamp);
        Console.WriteLine($"Ablage:      {runDir}");
        Console.WriteLine();
        string? cancel = null;
        ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; cancel = "Abbruch durch Benutzer (Strg+C)"; };
        Console.CancelKeyPress += onCancel;
        using var report = new StringWriter();
        var tee = new TeeWriter(Console.Out, report);
        var ok = false;
        try
        {
            var whea = new WheaMonitor(new EventLogQueryRunner());
            if (!whea.AnySince(DateTime.UtcNow.AddDays(-30)).Readable) tee.WriteLine("Abbruch: Ereignisprotokoll nicht lesbar.");
            else
            {
                var load = new MonitoredLoad(new YCruncherStressAdapter(new YCruncherLauncher(layout.YCruncherDir), layout.YCruncherZen5Binary, runDir, "stab-" + stamp, lightBinaryPath: layout.YCruncherLightBinary),
                    whea, sensors, limit, runDir, tee, externalAbort: () => cancel);
                var (result, source) = StabilityTest.LatestResult(runs);
                ok = new StabilityTest(runDir, () => ReadActive(layout), load, tee).Execute(minutes, result, source);
            }
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
        try
        {
            Directory.CreateDirectory(runDir);
            File.WriteAllText(Path.Combine(runDir, "bericht.txt"), report.ToString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Hinweis: Bericht konnte nicht gespeichert werden: " + ex.Message);
        }
        return ok ? 0 : 3;
    }

    /// <summary>Liest CO, Taktgrenze und Curve Shaper. Nur lesende Aufrufe.</summary>
    private static ActiveValues ReadActive(ToolLayout layout)
    {
        var r = new ProcessCommandRunner().Run(layout.RyzenSmuCliExe, ["--get-offsets-terse"], TimeSpan.FromSeconds(30));
        if (r.ExitCode != 0) throw new InvalidOperationException("CO-Werte nicht lesbar (ryzen-smu-cli, Exit-Code " + r.ExitCode + "). Läuft das Fenster mit Administratorrechten?");
        var co = RyzenSmuCliContract.ParseOffsetsTerse(r.StdOut, 16).ToArray();
        try
        {
            var settings = ZenPlatformPort.ToSettings(new ZenStatesReader().Read());
            return new ActiveValues(co, settings.BoostLimitMHz, settings.Shaper, null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new ActiveValues(co, null, null, ex.Message);
        }
    }

    private static int ShowCommand(Dictionary<string, string> opt)
    {
        var layout = Layout(opt);
        Console.WriteLine("Aktive Werte anzeigen (nur lesend): CO je Kern über ryzen-smu-cli, Taktgrenze und Curve Shaper über ZenStates-Core.");
        if (opt.GetValueOrDefault("start") != "ja")
        {
            Console.WriteLine("Nichts gestartet. Zum Ausführen denselben Befehl mit \"--start ja\" wiederholen.");
            return 0;
        }
        var active = ReadActive(layout);
        Console.WriteLine("  CO je Kern (Kern 0 bis 15): " + string.Join(",", active.Co));
        Console.WriteLine(active.Shaper is null
            ? "  Taktgrenze und Curve Shaper: nicht lesbar (" + active.PlatformNote + ")"
            : $"  Taktgrenze: {active.BoostLimitMHz} MHz; Curve Shaper je Taktbereich ({string.Join(", ", ZenReadout.Tiers)}): {string.Join(",", active.Shaper)}");
        var (result, source) = StabilityTest.LatestResult(Path.Combine(layout.Root, "runs"));
        foreach (var line in StabilityTest.Compare(active, result, source)) Console.WriteLine(line);
        return 0;
    }

    /// <summary>Hinweis auf einen Suchlauf, der nicht zu Ende ging; null, wenn der jüngste Lauf abgeschlossen oder angehalten ist.</summary>
    internal static string? OpenRunNote(string root)
    {
        var runs = Path.Combine(root, "runs");
        var dir = (Directory.Exists(runs) ? Directory.GetDirectories(runs, "tune-*") : [])
            .Where(d => File.Exists(Path.Combine(d, "lauf.json"))).OrderBy(d => d, StringComparer.Ordinal).LastOrDefault();
        if (dir is null) return null;
        try
        {
            var plan = ReadPlan(dir);
            var name = Path.GetFileName(dir);
            var coPath = Path.Combine(dir, "checkpoint.json");
            var platformPath = Path.Combine(dir, "checkpoint-phasen-2-3.json");
            var co = File.Exists(coPath) ? new FileCheckpointStore(coPath).Load() : null;
            var platform = File.Exists(platformPath) ? new FileStateStore<PlatformState>(platformPath).Load() : null;
            if (co is null) return null;
            if (co.InFlight is not null || platform?.InFlight is not null)
                return $"Der Suchlauf {name} wurde MITTEN IN EINEM TEST unterbrochen (Test {(platform?.InFlight?.Id ?? co.InFlight!.Id)}). Das spricht für ein Einfrieren oder einen Neustart. Fortsetzen: Menüpunkt 3.";
            if ((platform?.PausedDetail ?? co.PausedDetail) is { } paused)
                return $"Der Suchlauf {name} wurde ohne Stabilitätsergebnis unterbrochen ({paused}). Fortsetzen: Menüpunkt 3.";
            if (platform is not null) return platform.Phase is PlatformPhase.Done or PlatformPhase.Halted ? null : $"Der Suchlauf {name} ist in den Phasen 2 und 3 nicht abgeschlossen. Fortsetzen: Menüpunkt 3.";
            if (co.Phase == Phase.Halted) return null;
            if (co.Phase == Phase.Done) return plan.PlatformPhases ? $"Der Suchlauf {name} hat Phase 1 beendet, die Phasen 2 und 3 aber nicht begonnen. Fortsetzen: Menüpunkt 3." : null;
            return $"Der Suchlauf {name} ist nicht abgeschlossen. Fortsetzen: Menüpunkt 3.";
        }
        catch (Exception ex) when (ex is IOException or JsonException or TunerStartException or InvalidDataException or UnauthorizedAccessException)
        {
            return $"Der jüngste Suchlauf ({Path.GetFileName(dir)}) ist nicht lesbar: {ex.Message}";
        }
    }

    /// <summary>
    /// Auswahlmenü ohne Parameter. Jeder Punkt ruft einen der vorhandenen Befehle auf: zuerst ohne "--start ja", sodass nur
    /// der Plan erscheint, und erst nach der Eingabe von "ja" ein zweites Mal mit "--start ja".
    /// </summary>
    private static int MenuCommand(string[] rest)
    {
        var opt = ParseOptions(rest);
        var layout = Layout(opt);
        if (Console.IsInputRedirected) return Fail("Das Menü braucht eine Tastatureingabe. Einzelne Befehle: cotuner help");
        string[] Root(params string[] a) => opt.TryGetValue("root", out var r) ? [.. a, "--root", r] : a;
        string? Ask(string prompt)
        {
            Console.Write(prompt); Console.Out.Flush();
            var answer = Console.ReadLine()?.Trim();
            ColorConsole.Transcript?.WriteLine(answer ?? ""); // Eingaben stehen sonst nicht in der Mitschrift
            return answer;
        }
        int Confirmed(string[] command)
        {
            var code = Main(command);
            if (code != 0) return code;
            Console.WriteLine();
            if (Ask("Jetzt starten? Zum Starten \"ja\" eingeben, jede andere Eingabe bricht ab: ") != "ja")
            {
                Console.WriteLine("Abgebrochen. Es wurde nichts gestartet.");
                return 0;
            }
            Console.WriteLine();
            return Main([.. command, "--start", "ja"]);
        }
        FitWindow(100, 32);
        try { Console.Title = "CoTuner " + Version; } catch (Exception ex) when (ex is IOException or PlatformNotSupportedException) { /* Fenstertitel ist nur Zierde */ }
        void Item(string key, string text, Tone tone)
        {
            ColorConsole.Write($"    [{key}] ", tone);
            Console.WriteLine(text);
        }
        while (true)
        {
            var runs = Path.Combine(layout.Root, "runs");
            var frame = "+" + new string('-', 76) + "+";
            // Entwurfsvorgabe: Bei jeder Rückkehr ins Hauptmenü wird das Fenster neu aufgebaut, ohne Verlauf.
            Screen.Reset();
            ColorConsole.WriteLine(frame, Tone.Heading);
            ColorConsole.WriteLine("|" + $"  CoTuner {Version}".PadRight(76) + "|", Tone.Heading);
            ColorConsole.WriteLine("|" + "  Curve Optimizer, Curve Shaper und Taktgrenze automatisch ausloten".PadRight(76) + "|", Tone.Heading);
            ColorConsole.WriteLine(frame, Tone.Heading);
            foreach (var l in HomeIntro.TrimEnd().Split('\n')) Console.WriteLine("  " + l.TrimEnd('\r'));
            Console.WriteLine();
            Console.WriteLine($"  Hauptordner:      {layout.Root}");
            var (latest, source) = StabilityTest.LatestResult(runs);
            Console.WriteLine("  Letztes Ergebnis: " + (latest is null ? "noch kein vollständiger Suchlauf" : $"{source}, Übertragungsblatt vorhanden"));
            if (OperatingSystem.IsWindows())
                foreach (var problem in SystemProblems()) Console.WriteLine("  ACHTUNG: " + problem);
            if (OpenRunNote(layout.Root) is { } open) Console.WriteLine("  HINWEIS: " + open);
            if (StabilityTest.UnfinishedNote(runs) is { } unfinished) Console.WriteLine("  HINWEIS: " + unfinished);
            Console.WriteLine();
            Item("1", "Erklärung: Voraussetzungen, Ziel und Ablauf, Bedienung", Tone.None);
            Console.WriteLine();
            ColorConsole.WriteLine("  SUCHE  (schreibt auf die CPU; erst Plan, Start nur nach Eingabe von \"ja\")", Tone.Writes);
            Item("2", "Suchlauf starten: CO je Kern, danach Curve Shaper und Taktgrenze", Tone.Writes);
            Item("3", "Unterbrochenen Suchlauf fortsetzen, zum Beispiel nach einem Einfrieren", Tone.Writes);
            Console.WriteLine();
            ColorConsole.WriteLine("  PRÜFEN UND ANZEIGEN  (ändert nichts an der CPU)", Tone.ReadOnly);
            Item("4", "Stabilitätstest der im UEFI eingetragenen Werte", Tone.ReadOnly);
            Item("5", "Aktive Werte anzeigen und mit dem letzten Ergebnis vergleichen", Tone.ReadOnly);
            Item("6", "Letztes Übertragungsblatt für das UEFI anzeigen", Tone.ReadOnly);
            Item("7", "Probelauf der Lasten und der Taktmessung, rund 9 Minuten", Tone.ReadOnly);
            Item("8", "Mitgelieferte Programme prüfen", Tone.ReadOnly);
            Console.WriteLine();
            Item("0", "Beenden", Tone.None);
            Console.WriteLine("  " + LicenseNotice);
            var choice = Ask("Auswahl: ");
            if (choice is null or "0") return 0;
            Console.WriteLine();
            if (choice == "1")
            {
                // Jede Seite beginnt oben im geleerten Fenster und passt ohne Scrollen; reicht die Höhe nicht, wird geblättert.
                foreach (var pageText in ExplanationPages)
                {
                    var lines = pageText.TrimEnd().Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
                    FitWindow(lines.Max(l => l.Length) + 2, lines.Length + 3);
                    Screen.Reset();
                    var page = Math.Max(5, VisibleRows(lines.Length + 3) - 2);
                    // Zwei Blöcke der Voraussetzungen tragen eigene Farben; die Überschriften trennen sie auch ohne Farbe.
                    var block = Tone.None;
                    for (var shown = 0; shown < lines.Length; shown += page)
                    {
                        foreach (var l in lines.Skip(shown).Take(page))
                        {
                            if (l.StartsWith("EINSTELLUNGEN", StringComparison.Ordinal)) block = Tone.Setting;
                            else if (l.StartsWith("INSTALLIERT", StringComparison.Ordinal)) block = Tone.Installed;
                            else if (l.Length > 0 && !char.IsWhiteSpace(l[0])) block = Tone.None;
                            if (block == Tone.None) Console.WriteLine(l); else ColorConsole.WriteLine(l, block);
                        }
                        if (shown + page < lines.Length) Ask("Weiter mit der Eingabetaste ...");
                    }
                    Console.WriteLine();
                    Ask(ReferenceEquals(pageText, ExplanationPages[^1]) ? "Zurück zum Menü mit der Eingabetaste ..." : "Weiter mit der Eingabetaste ...");
                }
                continue;
            }
            if (choice is not ("2" or "3" or "4" or "5" or "6" or "7" or "8"))
            {
                Console.WriteLine("Ungültige Auswahl.");
                Ask("Zurück zum Menü mit der Eingabetaste ...");
                continue;
            }
            // Alles, was ein Menüpunkt ausgibt, wird mitgeschrieben: Das Fenster wird danach geleert, und Meldungen
            // (vor allem Fehler) müssen weitergegeben werden können.
            var (transcriptPath, transcriptNote, stop) = StartTranscript(runs, choice);
            try
            {
                switch (choice)
                {
                    case "2":
                        var scope = Ask("Umfang: [1] alle Phasen (CO, Curve Shaper, Taktgrenze)  [2] nur CO-Suche. Auswahl (Eingabetaste = 1): ");
                        if (scope is not ("" or "1" or "2")) { Console.WriteLine("Ungültige Auswahl."); break; }
                        var ccd0 = Ask("CO-Startwert für CCD0 (Kerne 0 bis 7), ganze Zahl von -50 bis 0: ");
                        var ccd1 = Ask("CO-Startwert für CCD1 (Kerne 8 bis 15), ganze Zahl von -50 bis 0: ");
                        if (ccd0 is null or "" || ccd1 is null or "") { Console.WriteLine("Abgebrochen."); break; }
                        Confirmed(Root("tune", "--start-ccd0", ccd0.Replace('\u2212', '-'), "--start-ccd1", ccd1.Replace('\u2212', '-'), "--phasen", scope == "2" ? "co" : "alle"));
                        break;
                    case "3": Confirmed(Root("tune", "--resume", "letzter")); break;
                    case "4":
                        var minutes = Ask("Dauer in Minuten, 20 bis 1440 (Eingabetaste = 120): ");
                        Confirmed(Root("stability-test", "--minutes", string.IsNullOrEmpty(minutes) ? "120" : minutes));
                        break;
                    case "5": Main(Root("show", "--start", "ja")); break;
                    case "6":
                        var sheet = (Directory.Exists(runs) ? Directory.GetDirectories(runs, "tune-*") : []).OrderByDescending(d => d, StringComparer.Ordinal)
                            .Select(d => Path.Combine(d, "uebertragung-uefi.txt")).FirstOrDefault(File.Exists);
                        if (sheet is null) Console.WriteLine("Es gibt noch kein Übertragungsblatt. Es entsteht am Ende eines Suchlaufs.");
                        else { Console.WriteLine(File.ReadAllText(sheet)); Console.WriteLine("Datei: " + sheet); }
                        break;
                    case "7": Confirmed(Root("burst-check")); break;
                    case "8": Main(Root("tools")); break;
                    default: Console.WriteLine("Ungültige Auswahl."); break;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Das Menü bleibt bei jedem Fehler offen, damit die Meldung lesbar bleibt.
                Console.WriteLine("Fehler: " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                stop();
            }
            Console.WriteLine();
            Console.WriteLine(transcriptPath is not null
                ? "Diese Ausgabe ist vollständig gespeichert in: " + transcriptPath
                : "ACHTUNG: Diese Ausgabe konnte nicht gespeichert werden (" + transcriptNote + "). Bitte vor dem Weitergehen kopieren.");
            Ask("Zurück zum Menü mit der Eingabetaste (das Fenster wird dann geleert) ...");
        }
    }

    /// <summary>
    /// Beginnt die Mitschrift eines Menüpunkts in runs\menue-ausgaben. Liefert den Dateipfad (null, wenn die Datei nicht
    /// angelegt werden konnte, dann mit Grund) und die Funktion, die die Mitschrift beendet. Jede Zeile geht sofort an das
    /// Betriebssystem und ohne Zwischenpuffer auf den Datenträger, damit sie ein Einfrieren möglichst übersteht.
    /// </summary>
    public static (string? Path, string Note, Action Stop) StartTranscript(string runs, string choice)
    {
        var name = choice switch { "2" => "suchlauf", "3" => "fortsetzen", "4" => "stabilitaetstest", "5" => "werte", "6" => "blatt", "7" => "probelauf", "8" => "programme", _ => "eingabe" };
        string path;
        StreamWriter file;
        try
        {
            var dir = Directory.CreateDirectory(Path.Combine(runs, "menue-ausgaben")).FullName;
            path = Path.Combine(dir, $"{DateTime.Now:yyyyMMdd-HHmmss}-{name}.txt");
            file = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough), new System.Text.UTF8Encoding(false)) { AutoFlush = true };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return (null, ex.Message, () => { });
        }
        file.WriteLine($"CoTuner {Version}, Menüpunkt {choice} ({name}), begonnen {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        file.WriteLine();
        var (previousOut, previousError) = (Console.Out, Console.Error);
        Console.SetOut(new TranscriptTee(previousOut, file));
        Console.SetError(new TranscriptTee(previousError, file));
        ColorConsole.Transcript = file;
        return (path, "", () =>
        {
            ColorConsole.Transcript = null;
            Console.SetOut(previousOut);
            Console.SetError(previousError);
            file.Dispose();
        });
    }

    /// <summary>
    /// Vergrössert das Konsolenfenster auf mindestens die genannte Grösse, soweit der Bildschirm es zulässt. Verkleinert nie.
    /// Wirkt im klassischen Konsolenfenster von Windows. In Windows Terminal bestimmt das Terminal die Fenstergrösse selbst;
    /// ein Fehlschlag wird hier nie zum Fehler, die Anzeige blättert dann seitenweise.
    /// </summary>
    private static void FitWindow(int columns, int rows)
    {
        if (!OperatingSystem.IsWindows() || Console.IsOutputRedirected) return;
        try
        {
            var width = Math.Min(Math.Max(Console.WindowWidth, columns), Console.LargestWindowWidth);
            var height = Math.Min(Math.Max(Console.WindowHeight, rows), Console.LargestWindowHeight);
            if (width == Console.WindowWidth && height == Console.WindowHeight) return;
            if (Console.BufferWidth < width) Console.BufferWidth = width;
            if (Console.BufferHeight < height) Console.BufferHeight = height;
            Console.SetWindowSize(width, height);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or System.Security.SecurityException or PlatformNotSupportedException or InvalidOperationException)
        {
            // Grösse nicht änderbar (zum Beispiel Windows Terminal oder kleiner Bildschirm): ohne Folgen.
        }
    }

    /// <summary>Sichtbare Zeilen des Fensters; ist das nicht feststellbar, der übergebene Wert.</summary>
    private static int VisibleRows(int fallback)
    {
        if (Console.IsOutputRedirected) return fallback;
        try { return Console.WindowHeight is > 0 and var h ? h : fallback; }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException) { return fallback; }
    }

    /// <summary>Ganz kurze Einführung auf der Startseite über dem Menü (Entwurfsvorgabe).</summary>
    internal const string HomeIntro = """
        Sucht je Kern den tiefsten Curve-Optimizer-Wert, der die Tests besteht, danach Curve
        Shaper und Taktgrenze. Ziel: mehr Leistung bei stabilem System. Im UEFI ändert das
        Programm nichts; am Ende steht ein Blatt mit den Werten zum Eintragen.
        """;

    internal static readonly string[] ExplanationPages = [Requirements, Introduction, IntroductionPage2];

    /// <summary>
    /// Voraussetzungen, in zwei farblich und durch Überschriften getrennten Blöcken: was einzustellen ist und was
    /// installiert sein muss. Aufgeführt ist nur, was das Programm prüft oder was für ein gültiges Ergebnis nötig ist.
    /// </summary>
    internal const string Requirements = """
        ERKLÄRUNG, Seite 1 von 3: VORAUSSETZUNGEN

        EINSTELLUNGEN VOR EINEM SUCHLAUF (im UEFI, vor dem Start von Menüpunkt 2)
          - Curve Optimizer: 0 auf allen Kernen. Das Programm prüft das und beginnt sonst nicht.
          - Curve Shaper: Standard (überall 0). Angenommen werden Ausgangswerte von -50 bis 0; die
            Suche geht dann von diesen Werten aus, und das Ergebnis gilt nur zusammen mit ihnen.
          - Taktgrenze (Boost Override): Standard. Für Curve Shaper und Taktgrenze muss der gelesene
            Wert zwischen 5750 und 5950 MHz liegen, sonst bleibt nur der Suchlauf mit CO.
          - SMT eingeschaltet, alle 16 Kerne aktiv (Windows zeigt 32 logische Prozessoren).
          - Alles Übrige (PBO-Grenzen, RAM, Kühlung) so, wie es später bleiben soll. Das Ergebnis
            gilt nur für diese Einstellungen.
          Für den Stabilitätstest (Menüpunkt 4) gilt das nicht: Er prüft die Werte, die du ins UEFI
          eingetragen hast.

        INSTALLIERT SEIN MUSS
          - Windows 64 Bit (erprobt mit Windows 11).
          - .NET Runtime 10 oder neuer, x64 (dotnet.microsoft.com).
          - Treiber PawnIO (pawnio.eu). Darüber laufen Sensoren, Curve Shaper und Taktgrenze.
          - Sonst nichts: ryzen-smu-cli und y-cruncher liegen im Paket.
          Das Programm braucht Administratorrechte; CoTuner.exe fragt beim Start danach.

        HARDWARE
          Gebaut für den AMD Ryzen 9 9950X3D: 16 Kerne mit SMT in zwei CCDs. Curve Shaper und
          Taktgrenze nur auf Ryzen 9000 (Granite Ridge). Die Volllast belegt 16 GB Arbeitsspeicher.
          Auf anderen Prozessoren startet kein Lauf; das Programm meldet dann, was nicht passt.

        """;

    internal const string IntroductionPage2 = """
        ERKLÄRUNG, Seite 3 von 3: BEDIENUNG

        Menü:      2 Suchlauf: fragt Umfang und CO-Startwert je CCD, zeigt den Plan samt geschätzter
                     Dauer und startet erst nach der Eingabe von "ja".
                   3 Fortsetzen eines unterbrochenen Suchlaufs, auch nach einem Einfrieren.
                   4 Stabilitätstest für Werte, die im UEFI eingetragen sind; setzt selbst nichts.
                   5 Aktive Werte lesen und mit dem letzten Ergebnis vergleichen.
                   6 Letztes Übertragungsblatt anzeigen.
                   7 Probelauf der Lasten und der Taktmessung ohne Änderung an der CPU.
                   8 Mitgelieferte Programme gegen ihre Prüfsummen prüfen; startet nichts.
        Dauer:     Ein Test dauert in der Voreinstellung 12 Minuten, ein ganzer Suchlauf mehrere
                   Stunden. Die Schätzung für deine Eingaben steht im Plan vor dem Start.
        Abbruch:   Strg+C beendet den laufenden Test; alle Werte werden zurückgestellt. Weiter geht es
                   später mit Menüpunkt 3.
        Dateien:   Jeder Lauf legt einen Ordner unter runs an, mit Bericht, Protokollen und dem Blatt
                   uebertragung-uefi.txt. Was ein Menüpunkt am Bildschirm ausgibt, wird zusätzlich
                   unter runs\menue-ausgaben gespeichert, denn das Fenster wird bei der Rückkehr
                   ins Menü geleert. Der Pfad wird vorher angezeigt.
        Werte:     Das Programm stellt am Ende alle Werte zurück. Dauerhaft wird nur, was du selbst
                   ins UEFI einträgst. Satz A ist das Suchergebnis, Satz B hat 2 Punkte Reserve.
        Lizenz:    Freie Software unter GPL-3.0, der Quelltext liegt im Ordner Quelltext. Die
                   Hilfsprogramme haben eigene Lizenzen, siehe lizenzen\FREMDPROGRAMME.md.

        """;

    /// <summary>Erklärung im Menü, Seite 1 (Entwurfsvorgabe: kurz und präzise). Passt auf eine Bildschirmseite.</summary>
    internal const string Introduction = """
        ERKLÄRUNG, Seite 2 von 3: ZIEL UND ABLAUF

        Ziel:      Mehr Leistung bei stabilem System. Je Kern wird der tiefste Curve-Optimizer-Wert (CO)
                   gesucht, der die Tests besteht, danach Curve Shaper und Taktgrenze. Tieferes CO heisst
                   weniger Spannung und dadurch mehr Takt oder weniger Wärme.
        Ablauf:    1. CO: Start mit deinem Wert je CCD, dann alle Kerne Runde für Runde einen Punkt tiefer.
                      Besteht eine Runde nicht, wird der Auslöser gesucht; nur dieser Kern geht einen Punkt
                      zurück, die anderen sinken weiter.
                   2. Curve Shaper: je Taktbereich tiefer, solange es stabil bleibt und Takt bringt.
                   3. Taktgrenze: in Schritten von 25 MHz höher, nur wenn stabil und messbar mehr Takt.
                   4. Schlussprüfung über 60 Minuten.
        Ein Test:  Volllast auf allen Kernen, dann Lastwechsel: Kernpaare unter schwerer und leichter Last,
                   Stufen von 1 bis 16 Kernen, Sprünge; ab Phase 2 zusätzlich Leerlauf. Bestanden nur ohne
                   Rechenfehler, Absturz, Hänger und WHEA-Fehler. Unklares gilt nie als bestanden.
        Programme: ryzen-smu-cli liest und setzt CO. ZenStates-Core liest und setzt Curve Shaper und
                   Taktgrenze. y-cruncher erzeugt die Last und meldet Rechenfehler. LibreHardwareMonitor
                   liest Temperatur, Takt und Leistung. PawnIO ist der Treiber dafür. Windows liefert das
                   WHEA-Fehlerprotokoll.
        Schutz:    Jeder gesetzte Wert wird zurückgelesen. Ab 95 °C wird unterbrochen. Friert der Rechner
                   ein: aus- und einschalten; Menüpunkt 3 setzt fort, der Test gilt als nicht bestanden.
        Ergebnis:  Im UEFI ändert das Programm nichts, am Ende stellt es alle Werte zurück. Du erhältst ein
                   Blatt mit den Werten und trägst sie selbst ein.
        Grenze:    Ein bestandener Lauf beweist keine dauerhafte Stabilität. Er zeigt nur, dass diese Tests
                   in dieser Zeit fehlerfrei liefen. Deshalb gibt es Satz B mit Reserve und den
                   Stabilitätstest (Menüpunkt 4).

        """;

    private static SearchPlan ReadPlan(string runDir) =>
        System.Text.Json.JsonSerializer.Deserialize<SearchRunFile>(File.ReadAllText(Path.Combine(runDir, "lauf.json")), Json.Options)?.Plan
        ?? throw new InvalidDataException("lauf.json ist leer.");

    private static int StressCheckCommand(Dictionary<string, string> opt)
    {
        var layout = Layout(opt);
        var inv = CultureInfo.InvariantCulture;
        var coresText = opt.GetValueOrDefault("cores", "0,8");
        var options = new StressCheckOptions
        {
            SecondsAllCore = int.Parse(opt.GetValueOrDefault("seconds", "60"), inv),
            SecondsPerCore = int.Parse(opt.GetValueOrDefault("core-seconds", "60"), inv),
            MemoryMiBPerThread = int.Parse(opt.GetValueOrDefault("memory-mb", "512"), inv),
            Cores = coresText switch
            {
                "none" => [],
                "all" => Enumerable.Range(0, 16).ToArray(),
                _ => coresText.Split(',').Select(c => int.Parse(c, inv)).ToArray(),
            },
        };
        if (options.SecondsAllCore is < 0 or > 3600 || options.SecondsPerCore is < 1 or > 3600)
            throw new ArgumentException("Zeiten ausserhalb des erlaubten Bereichs (Volllast 0..3600 s, Einzelkern 1..3600 s).");
        var steps = StressCheck.Plan(options);
        if (steps.Count == 0) throw new ArgumentException("Kein Testschritt gewählt.");
        var totalMiB = steps.Max(s => s.Request.TotalMemoryBytes) / (1024 * 1024);

        Console.WriteLine("Lasttest-Probelauf OHNE Änderung an der CPU. Es werden keine CO-Werte geschrieben.");
        Console.WriteLine($"Hauptordner: {layout.Root}");
        Console.WriteLine($"y-cruncher:  {layout.YCruncherZen5Binary}");
        Console.WriteLine("Plan:");
        Console.Write(StressCheck.Describe(steps));
        Console.WriteLine($"Grösster Speicherbedarf: {totalMiB} MiB. Gesamtdauer rund {steps.Sum(s => s.Request.SecondsTotal)} s zuzüglich Start und Ende.");

        if (opt.GetValueOrDefault("start") != "ja")
        {
            Console.WriteLine();
            Console.WriteLine("Nichts gestartet. Zum Ausführen denselben Befehl mit \"--start ja\" wiederholen.");
            return 0;
        }

        var manifest = ToolManifest.Load(layout.ManifestPath);
        foreach (var name in new[] { "ryzen-smu-cli", "y-cruncher" })
        {
            var entry = manifest.Find(name) ?? throw new ArgumentException($"Manifest enthält keinen Eintrag für {name}.");
            if (!ToolManifest.Verify(entry, layout.Root).Ok)
            {
                Console.Error.WriteLine($"Fehler: Ordner {name} entspricht nicht dem Manifest; es wird nichts gestartet. Details: cotuner tools");
                return 3;
            }
        }
        var available = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024 * 1024);
        if (totalMiB > available / 2)
        {
            Console.Error.WriteLine($"Fehler: Speicherbedarf {totalMiB} MiB übersteigt die Hälfte des Arbeitsspeichers ({available} MiB). Mit --memory-mb verkleinern.");
            return 2;
        }

        var limit = double.Parse(opt.GetValueOrDefault("temp-limit", "95"), inv);
        if (limit is < 70 or > 100) throw new ArgumentException("--temp-limit ausserhalb 70..100.");
        ISensorSource? sensors = null;
        var sensorMode = opt.GetValueOrDefault("sensors", "an");
        if (sensorMode is not ("an" or "aus")) throw new ArgumentException("--sensors erwartet \"an\" oder \"aus\".");
        if (sensorMode == "an")
        {
            try
            {
                sensors = OpenSensors();
            }
            catch (SensorUnavailableException ex)
            {
                Console.Error.WriteLine("Fehler: Sensoren nicht verfügbar: " + ex.Message);
                Console.Error.WriteLine("Es wird nichts gestartet. Ohne Temperaturüberwachung läuft der Lasttest nur mit \"--sensors aus\".");
                return 3;
            }
        }
        else Console.WriteLine("ACHTUNG: Sensoren abgeschaltet. CoTuner überwacht in diesem Lauf keine Temperaturen.");
        using var sensorScope = sensors;

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", inv);
        var runDir = Path.Combine(layout.Root, "runs", "stress-check-" + stamp);
        Console.WriteLine($"Ablage:      {runDir}");
        Console.WriteLine();
        var adapter = new YCruncherStressAdapter(new YCruncherLauncher(layout.YCruncherDir), layout.YCruncherZen5Binary, runDir, "stress-" + stamp);
        using var report = new StringWriter();
        var tee = new TeeWriter(Console.Out, report);
        var ok = new StressCheck(adapter, new ProcessCommandRunner(), layout.RyzenSmuCliExe, whea: new WheaMonitor(new EventLogQueryRunner()),
            sensors: sensors, temperatureLimitC: limit, sensorDirectory: runDir).Run(steps, tee);
        tee.WriteLine();
        tee.WriteLine(ok ? "Gesamtergebnis: Adapter funktioniert, alle Schritte bestanden." : "Gesamtergebnis: NICHT in Ordnung. Bitte Ausgabe und Ordner der Ablage weitergeben.");
        try
        {
            Directory.CreateDirectory(runDir);
            File.WriteAllText(Path.Combine(runDir, "bericht.txt"), report.ToString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Hinweis: Bericht konnte nicht gespeichert werden: " + ex.Message);
        }
        return ok ? 0 : 3;
    }

    private sealed class TeeWriter(TextWriter a, TextWriter b) : TextWriter
    {
        public override System.Text.Encoding Encoding => a.Encoding;
        public override void Write(char value) { a.Write(value); b.Write(value); }
        public override void Write(string? value) { a.Write(value); b.Write(value); }
        public override void WriteLine(string? value) { a.WriteLine(value); b.WriteLine(value); }
        public override void WriteLine() { a.WriteLine(); b.WriteLine(); }
    }

    private static int Compare(Dictionary<string, string> opt)
    {
        var (cfg, scenario) = Load(opt);
        var seeds = int.Parse(opt.GetValueOrDefault("seeds", "200"), CultureInfo.InvariantCulture);
        Console.WriteLine(Banner);
        Console.WriteLine($"Szenario: {scenario.Name}, {seeds} Seeds, Testdauer je Kernkandidat {cfg.PerCoreMinutes} min");
        Console.WriteLine();
        Console.WriteLine("Strategie               abgeschl.  Tests  Fehlschläge  Abstürze  Testzeit[h]  zu aggressiv  Abstand");
        foreach (var strategy in Enum.GetValues<FineStrategy>())
        {
            var c = cfg with { FineStrategy = strategy };
            double trials = 0, failures = 0, crashes = 0, hours = 0, distance = 0;
            int done = 0, tooAggressive = 0, coresCounted = 0;
            var halts = new SortedDictionary<string, int>();
            for (var seed = 1; seed <= seeds; seed++)
            {
                var r = DryRun.Execute(c, scenario, (ulong)seed);
                trials += r.State.TrialsRun;
                failures += r.State.Cores.Sum(x => x.Failures);
                crashes += r.State.SystemCrashes;
                hours += r.State.ElapsedMinutes / 60;
                if (r.State.Phase != Phase.Done)
                {
                    var reason = r.State.HaltReason.ToString();
                    halts[reason] = halts.GetValueOrDefault(reason) + 1;
                    continue;
                }
                done++;
                foreach (var core in r.State.Cores)
                {
                    var truth = Math.Max(Math.Max(scenario.SingleThreshold[core.Core],
                        scenario.EffectiveComboThreshold(core.Core)), c.FloorOffset);
                    coresCounted++;
                    if (core.Current < truth) tooAggressive++;
                    distance += core.Current - truth;
                }
            }
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{strategy,-22}  {done,5}/{seeds,-4} {trials / seeds,6:F1}  {failures / seeds,11:F1}  {crashes / seeds,8:F1}  {hours / seeds,11:F1}  {(coresCounted == 0 ? 0 : 100.0 * tooAggressive / coresCounted),10:F1} %  {(coresCounted == 0 ? 0 : distance / coresCounted),7:F2}"));
            if (halts.Count > 0)
                Console.WriteLine("    nicht abgeschlossen: " + string.Join(", ", halts.Select(h => $"{h.Value}x {h.Key}")));
        }
        Console.WriteLine();
        Console.WriteLine("zu aggressiv: Anteil der Kerne, deren Suchergebnis (vor Reserve) negativer ist als die simulierte Grenze.");
        Console.WriteLine("Abstand:      mittlerer Abstand Suchergebnis minus simulierte Grenze in CO-Schritten (positiv = konservativ).");
        return 0;
    }

    private static (TunerConfig, Scenario) Load(Dictionary<string, string> opt)
    {
        if (!opt.TryGetValue("scenario", out var scenarioPath)) throw new ArgumentException("--scenario fehlt.");
        return (LoadConfig(opt), Scenario.Load(scenarioPath));
    }

    private static TunerConfig LoadConfig(Dictionary<string, string> opt)
    {
        var cfg = opt.TryGetValue("config", out var configPath)
            ? JsonSerializer.Deserialize<TunerConfig>(File.ReadAllText(configPath), Json.Options)
              ?? throw new ArgumentException("Konfiguration leer.")
            : new TunerConfig();
        if (opt.TryGetValue("strategy", out var s)) cfg = cfg with { FineStrategy = Enum.Parse<FineStrategy>(s, ignoreCase: true) };
        var errors = cfg.Validate();
        if (errors.Count > 0) throw new ArgumentException("Ungültige Konfiguration: " + string.Join(" ", errors));
        return cfg;
    }

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var known = new HashSet<string> { "scenario", "config", "seed", "seeds", "strategy", "out", "root", "scalar", "seconds", "core-seconds", "cores", "memory-mb", "start", "start-ccd0", "start-ccd1", "days", "samples", "temp-limit", "sensors", "raw", "core", "minutes", "floor", "resume", "load", "final-minutes", "step", "kurz", "min-gain", "schritt", "phasen" };
        known.Add("elevated");
        var d = new Dictionary<string, string>();
        for (var i = 0; i < args.Length; i += 2)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal) || !known.Contains(args[i][2..]) || i + 1 >= args.Length)
                throw new ArgumentException($"Unbekannte oder unvollständige Option '{args[i]}'.");
            d[args[i][2..]] = args[i + 1];
        }
        return d;
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine("Fehler: " + message);
        return 2;
    }
}
