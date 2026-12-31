namespace CoTuner.Cli;

public static partial class Program
{
    /// <summary>
    /// Seiten der Erklärung (Menüpunkt 1): je Thema, was geschieht, wie und warum, für Leser ohne Vorwissen. Jede Seite passt in ein
    /// Fenster. Erste Zeile = Titel; die übrige Gliederung bestimmt die Farben (<see cref="Ui.ExplanationLines"/>). Die Texte
    /// beschreiben das Suchverfahren: Wer es ändert, passt sie mit an.
    /// </summary>
    public static readonly string[] ExplanationPages =
        [Requirements, ExplanationBasics, ExplanationSearch, ExplanationTests, ExplanationFailures, ExplanationFinal, ExplanationDisplay, ExplanationResult];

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
          - Taktgrenze (Boost Override): Standard. Für Endprüfung und Stabilisieren muss der gelesene
            Wert zwischen 5750 und 5950 MHz liegen, sonst bleibt nur der Suchlauf mit CO.
          - SMT eingeschaltet, alle 16 Kerne aktiv (Windows zeigt 32 logische Prozessoren).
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
          Gebaut für den AMD Ryzen 9 9950X3D: 16 Kerne mit SMT in zwei CCDs. Curve Shaper und
          Taktgrenze nur auf Ryzen 9000 (Granite Ridge). Die Volllast belegt 16 GB Arbeitsspeicher.
          Auf anderen Prozessoren startet kein Lauf; das Programm meldet dann, was nicht passt.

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

        Aufwärmen:   Jeder volle Test beginnt mit 2 bis 3 Minuten Volllast, damit der Prozessor warm ist.

        Wechsel:     Der größte Teil sind Lastwechsel, weil die meisten Abstürze dort auftreten. Je zwei
                     Kerne, einer aus jedem CCD, laufen 12 Sekunden unter schwerer Last, danach unter
                     leichter Last mit höherem Takt; jeder Test beginnt mit einem anderen Paar. Es folgen
                     Treppen von 1 bis 16 Kernen und Sprünge zwischen Leerlauf, Teillast und Volllast.
                     Nach einem Absturz steht die Stelle in der Datei absturzstellen.jsonl im Laufordner.

        Häufung:     Folgen mindestens 3 von 3 oder 4 der letzten 5 Abstürze auf die Last desselben
                     Kernpaars, läuft dieses Paar künftig zuerst und dreimal. Ein instabiler Wert fällt
                     so früher auf. Der Rest des Tests bleibt; ohne Häufung ändert sich nichts.

        Leerlauf:    Die Endprüfung hat danach eine Leerlaufphase, in der alle 15 Sekunden ein Kern kurz
                     geweckt wird. Welcher Kern geweckt wird, steht vorher auf dem Datenträger.

        Volllast:    Am Ende rechnen alle Kerne gleichzeitig; das liefert auch den Volllast-Takt.

        Dauer:       Voller Test der CO-Suche 12 Minuten: 2 Aufwärmen, 8 Lastwechsel, 2 Volllast.
                     Endprüfung 60 Minuten: 3 Aufwärmen, 30 Lastwechsel, 15 Leerlauf, 12 Volllast.

        Bestanden:   Nur ohne Rechenfehler, Absturz, Hänger und WHEA-Fehler und mit vollständigem
                     Protokoll. Unklares gilt nie als bestanden; dann pausiert der Lauf ohne Änderung.

        Grenze:      Ein bestandener Lauf beweist keine dauerhafte Stabilität. Er zeigt nur, dass diese
                     Tests in dieser Zeit fehlerfrei liefen.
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
                     sind; gelb heißt: weicht vom bestätigten Wert ab.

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

        Flüchtig:    Alles, was das Programm setzt, gilt nur im laufenden Betrieb. Jeder Wert wird nach
                     dem Setzen zurückgelesen. Am Ende und bei Strg+C stellt es alle Werte zurück. Nach
                     dem Ausschalten gelten wieder die Werte aus dem UEFI. Dort ändert das Programm
                     nichts.

        Dauerhaft:   Auf Dauer gilt nur, was du selbst im UEFI einträgst. Menüpunkt 7 zeigt das Blatt: CO
                     je Kern, Curve Shaper je Taktbereich und Boost Override. Satz A ist das getestete
                     Ergebnis. Satz B hat 2 Punkte mehr Reserve und ist als Ganzes nicht getestet. Die
                     Sätze nicht mischen.

        Danach:      Nach dem Eintragen den Stabilitätstest starten (Menüpunkt 5). Er prüft, was im UEFI
                     steht, und ändert nichts. Besteht er nicht, Satz B eintragen. Vor einem neuen
                     Suchlauf muss CO im UEFI wieder auf 0 stehen.

        MENÜPUNKTE
          - 2 Suchlauf starten: fragt Umfang, Startwerte, Taktregel, Vorprüfung, zeigt dann den Plan.
          - 3 Suchlauf fortsetzen: nach jeder Unterbrechung; Folgeschritte; früheren Lauf übernehmen.
          - 4 Lauf abschließen: beendet die CO-Suche mit dem besten bestandenen Stand.
          - 5 Stabilitätstest, 6 aktive Werte lesen, 7 Übertragungsblatt.
          - 8 Probelauf der Lasten ohne Änderung an der CPU, 9 Programme gegen ihre Prüfsummen prüfen.

        Abbruch:     Strg+C beendet den laufenden Test; alle Werte werden zurückgestellt. Weiter geht es
                     später mit Menüpunkt 3.

        Dateien:     Jeder Lauf hat einen Ordner unter runs, mit Protokollen und dem Blatt
                     uebertragung-uefi.txt. Bildschirmausgaben liegen unter runs\menue-ausgaben.

        Lizenz:      Freie Software unter GPL-3.0, Quelltext im Ordner Quelltext. Lizenzen der
                     Hilfsprogramme: lizenzen\FREMDPROGRAMME.md.
        """;
}
