namespace CoTuner.Cli;

public static partial class Program
{
    /// <summary>
    /// Seiten der Erklärung (Menüpunkt 1): je Thema, was geschieht, wie und warum, für Leser ohne Vorwissen. Jede Seite passt in ein
    /// Fenster. Erste Zeile = Titel; die übrige Gliederung bestimmt die Farben (<see cref="Ui.ExplanationLines"/>). Die Texte
    /// beschreiben das Suchverfahren: Wer es ändert, passt sie mit an.
    /// </summary>
    public static readonly string[] ExplanationPages =
        [Requirements, ExplanationBasics, ExplanationSearch, ExplanationTests, ExplanationLoads, ExplanationYCruncher, ExplanationFailures, ExplanationFinal, ExplanationDisplay, ExplanationResult];

    /// <summary>
    /// Voraussetzungen, in zwei farblich und durch Überschriften getrennten Blöcken: was einzustellen ist und was
    /// installiert sein muss. Aufgeführt ist nur, was das Programm prüft oder was für ein gültiges Ergebnis nötig ist.
    /// </summary>
    internal const string Requirements = """
        Voraussetzungen

        EINSTELLUNGEN VOR EINEM SUCHLAUF (im UEFI, vor dem Start von Menüpunkt 2)
          - Curve Optimizer: 0 auf allen Kernen. Das Programm prüft das und beginnt sonst nicht.
          - Curve Shaper: Standard (überall 0). Angenommen werden Ausgangswerte von -50 bis 0; der
            Lauf geht dann von diesen Werten aus, und das Ergebnis gilt nur zusammen mit ihnen.
          - Taktgrenze (Boost Override): Standard. Der beim Start gelesene Wert gilt als Ausgangswert;
            liegt er nicht zwischen 4500 und 5950 MHz im 25-MHz-Raster, bleibt nur der Suchlauf mit CO.
          - Alle Kerne aktiv (im UEFI keine abgeschaltet). SMT ein oder aus; das Programm erkennt es.
          - Alles Übrige (PBO-Grenzen, RAM, Kühlung) so, wie es später bleiben soll. Das Ergebnis
            gilt nur für diese Einstellungen.
          Für den Stabilitätstest (Menüpunkt 5) gilt das nicht: Er prüft die Werte, die du ins UEFI
          eingetragen hast.

        INSTALLIERT SEIN MUSS
          - Windows 64 Bit (erprobt mit Windows 11).
          - .NET Runtime 10 oder neuer, x64 (dotnet.microsoft.com).
          - Treiber PawnIO (pawnio.eu). Darüber laufen Sensoren, Curve Shaper und Taktgrenze.
          - Sonst nichts: ryzen-smu-cli und y-cruncher liegen im Paket.
          Das Programm braucht Administratorrechte; CoTuner.exe fragt beim Start danach.

        HARDWARE
          AMD Ryzen 9000 für den Sockel AM5 (Zen 5, Granite Ridge) mit 6, 8, 12 oder 16 Kernen, mit und
          ohne 3D-V-Cache. Kernzahl, CCDs und SMT liest das Programm beim Start aus der CPU. Erprobt ist
          es bisher nur an einem Ryzen 9 9950X3D. Die Volllast belegt 512 MB je Thread (16 Kerne mit
          SMT: 16 GB). Notebook-, Threadripper- und EPYC-Prozessoren und ältere Generationen werden
          nicht unterstützt: Dort startet kein Lauf; das Programm meldet dann, was nicht passt.

        """;

