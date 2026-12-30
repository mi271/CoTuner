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
          - Curve Shaper: Standard (überall 0). Angenommen werden Ausgangswerte von -50 bis 0; die
            Suche geht dann von diesen Werten aus, und das Ergebnis gilt nur zusammen mit ihnen.
          - Taktgrenze (Boost Override): Standard. Für Curve Shaper und Taktgrenze muss der gelesene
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
                     Maximum. Damit lässt sich dort nachbessern, wo ein einziger CO-Wert für alle Takte
                     zu grob ist.

        Takt:        Taktgrenze (Boost Override). Der höchste Takt, den der Prozessor von sich aus
                     anstrebt. Mehr Spielraum bringt nur etwas, wenn ein Kern die bisherige Grenze auch
                     erreicht.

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

        Vorlauf:     Das Programm liest zuerst alle Werte und prüft die Voraussetzungen. Dann folgt die
                     Kernzuordnung: Jeder Kern wird einzeln belastet, mit CO 0, mit einem Prüfwert und
                     wieder mit CO 0. Ändert sich der Takt genau dieses Kerns, ist bewiesen, dass "Kern
                     5" beim Setzen und beim Belasten derselbe Kern ist. Sonst beginnt die Suche nicht.
                     Danach wird dieselbe Taktmessung mehrmals wiederholt. Ihre Streuung legt fest, ab
                     wann ein Taktgewinn als messbar gilt.

        Schritte:    Die Suche beginnt mit deinem Startwert je CCD. Besteht eine Runde, sinken alle noch
                     offenen Kerne um 2 Punkte. Scheitert ein Kern, wird auch der übersprungene Wert
                     dazwischen getestet. Besteht er, gilt er; sonst gilt der letzte bestandene Wert.
                     Dieser Kern ist damit fertig, die anderen sinken weiter. 2er-Schritte kommen
                     schneller an die Grenze, der Zwischenwert erhält die Genauigkeit.

        Vortest:     Vor jeder Runde wird jeder abgesenkte Kern einzeln rund 2 Minuten geprüft, alle
                     anderen stehen auf bestätigten Werten. Friert der Rechner dabei ein, ist der
                     Auslöser sofort bekannt. Ist nur ein Kern abgesenkt, entfällt der Vortest, weil der
                     volle Test dann dasselbe zeigt.

        Voller Test: Danach laufen alle neuen Werte gemeinsam 12 Minuten. Nur dieser Test bestätigt einen
                     Wert, denn stabil sein müssen die Kerne zusammen, nicht nur jeder für sich.

        Taktregel:   Du wählst beim Start und bei jedem Fortsetzen, was ohne messbaren Taktgewinn
                     geschieht. "weitersuchen": bis zur Fehlergrenze, spart am meisten Spannung, kostet
                     aber mehr Einfrieren und Zeit. "aufhören": Der Kern oder Taktbereich sinkt nicht
                     weiter, das ist kürzer und lässt Reserve.

        Abkürzen:    Menüpunkt 4 beendet die CO-Suche vorzeitig. Übernommen wird der beste Stand, der als
                     Ganzes einen Test bestanden hat. Danach geht es normal weiter mit der Endprüfung.
        """;

    internal const string ExplanationTests = """
        Wie ein Test abläuft

        Warum so:    Ein Kern kann unter Dauerlast stabil sein und trotzdem einfrieren, wenn die Last
                     plötzlich steigt oder fällt: Spannung und Takt müssen dann schnell folgen. Bei wenig
                     Last taktet er außerdem höher als unter Volllast. Ein Test muss deshalb viele
                     Zustände und vor allem die Übergänge dazwischen durchlaufen.

        Volllast:    Die erste Hälfte des vollen Tests: alle Kerne rechnen gleichzeitig. Das prüft Wärme
                     und hohen Strom bei eher niedrigem Takt.

        Wechsel:     Die zweite Hälfte sind Lastwechsel. Je zwei Kerne, einer aus jedem CCD, laufen 12
                     Sekunden unter schwerer Last, danach alle Paare unter leichter Last mit höherem
                     Takt. Daraus stammt auch die Taktmessung. Es folgen Treppen von 1 bis 16 Kernen und
                     zurück sowie Sprünge zwischen Leerlauf, Teillast und Volllast.

        Leerlauf:    Ab dem Curve Shaper endet jeder Test mit einer Leerlaufphase, in der alle 15
                     Sekunden ein Kern kurz geweckt wird. Das deckt Einfrieren bei sehr niedriger
                     Spannung auf.

        Bestanden:   Nur ohne Rechenfehler, Absturz, Hänger und WHEA-Fehler und nur mit vollständigem
                     Protokoll. Unklares gilt nie als bestanden.

        Hänger:      Reagiert in der CO-Suche das Lastprogramm nicht mehr, wird der Test einmal
                     wiederholt. Hängt er wieder, folgt ein Gegentest mit bestätigten Werten. Besteht
                     dieser, gilt der neue Wert als instabil. Bleibt die Ursache unklar, ändert sich
                     kein Wert: Der Lauf pausiert, nennt den Grund und geht mit Menüpunkt 3 weiter.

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
        Endprüfung, Curve Shaper, Taktgrenze

        Endprüfung:  Sind alle Kerne fertig, laufen die CO-Werte gemeinsam 60 Minuten, denn seltene
                     Fehler zeigen sich erst in längeren Tests. Sie kommt vor dem Curve Shaper, weil
                     dieser alle Kerne zugleich verändert: Nur auf einem geprüften Stand ist ein späterer
                     Fehler dem Curve Shaper zuzuordnen.

        Rücknahme:   Besteht sie nicht, geht der betroffene Kern einen Punkt zurück. Nennt der Fehler
                     keinen Kern, etwa bei einem Einfrieren, gehen alle abgesenkten Kerne einen Punkt
                     zurück. Jeden einzeln über 60 Minuten zu prüfen, würde den Lauf sehr verlängern. Das
                     wiederholt sich, bis die Prüfung besteht, notfalls bis CO 0.

        Shaper:      Zuerst ein Eingangstest, bei einem Fehler mit derselben Rücknahme. Dann sinken
                     Mittel, Hoch und Maximum nacheinander: erst 1 Punkt, danach 2er-Schritte, bei einem
                     Fehler wird der Wert dazwischen geprüft.
                     Minimum und Niedrig sinken nicht, weil dort kein Taktgewinn messbar wäre und das
                     Risiko im Leerlauf stiege.

        Anhebung:    Ist ein Kern in der CO-Suche an einem Einfrieren gescheitert, wird probeweise zuerst
                     Minimum und Niedrig, dann Maximum um bis zu 3 Punkte angehoben und der tiefere
                     CO-Wert erneut getestet. Friert der Rechner im Leerlauf ein, steigen Minimum und
                     Niedrig; reicht das nicht, geht CO auf allen Kernen einen Punkt zurück.

        Takt:        Die Taktgrenze steigt in Schritten von 25 MHz, höchstens um 200 MHz. Ein Schritt
                     bleibt nur, wenn der Test besteht und der Takt messbar steigt.

        Schluss:     Die Schlussprüfung testet 60 Minuten alles zusammen. Besteht sie nicht, geht es in
                     umgekehrter Reihenfolge zurück: Taktgrenze, Curve Shaper, zuletzt CO, je Schritt mit
                     neuer Prüfung. Nur ein bestandener Satz kommt als Ergebnis auf das Blatt.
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

            Vorrang hat "fertig". Ab dem Curve Shaper werden alle Kerne gemeinsam geprüft; dort gibt es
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
          - 2 Suchlauf starten: fragt Umfang, Startwerte und Taktregel, zeigt dann den Plan.
          - 3 Suchlauf fortsetzen: nach Einfrieren, Neustart, Strg+C oder Temperaturgrenze.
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