    internal const string ExplanationBasics = """
        Was verändert wird und warum

        Ziel:        Mehr Leistung bei stabilem System. Ein Prozessor regelt seinen Takt selbst, begrenzt
                     durch Leistung, Strom, Temperatur und Spannung. Braucht er für denselben Takt
                     weniger Spannung, bleibt er kühler und sparsamer und hat Luft für mehr Takt. Wie
                     viel weniger Spannung ein Kern verträgt, ist bei jedem Exemplar und jedem Kern
                     anders. Das lässt sich nur durch Testen herausfinden, und genau das nimmt dir das
                     Programm ab.

        CO:          Curve Optimizer. Verschiebt die Spannungskurve eines einzelnen Kerns. Negative Werte
                     heißen: weniger Spannung bei jedem Takt, ein Punkt entspricht einigen Millivolt.
                     Hier liegt der größte Gewinn, deshalb kommt CO zuerst und wird je Kern gesucht.

        Shaper:      Curve Shaper. Verschiebt die Spannung zusätzlich zu CO, aber für alle Kerne
                     gemeinsam und getrennt nach fünf Taktbereichen: Minimum, Niedrig, Mittel, Hoch,
                     Maximum. Das Programm hebt damit nur an: Ist ein CO-Wert fast überall stabil und
                     nur in einem Taktbereich nicht, bekommt dieser Bereich etwas Spannung zurück.

        Takt:        Taktgrenze (Boost Override). Der höchste Takt, den der Prozessor von sich aus
                     anstrebt. Mehr Spielraum bringt nur etwas, wenn ein Kern die bisherige Grenze auch
                     erreicht. Das Programm ändert sie nur, wenn du das nach dem Lauf eigens wählst.

        Folge:       Zu wenig Spannung zeigt sich als Rechenfehler, Absturz eines Programms, Einfrieren
                     oder Neustart. Die Suche geht absichtlich bis an diese Grenze. Während des Laufs ist
                     deshalb mit Einfrieren zu rechnen: offene Arbeit vorher speichern.

        Werkzeuge:   ryzen-smu-cli liest und setzt CO, ZenStates-Core den Curve Shaper und die
                     Taktgrenze. y-cruncher erzeugt die Last und meldet Rechenfehler.
                     LibreHardwareMonitor liest Temperatur, Takt und Leistung, PawnIO ist der Treiber
                     dafür. Windows liefert das WHEA-Protokoll, in dem Hardwarefehler stehen.
        """;

    internal const string ExplanationSearch = """
        Vorlauf und CO-Suche je Kern

        Vorprüfung:  Auf Wunsch laufen zuerst 10 Minuten Lastwechsel und Leerlauf mit CO 0, ohne dass
                     etwas gesetzt wird. Stürzt der Rechner schon dabei ab, liegt es nicht am Curve
                     Optimizer, sondern etwa an RAM oder Kühlung, und der Suchlauf beginnt nicht.

        Vorlauf:     Das Programm liest alle Werte und prüft die Voraussetzungen. Dann folgt die
                     Kernzuordnung: Jeder Kern wird einzeln belastet, mit CO 0, mit einem Prüfwert und
                     wieder mit CO 0. Ändert sich der Takt genau dieses Kerns, ist bewiesen, dass "Kern
                     5" beim Setzen und beim Belasten derselbe Kern ist. Sonst beginnt die Suche nicht.
                     Danach wird dieselbe Taktmessung mehrmals wiederholt. Ihre Streuung legt fest, ab
                     wann ein Taktgewinn als messbar gilt.

        Schritte:    Schritt 1 beginnt mit deinem Startwert je CCD. Besteht eine Runde, sinken alle noch
                     offenen Kerne um 2 Punkte. Scheitert ein Kern, wird auch der übersprungene Wert
                     dazwischen getestet. Besteht er, gilt er; sonst gilt der letzte bestandene Wert.
                     Dieser Kern ist damit fertig, die anderen sinken weiter.

        Vortest:     Vor jeder Runde wird jeder abgesenkte Kern einzeln rund 2 Minuten geprüft und zum
                     Schluss mehrmals aus dem Leerlauf geweckt; alle anderen stehen auf bestätigten
                     Werten. Friert der Rechner dabei ein, ist der Auslöser sofort bekannt.

        Voller Test: Danach laufen alle neuen Werte gemeinsam 12 Minuten. Nur dieser Test bestätigt einen
                     Wert, denn stabil sein müssen die Kerne zusammen, nicht nur jeder für sich.

        Taktregel:   Du wählst beim Start und bei jedem Fortsetzen, was ohne messbaren Taktgewinn
                     geschieht. "weitersuchen": bis zur Fehlergrenze, spart am meisten Spannung, kostet
                     aber mehr Einfrieren und Zeit. "aufhören": Der Kern sinkt nicht weiter.

        Abkürzen:    Menüpunkt 4 beendet die CO-Suche vorzeitig. Übernommen wird der beste Stand, der als
                     Ganzes einen Test bestanden hat. Danach geht es normal weiter mit der Endprüfung.
        """;

    internal const string ExplanationTests = """
        Wie ein Test abläuft

        Warum so:    Ein Kern kann unter Dauerlast stabil sein und trotzdem einfrieren, wenn die Last
                     plötzlich steigt oder fällt. Bei wenig Last taktet er außerdem höher. Ein Test
                     muss deshalb viele Zustände und vor allem die Übergänge dazwischen durchlaufen.

        TEILE JE TEST (Minuten)
          - Vorprüfung, 10: 8 Lastwechsel, 2 Leerlauf. Mit CO 0, nur auf Wunsch.
          - Vortest, rund 2: jedes Kernpaar einmal unter schwerer Last, dann den Kern 4 mal wecken.
          - Voller Test, 12: 2 Aufwärmen, 8 Lastwechsel, 2 Volllast.
          - Endprüfung, 60: 3 Aufwärmen, 30 Lastwechsel, 15 Leerlauf, 12 Volllast.
          - Stabilitätstest, je Zyklus 20: 6 Volllast, 8 Lastwechsel, 6 Leerlauf.

        Reihenfolge: Der Lastwechsel kommt früh, weil die meisten Abstürze dort auftreten. Ein instabiler
                     Wert fällt so nach wenigen Minuten auf. Das Aufwärmen davor ist Volllast.

        Häufung:     Nach einem Absturz im Lastwechsel steht die Stelle in absturzstellen.jsonl im
                     Laufordner. Liegen 3 von 3 oder 4 der letzten 5 am selben Übergang (ein Kernpaar
                     endet, das nächste beginnt), läuft er künftig zuerst und dreimal. Der Rest bleibt.

        Bestanden:   Nur ohne Rechenfehler, Absturz, Hänger und WHEA-Fehler und mit vollständigem
                     Protokoll. Unklares gilt nie als bestanden; dann wird wiederholt oder pausiert.

        Grenze:      Ein bestandener Lauf beweist keine dauerhafte Stabilität. Er zeigt nur, dass diese
                     Tests in dieser Zeit fehlerfrei liefen.
        """;

    internal const string ExplanationLoads = """
        Volllast, Teillast, wechselnde Last, Leerlauf

        VOLLLAST (alle Kerne, alle Threads)
            Höchster Strom, höchste Temperatur, niedrigster Takt. Zeigt, ob die Spannung bei voller
            Belastung reicht. Die drei schweren Rechenverfahren laufen nacheinander, je 40 bis 120
            Sekunden. Aus der Volllast stammt auch der Volllast-Takt im Ergebnis.

        TEILLAST (wenige Kerne)
            Mit weniger belasteten Kernen steigt der Takt. Ein Kern arbeitet dann an einer anderen
            Stelle seiner Spannungskurve als unter Volllast. Zuerst laufen alle Kernpaare (bei zwei CCDs
            je ein Kern aus jedem CCD): 12 Sekunden schwere Last, 1 Sekunde Pause, nächstes Paar. Dann
            alle Paare noch einmal unter leichter Last mit noch höherem Takt. Ein Rechenfehler ist damit
            auf zwei Kerne eingegrenzt, und der Takt jedes Kerns wird hier gemessen.

        WECHSELNDE LAST (der Sprung zählt)
            Bei jedem Sprung muss die Spannung sofort nachkommen. Auf die Kernpaare folgen:
          - Treppe: 1, 2, 4, 8 Kerne bis zu allen Kernen und zurück, alle 10 Sekunden eine Stufe.
          - Sprung: aus dem Leerlauf auf alle Kerne und wieder in den Leerlauf.
          - Teillast und Volllast: 4 Kerne, alle Kerne, 4 Kerne, Leerlauf.
          - Volllast und Teillast: alle Kerne, die Hälfte der Kerne (bei zwei CCDs ein CCD), Leerlauf.
            Reihenfolge und erstes Kernpaar ändern sich im Suchlauf von Test zu Test.

        LEERLAUF (fast keine Last)
            Die Kerne schlafen. Alle 15 Sekunden wird reihum ein Kern für 2 Sekunden mit leichter Last
            geweckt und springt dabei auf hohen Takt. Manche Werte bestehen jede Last und frieren genau
            hier ein. Welcher Kern geweckt wird, steht vorher auf dem Datenträger.
        """;

    internal const string ExplanationYCruncher = """
        Womit gerechnet wird: die Tests von y-cruncher

        y-cruncher:  Ein Programm für sehr lange Zahlen, bekannt für Rekorde bei Pi. Sein Stresstest
                     prüft die eigenen Ergebnisse: Verrechnet sich ein Kern, wird das gemeldet, und der
                     Test endet sofort. CoTuner benutzt vier der dort wählbaren Verfahren.

        SCHWERE LAST (Programmdatei für Zen 5 mit AVX-512, beide Threads je Kern)
          - SVT: "Small In-Cache VT3". Kleine Datenmenge, die im Cache bleibt. Belastet vor
            allem die Rechenwerke, kaum den Arbeitsspeicher.
          - N63: "Classic NTT (v2)". Ganzzahlrechnung mit großer Datenmenge. Belastet Rechenwerke,
            Cache und Arbeitsspeicher.
          - VT3: "Vector Transform (v3)". Wie N63 mit großer Datenmenge und mit noch mehr Anteil von
            Cache und Arbeitsspeicher.

        LEICHTE LAST (Programmdatei ohne AVX, ein Thread je Kern)
          - BKT: "Basecase + Karatsuba". Einfache Ganzzahlrechnung mit kleiner Datenmenge. Braucht
            wenig Strom, deshalb taktet der Kern dabei am höchsten.

        Verteilung:  Volllast: SVT, N63 und VT3 nacheinander. Teillast und wechselnde Last: je Stufe und
                     Kerngruppe eines der drei, reihum verteilt; für leichte Last und Wecken BKT.

        Speicher:    512 MB je Thread für N63 und VT3, unter Volllast also 16 GB.

        Prüfung:     Jede Last ist ein eigener y-cruncher-Lauf auf fest zugewiesenen Kernen mit eigenem
                     Protokoll. Er zählt nur, wenn das Protokoll vollständig ist und y-cruncher wirklich
                     auf diesen Kernen gerechnet hat. Zusätzlich gilt das WHEA-Protokoll von Windows.

        Nicht dabei: BBP, SFTv4, SNT und FFTv4. Wer sie zusätzlich prüfen will, startet y-cruncher selbst
                     aus seinem Ordner; CoTuner darf dabei nicht laufen.
        """;

    internal const string ExplanationFailures = """
        Fehler, Einfrieren und Neustart

        Was tun:     Friert der Rechner ein: ausschalten, einschalten, CoTuner starten, Menüpunkt 3
                     (Fortsetzen). Nach einem Neustart genügt Menüpunkt 3. Von allein startet nichts,
                     damit der Rechner nie unbemerkt wieder unter Last gerät.

        Fortsetzen:  Bevor neue Werte gesetzt werden, steht der Test schon auf dem Datenträger. Beim
                     Fortsetzen weiß das Programm deshalb, was zuletzt lief. Der Test gilt als nicht
                     bestanden, die Suche geht mit dem letzten Stand weiter. Die Zahl der Abstürze
                     beendet den Lauf nicht.

        Ausnahme:    Stürzt der Rechner ab, bevor das Setzen der Testwerte bestätigt ist, hat der Test
                     nicht begonnen. Das ist kein Ergebnis: Nichts wird zurückgenommen, der Test läuft
                     erneut. Erst der dritte solche Absturz in Folge mit denselben Werten zählt als
                     Fehler.

        Auslöser:    Tritt ein Rechenfehler auf, während nur wenige Kerne belastet sind, kommen nur diese
                     in Frage. Ein Fehler unter Volllast oder ein Einfrieren nennt keinen Kern. Waren
                     mehrere Kerne abgesenkt, wird halbiert: Eine Hälfte behält den neuen Wert, die
                     andere geht auf den bestätigten zurück, dann wird erneut getestet, bis ein Kern
                     übrig bleibt. Nur dieser geht zurück. Es wird nie ein Kern geraten.

        Vorwarnung:  Oft gibt es vor einem Einfrieren keinen Rechenfehler. Einen Rechenfehler kann das
                     Lastprogramm nur melden, wenn der Rechner weiterläuft und das Ergebnis geprüft wird.
                     Reicht die Spannung für einen Augenblick nicht, etwa bei einem Lastwechsel, kann der
                     ganze Rechner sofort stehen bleiben. Das Einfrieren ist dann selbst das Ergebnis.

        Temperatur:  Ab 95 °C oder mit Strg+C wird unterbrochen. Beides sagt nichts über die Werte aus;
                     das Fortsetzen wiederholt den Test.
        """;

    internal const string ExplanationFinal = """
        Endprüfung, Stabilisieren, Folgeschritte

        Schritt 2:   Sind alle Kerne fertig, laufen die CO-Werte gemeinsam 60 Minuten, denn seltene
                     Fehler zeigen sich erst in längeren Tests. Besteht die Endprüfung, ist der Lauf
                     fertig: Das Ergebnis wird gespeichert, es geht zurück ins Hauptmenü.

        Schritt 3:   Besteht sie nicht, wird stabilisiert und die Prüfung wiederholt. Wo der Absturz
                     auftrat, bestimmt die Maßnahme:
          - Lastwechsel oder Testbeginn: Taktbereich Maximum des Curve Shapers um 2 anheben, höchstens
            bis +6. Reicht das nicht, gehen alle Kerne 1 CO-Punkt zurück; Maximum bleibt.
          - Leerlauf, kurz nachdem ein Kern geweckt wurde: nur dieser Kern geht 1 CO-Punkt zurück.
          - Leerlauf ohne erkennbaren Kern: Minimum und Niedrig um 3 anheben, höchstens bis +15.
          - Volllast: alle Kerne gehen 1 CO-Punkt zurück.
          - Rechenfehler mit eindeutigem Kern: nur dieser Kern geht 1 CO-Punkt zurück.
          - Unklar oder vor dem Setzen der Werte abgestürzt: wiederholen, nichts ändern.

        Warum:       Der Curve Shaper gibt nur dem Taktbereich Spannung zurück, in dem es fehlt. Die
                     tiefen CO-Werte bleiben für alle anderen Takte erhalten. Mit Anhebung und CO
                     zusammen liegt die Spannung nie über dem Auslieferungszustand. Nimmt die CPU eine
                     Anhebung nicht an, geht stattdessen CO zurück.

        Feinschliff: Hat die Prüfung mit angehobenem Maximum bestanden, wird einmal Maximum 1 Punkt
                     tiefer geprüft. Besteht das, gilt der tiefere Wert; sonst bleibt der bestandene.

        FOLGESCHRITTE (Menüpunkt 3 an einem abgeschlossenen Lauf, beide freiwillig)
          - CO tiefer versuchen: Maximum anheben und CO aller Kerne schrittweise senken, je Stufe eine
            Endprüfung, bis eine scheitert. Der letzte bestandene Stand bleibt das Ergebnis.
          - Taktgrenze anheben: in Schritten von 25 MHz, höchstens um 200 MHz. Ein Schritt bleibt nur,
            wenn der Test besteht und der Takt messbar steigt. Danach folgt wieder eine Endprüfung.

        Ergebnis:    Nur ein Satz, der die Endprüfung bestanden hat, kommt auf das Blatt.
        """;

    internal const string ExplanationDisplay = """
        Die Anzeige während des Laufs

        Kopf:        Abschnitt, laufender Test mit Fortschritt, Temperatur und letztes Ergebnis. Oben
                     rechts wechselt jede Sekunde ein Zeichen, daneben steht die Uhrzeit. Bleibt beides
                     stehen, ist der Rechner eingefroren oder das Programm arbeitet nicht mehr.

        CO:          "CO bestätigt" ist der tiefste Wert, der einen vollen Test bestanden hat oder nach
                     der Endprüfung zurückgenommen wurde. "CO im Test" sind die Werte, die gerade gesetzt
                     sind; gelb heißt: weicht vom bestätigten Wert ab. Ab der Endprüfung stehen Curve
                     Shaper und Taktgrenze ebenso in zwei Zeilen da.

        STAND JE KERN
          - fertig: Der CO-Wert dieses Kerns steht fest. Er wird in Tests anderer Kerne weiter
            mitbelastet.
          - Grenze: Der tiefste einstellbare Wert ist erreicht, ohne dass der Kern gescheitert ist.
          - testet: Auf diesem Kern läuft gerade Last. Das heißt nicht, dass sein Wert geprüft wird.
          - bestanden: Der Kern hat seinen letzten Test mit neuem Wert bestanden. Nach einem Vortest ist
            der Wert damit noch nicht bestätigt.
          - Fehler: Ein Fehler wurde diesem Kern zugeordnet, sein Wert geht zurück.
          - idle: Der Kern hat gerade keine Last und kein neues Ergebnis.

            Vorrang hat "fertig". Ab der Endprüfung werden alle Kerne gemeinsam geprüft; dort gibt es
            nur "testet" und "idle".

        LETZTE EREIGNISSE
            Die letzten fünf Einträge: Grün bestandene Tests, Rot nicht bestandene, Gelb Rücknahmen und
            Tests ohne Ergebnis, Weiß Entscheidungen wie "Kern 5 ist fertig". Alles Ältere steht im
            Protokoll.
        """;

    internal const string ExplanationResult = """
        Ergebnis, UEFI und Bedienung

        Flüchtig:    Gesetzte Werte gelten nur im laufenden Betrieb und werden zurückgelesen. Am Ende und
                     bei Strg+C stellt das Programm sie zurück; nach dem Ausschalten gilt wieder das UEFI.
                     Dort ändert das Programm nichts.

        Dauerhaft:   Auf Dauer gilt nur, was du selbst im UEFI einträgst: CO je Kern, Curve Shaper je
                     Taktbereich und Boost Override. Satz A ist getestet. Satz B hat 2 CO-Punkte mehr
                     Reserve und ist als Ganzes nicht getestet. Die Sätze nicht mischen.

        Blatt:       Am Ende des Suchlaufs fragt ein Speicherdialog nach dem Ablageort. Das Blatt steht
                     immer auch im Laufordner; Menüpunkt 7 zeigt und speichert es erneut.

        Danach:      Mit Menüpunkt 6 nachsehen, ob die Werte aktiv sind, dann den Stabilitätstest starten
                     (Menüpunkt 5). Besteht er nicht, Satz B eintragen. Vor einem neuen Suchlauf muss CO
                     im UEFI wieder auf 0 stehen.

        MENÜPUNKTE
          - 2 Suchlauf starten: fragt Umfang, Startwerte, Taktregel, Vorprüfung, zeigt dann den Plan.
          - 3 Suchlauf fortsetzen: nach jeder Unterbrechung; Folgeschritte; früheren Lauf übernehmen.
          - 4 Lauf abschließen: beendet die CO-Suche mit dem besten bestandenen Stand.
          - 5 Stabilitätstest, 6 aktive Werte, 7 Übertragungsblatt, 8 Probelauf der Lasten,
            9 Programme prüfen: ändern nichts an der CPU.

        Abbruch:     Strg+C beendet den laufenden Test; alle Werte werden zurückgestellt. Weiter geht es
                     später mit Menüpunkt 3.

        Dateien:     Je Lauf ein Ordner unter runs; Bildschirmausgaben unter runs\menue-ausgaben. Diese
                     Erklärung steht auch als Readme.txt im Hauptordner.

        Lizenz:      GPL-3.0, Quelltext liegt bei. Hilfsprogramme: lizenzen\FREMDPROGRAMME.md.
        """;

    /// <summary>
    /// Die ganze Erklärung als Textdatei. Sie entsteht aus denselben Seiten wie Menüpunkt 1 (Befehl "readme", aufgerufen beim
    /// Bau des Pakets), damit beide nicht auseinanderlaufen. Zeilenenden wie unter Windows üblich.
    /// </summary>
    public static string ReadmeText()
    {
        var line = new string('=', 100);
        var lines = new List<string>
        {
            line, $"CoTuner {Version}", line, "",
            "CoTuner sucht für AMD Ryzen 9000 (Sockel AM5, Zen 5) je Kern den tiefsten Curve-Optimizer-Wert, der die Tests besteht,",
            "und stabilisiert das Ergebnis bei Bedarf mit dem Curve Shaper. Im UEFI ändert das Programm nichts; am Ende",
            "steht ein Blatt mit den Werten zum Eintragen.",
            "",
            "AUF EIGENE GEFAHR: Die Suche senkt Spannungen ab, bis Tests scheitern. Der Rechner kann einfrieren oder neu",
            "starten; offene Arbeit vorher speichern. Es gibt keine Gewährleistung (siehe LICENSE).",
            "",
            "START: Doppelklick auf CoTuner.exe. Windows fragt nach Administratorrechten. Passiert nichts oder schließt",
            "sich das Fenster sofort, \"CoTuner starten.cmd\" benutzen; dort steht dann, was fehlt.",
            "",
            "Dieser Text ist die Erklärung aus Menüpunkt 1. Kommandozeile, Ordner und Bau beschreibt README.md.",
            "", "INHALT", "",
        };
        for (var i = 0; i < ExplanationPages.Length; i++) lines.Add($"  {i + 1,2}  {Ui.ExplanationTitle(ExplanationPages[i])}");
        for (var i = 0; i < ExplanationPages.Length; i++)
        {
            lines.AddRange(["", "", line, $"{i + 1}  {Ui.ExplanationTitle(ExplanationPages[i])}", line]);
            lines.AddRange(ExplanationPages[i].TrimEnd().Split('\n').Skip(1).Select(l => l.TrimEnd()));
        }
        lines.AddRange(["", "", LicenseNotice]);
        return string.Join("\r\n", lines) + "\r\n";
    }

    private static int ReadmeCommand(Dictionary<string, string> opt)
    {
        // Mit Kennung am Dateianfang, damit auch ältere Windows-Programme die Umlaute richtig zeigen.
        if (opt.TryGetValue("out", out var path)) File.WriteAllText(path, ReadmeText(), new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        else Console.Write(ReadmeText());
        return 0;
    }
}
