# CoTuner 0.34.1

CoTuner sucht für einen AMD Ryzen 9000 (Sockel AM5, Zen 5) selbstständig je Kern den tiefsten Curve-Optimizer-Wert (CO),
der seine Tests besteht, prüft das Ergebnis 60 Minuten und stabilisiert es bei Bedarf über den Curve Shaper.

- **Ziel:** mehr Leistung bei stabilem System.
- **Im UEFI ändert das Programm nichts.** Am Ende steht ein Blatt mit den Werten zum Eintragen.
- **Erprobt ist es nur an einem Ryzen 9 9950X3D** (siehe [Stand der Erprobung](#stand-der-erprobung)).

> **Auf eigene Gefahr.** Die Suche senkt Spannungen ab, bis Tests scheitern. Der Rechner kann dabei einfrieren
> oder neu starten; ungespeicherte Arbeit anderer Programme geht dann verloren. Ein bestandener Lauf beweist keine
> dauerhafte Stabilität. Es gibt keine Gewährleistung (siehe `LICENSE`).

`Readme.txt` enthält die ausführliche Erklärung aus Menüpunkt 1 als Text. Diese Datei hier beschreibt Einrichtung,
Kommandozeile, Ordner und Bau.

## Inhalt

- [Voraussetzungen](#voraussetzungen)
- [Start](#start)
- [Das Menü](#das-menü)
- [So sucht das Programm](#so-sucht-das-programm)
- [Anzeige während eines Laufs](#anzeige-während-eines-laufs)
- [Ergebnis](#ergebnis)
- [Wenn etwas schiefgeht](#wenn-etwas-schiefgeht)
- [Kommandozeile](#kommandozeile)
- [Ordner](#ordner)
- [Lizenz und Weitergabe](#lizenz-und-weitergabe)
- [Selbst bauen](#selbst-bauen)
- [Stand der Erprobung](#stand-der-erprobung)

## Voraussetzungen

### Hardware

- **Prozessor:** AMD Ryzen 9000 für den Sockel AM5 (Zen 5, Granite Ridge) mit 6, 8, 12 oder 16 Kernen, mit und ohne
  3D-V-Cache, SMT ein- oder ausgeschaltet. Das Programm liest Modell und Aufbau (CCDs, Kerne je CCD, Threads je Kern)
  beim Start selbst aus dem Prozessor und richtet Lastprofil, Kernzahl und Speicherbedarf danach.
- **Alle anderen Prozessoren:** Es startet kein Lauf; das Programm meldet, was nicht passt. Das gilt auch für andere
  Zen-5-Reihen: Notebook-Prozessoren (auch Ryzen 9000HX), Ryzen AI 300, Threadripper 9000 und EPYC. Gründe stehen in
  `Quelltext\docs\ARCHITEKTUR.md`, Abschnitt "Ab 0.34.0".
- **Erprobt ist das Programm nur an einem Ryzen 9 9950X3D.** Auf den anderen Modellen ist es bisher nicht gelaufen;
  dort ist jede Funktion ungeprüft. Der Suchlauf beginnt auf jedem Modell erst, wenn die Zuordnung der Kerne durch
  Messung bestätigt ist.
- **Arbeitsspeicher:** Die Volllast belegt 512 MB je Thread (16 Kerne mit SMT: 16 GB, 6 Kerne mit SMT: 6 GB); dazu
  müssen 2 GB frei bleiben.
- **Kühlung mit Reserve:** Ab 95 °C unterbricht das Programm den Test.

### Installiert sein muss

| Was | Hinweis |
|---|---|
| Windows 64 Bit | erprobt mit Windows 11 |
| .NET Runtime 10 oder neuer, x64 | https://dotnet.microsoft.com/download |
| Treiber PawnIO | https://pawnio.eu (darüber laufen Sensoren, Curve Shaper und Taktgrenze) |

Sonst nichts. ryzen-smu-cli und y-cruncher liegen im Paket. Das Programm braucht Administratorrechte; `CoTuner.exe`
fragt beim Start danach.

- Fehlt .NET, schließt sich das Fenster von `CoTuner.exe` unter Umständen sofort. `CoTuner starten.cmd` meldet in
  diesem Fall, was fehlt.
- Fehlt PawnIO, endet jeder Lauf mit einer Meldung, bevor etwas geschrieben wird.

### Einstellungen vor einem Suchlauf (im UEFI)

| Einstellung | Nötiger Stand |
|---|---|
| Curve Optimizer | 0 auf allen Kernen. Das Programm prüft das und beginnt sonst nicht. |
| Curve Shaper | Standard (überall 0). Angenommen werden Ausgangswerte von -50 bis 0; der Lauf geht dann von diesen Werten aus. |
| Taktgrenze (Boost Override) | Standard. Einzelheiten unter der Tabelle. |
| Kerne | Alle Kerne des Prozessors aktiv (keine Kernabschaltung im UEFI). SMT darf ein- oder ausgeschaltet sein. |
| Alles Übrige (PBO-Grenzen, RAM, Kühlung) | So, wie es später bleiben soll. Das Ergebnis gilt nur dafür. |

Zur Taktgrenze: Für Endprüfung und Stabilisieren muss der gelesene Wert zwischen 4500 und 5950 MHz im 25-MHz-Raster
liegen, sonst bleibt nur der Suchlauf mit CO. Geschrieben wird die Taktgrenze nur im Folgeschritt "Taktgrenze", vom
gelesenen Wert bis 200 MHz darüber, nie über 5950 MHz.

## Start

1. ZIP entpacken (vorher in den Eigenschaften der ZIP-Datei "Zulassen" wählen, falls Windows das anbietet).
   Zielpfad ohne Sonderzeichen wählen.
2. Doppelklick auf `CoTuner.exe`. Windows fragt nach Administratorrechten.
3. Es erscheint die Startseite mit kurzer Einführung und Menü.

**Empfohlene Reihenfolge beim ersten Mal:** Menüpunkt 1 lesen, dann 9, 8 und erst danach 2. Ein voller Suchlauf dauert
viele Stunden; wie lange genau, hängt von der Zahl der Schritte und Fehler ab und wird nicht geschätzt.

`CoTuner.exe` ist nicht signiert. Windows kann beim ersten Start nachfragen (SmartScreen). Dafür muss keine
Schutzeinstellung geändert werden und keine Ausnahme im Virenschutz eingerichtet werden. Ersatzweg:
`CoTuner starten.cmd` öffnet das Menü in PowerShell (7, sonst 5.1).

## Das Menü

| Punkt | Inhalt | Wirkung auf die CPU |
|:---:|---|:---:|
| 1 | Erklärung auf zehn Seiten | keine |
| 2 | Suchlauf starten | **schreibt** |
| 3 | Unterbrochenen Suchlauf fortsetzen, Folgeschritte, alten Lauf übernehmen | **schreibt** |
| 4 | Lauf abschließen | **schreibt** |
| 5 | Stabilitätstest der im UEFI eingetragenen Werte | keine |
| 6 | Aktive Werte je CCD anzeigen und vergleichen | keine |
| 7 | Letztes Übertragungsblatt anzeigen und speichern | keine |
| 8 | Probelauf der Lasten, rund 9 Minuten | keine |
| 9 | Mitgelieferte Programme gegen ihre Prüfsummen prüfen | keine |

Die Punkte im Einzelnen:

- **1, Erklärung:** Voraussetzungen, was verändert wird und warum, CO-Suche, Ablauf eines Tests, Volllast, Teillast,
  wechselnde Last und Leerlauf, die Tests von y-cruncher, Einfrieren und Neustart, Endprüfung mit Stabilisieren und
  Folgeschritte, Laufanzeige, Ergebnis und Bedienung.
- **2, Suchlauf starten:** fragt Umfang, CO-Startwert je CCD, Taktregel und Vorprüfung bei CO 0, zeigt den Plan und
  startet nach Bestätigung. "ja" ist vorbelegt, die Eingabetaste genügt.
- **3, Fortsetzen:**
  - Unterbrochenen Suchlauf fortsetzen, zum Beispiel nach einem Einfrieren (Bestätigung wie Punkt 2).
  - An einem abgeschlossenen Lauf: Folgeschritte "CO tiefer versuchen" und "Taktgrenze anheben".
  - Lauf einer Version bis 0.29: CO-Ergebnis in einen neuen Lauf übernehmen, der alte Ordner bleibt unverändert.
- **4, Lauf abschließen:** CO-Suche eines unterbrochenen Laufs beenden, wenn weitere Absenkungen nur noch Freezes und
  kaum Takt bringen. Zeigt die Werte je Kern und startet erst nach "ja".
- **6, Aktive Werte:** Vergleich mit Satz A und Satz B des letzten Ergebnisses; Abweichungen sind gelb.
- **7, Übertragungsblatt:** mit `s` an einem Ort nach Wahl speichern.
- **8, Probelauf:** danach Takt je Kern unter schwerer und leichter Last und Höchsttemperatur.

### Bedienung und Fenster

- Jeder Menüpunkt öffnet eine eigene Ansicht auf geleertem Fenster, mit Titel, kurzer Erklärung und einer Zeile der
  möglichen Eingaben.
- Die Taste Esc führt überall zurück, auch mitten in einer Eingabe; eine ungültige Eingabe wird gemeldet und neu
  abgefragt.
- Bei jeder Rückkehr ins Hauptmenü wird das Fenster samt Verlauf geleert und neu aufgebaut.
- Vorher wartet das Programm auf die Eingabetaste und zeigt den Pfad der Datei, in der die Ausgabe des Menüpunkts
  vollständig steht: `runs\menue-ausgaben\<Zeit>-<Punkt>.txt`. Diese Datei bitte mitgeben, wenn ein Fehler gemeldet
  werden soll.
- Das Fenster sollte mindestens 102 Zeichen breit und 36 Zeilen hoch sein; das Programm versucht, es so einzustellen.

| Farbe | Bedeutung |
|---|---|
| Gelb | schreibt auf die CPU, Hinweis oder selbst vorzunehmende Einstellung |
| Grün | ändert nichts oder bestanden |
| Rot | Fehler |
| Blau | Überschrift oder nötige Software |
| Weiß | hervorgehoben |

Jede Zeile sagt dasselbe auch ohne Farbe. Abschalten: Umgebungsvariable `NO_COLOR` setzen.

## So sucht das Programm

Der Ablauf in vier Schritten:

| Schritt | Was geschieht | Wann |
|:---:|---|---|
| 1 | **CO-Suche:** je Kern den tiefsten Wert finden | immer |
| 2 | **Endprüfung:** alle Werte gemeinsam 60 Minuten | immer |
| 3 | **Stabilisieren** über Curve Shaper oder CO | nur wenn die Endprüfung nicht besteht |
| 4 | **Folgeschritte:** CO tiefer versuchen, Taktgrenze anheben | freiwillig |

### Schritt 1: CO-Suche

**Vorprüfung bei CO 0 (auf Wunsch).** Vor allem anderen laufen 10 Minuten Lastwechsel und Leerlauf, ohne Schreibzugriff.
Besteht die Vorprüfung nicht, beginnt der Lauf nicht: Die Ursache liegt dann nicht am Curve Optimizer.

**Ablauf einer Runde**

1. Start mit deinem Wert je CCD. Nach jeder bestandenen Runde sinken alle noch offenen Kerne um 2 Punkte.
2. Vortest: Vor dem Test der Runde wird jeder abgesenkte Kern einzeln rund 2 Minuten vorgetestet, alle anderen stehen
   dabei auf ihrem bestätigten Wert. Der Vortest weckt den geprüften Kern am Ende mehrmals aus dem Leerlauf.
   - Friert der Rechner im Vortest ein, steht der Auslöser fest.
   - Ein bestandener Vortest bestätigt nichts: Jeder Wert gilt erst, wenn er den Test der Runde bestanden hat.
3. Test der Runde: Ein voller Test der CO-Suche dauert 12 Minuten: 2 Aufwärmen, 8 Lastwechsel, 2 Volllast.

**Wenn der Test der Runde scheitert**

- Der Auslöser wird gesucht; nur dieser Kern geht 1 Punkt zurück.
- Dieser Zwischenwert wurde noch nie getestet und gilt erst, wenn er selbst besteht. Scheitert er auch, gilt der letzte
  bestandene Wert.
- Die anderen Kerne sinken weiter.

**Abstürze**

- Die Zahl der Abstürze beendet den Lauf nicht.
- Stürzt der Rechner ab, bevor die Testwerte bestätigt gesetzt sind, gibt es kein Ergebnis und der Test läuft erneut;
  erst der dritte solche Absturz in Folge mit denselben Werten zählt als Fehler.

**Häufung von Abstürzen am selben Übergang**

- Im Lastwechsel beginnen die Kernpaare in jedem Test mit einem anderen Paar.
- Nach einem Absturz dort steht die Stelle (Stufe, Kerne, Last oder Pause) in `absturzstellen.jsonl` im Laufordner.
- Liegen mindestens 3 von 3 oder 4 der letzten 5 Abstürze am selben Übergang (die Last auf einem Kernpaar endet, die auf
  dem nächsten beginnt), läuft dieser Übergang künftig zuerst und dreimal: erst das eine Paar, direkt danach das andere,
  mit ihren Rechenverfahren und ihrer Pause. Ein instabiler Wert fällt so früher auf.
- Der volle Test bleibt vollständig. Ohne Häufung ändert sich nichts.

**Taktregel.** Beim Start und bei jedem Fortsetzen fragt das Menü, was geschehen soll, wenn kein Taktgewinn mehr messbar
ist:

| Wahl | Verhalten | Folge |
|---|---|---|
| "weitersuchen" (Vorgabe) | Jeder Kern sinkt bis zu seiner Fehlergrenze. | effizienter (weniger Spannung), kostet aber mehr Einfrieren und Zeit |
| "aufhören" | Ein Kern sinkt nicht weiter, sobald der Takt über zwei Runden nicht mehr messbar steigt. | kürzer und lässt mehr Reserve |

Ein Wechsel auf "weitersuchen" nimmt nur die Kerne wieder auf, die wegen fehlenden Taktgewinns beendet waren. Die
Taktgrenze steigt in beiden Fällen nur bei messbarem Taktgewinn.

**Vorzeitig abschließen.** Über Menüpunkt 4 lässt sich die CO-Suche auch vorzeitig abschließen: Übernommen wird der beste
Stand, der als Ganzes einen Test bestanden hat; die Ansicht zeigt die Werte je Kern vor dem Start. Danach folgt die
Endprüfung.

### Schritt 2: Endprüfung

Alle Werte gemeinsam 60 Minuten:

| Teil | Dauer |
|---|---|
| Aufwärmen | 3 Minuten |
| Lastwechsel | 30 Minuten |
| Leerlauf mit kurzem Aufwecken einzelner Kerne | 15 Minuten |
| Volllast | 12 Minuten |

Besteht sie, ist der Lauf fertig und das Blatt wird geschrieben.

### Schritt 3: Stabilisieren

Nur wenn die Endprüfung nicht besteht; danach läuft sie erneut.

| Fehlerbild | Reaktion |
|---|---|
| Absturz im Lastwechsel oder beim Aufwärmen | Taktbereich Maximum des Curve Shapers um 2 anheben, höchstens bis +6. Reicht das nicht, gehen alle Kerne 1 CO-Punkt zurück; Maximum bleibt. |
| Einfrieren im Leerlauf, kurz nachdem ein Kern geweckt wurde | Nur dieser Kern geht 1 CO-Punkt zurück. |
| Einfrieren im Leerlauf ohne erkennbaren Kern | Minimum und Niedrig um 3 anheben, höchstens bis +15. |
| Absturz unter Volllast | Alle Kerne gehen 1 CO-Punkt zurück. |
| Rechenfehler mit eindeutigem Kern | Nur dieser Kern geht 1 CO-Punkt zurück. |
| Unklares Ergebnis | Wiederholung, nichts ändert sich. |

Dabei gilt:

- Curve Shaper plus CO bleibt bei jedem Kern höchstens 0 (kein Kern über Werksspannung, unter der Annahme, dass sich
  beide Werte addieren).
- Nimmt die CPU eine Anhebung nicht an, geht stattdessen CO zurück.
- Hat die Endprüfung mit angehobenem Maximum bestanden, wird einmal Maximum 1 Punkt tiefer geprüft.
- Der Curve Shaper wird nicht mehr abgesenkt; alle drei Temperaturstufen erhalten denselben Wert.

### Schritt 4: Folgeschritte

Freiwillig, über Menüpunkt 3 an einem abgeschlossenen Lauf:

- **"CO tiefer versuchen":** Maximum anheben und CO aller Kerne schrittweise senken, je Stufe eine Endprüfung, bis eine
  scheitert. Der letzte bestandene Stand bleibt das Ergebnis.
- **"Taktgrenze anheben":** in Schritten von 25 MHz, nur wenn stabil und messbar mehr Takt; danach wieder eine
  Endprüfung. Besteht sie nicht, gilt wieder das letzte bestandene Ergebnis.

## Anzeige während eines Laufs

Während Suchlauf, Stabilitätstest und Probelauf zeigt das Fenster eine feste Anzeige, die sich an Ort und Stelle
aktualisiert:

- Abschnitt, laufender Test mit Fortschritt, Temperatur
- je Kern der bestätigte und der gerade getestete CO-Wert, Takt und Last
- die letzten Meldungen

Oben rechts stehen ein Zeichen, das jede Sekunde wechselt, und die Uhrzeit mit Sekunden: **Bleiben beide stehen,
arbeitet das Programm nicht mehr oder der Rechner ist eingefroren.** Das vollständige Protokoll steht in der Mitschrift.

Danach folgt eine Ergebnisansicht. Endet ein Suchlauf vorzeitig, zeigt sie je Kern den zuletzt bestätigten CO-Wert und
welche Kerne Fehler hatten.

## Ergebnis

Jeder Lauf legt einen Ordner unter `runs\` an. Am Ende eines Suchlaufs stehen dort unter anderem:

- `uebertragung-uefi.txt`: die Werte zum Eintragen, Satz A (Suchergebnis) und Satz B (mit 2 Punkten Reserve).
- Bericht und Fehlerübersicht: welcher Test in welchem Teil woran gescheitert ist.

Nach einem Suchlauf mit Ergebnis öffnet sich zusätzlich ein Speicherdialog, damit das Blatt an einem leicht
auffindbaren Ort liegt. Er erscheint erst, wenn der Lauf beendet ist und alle Werte zurückgestellt sind. Abbrechen
schadet nicht: Das Blatt steht im Laufordner, und Menüpunkt 7 bietet das Speichern jederzeit wieder an.

Das Programm stellt am Ende alle Werte zurück. Dauerhaft wird nur, was im UEFI eingetragen wird. Danach
empfiehlt sich der Stabilitätstest (Menüpunkt 5).

## Wenn etwas schiefgeht

- **Der Rechner friert während der Suche ein:** aus- und einschalten, CoTuner starten, Menüpunkt 3. Der unterbrochene
  Test gilt als nicht bestanden.
- **Die Prüfung der Kernzuordnung meldet am Anfang "nicht bestätigt":** Die Suche beginnt nicht, und ein solcher Lauf
  lässt sich auch nicht fortsetzen. Dann bitte den Laufordner aufheben und einen neuen Suchlauf starten.

## Kommandozeile

Alle Funktionen gibt es als einzelne Befehle, in PowerShell im Hauptordner:

```powershell
.\cotuner.cmd help          # alle Befehle und Optionen
.\cotuner.cmd tools         # Hilfsprogramme gegen das Manifest prüfen; startet nichts
.\cotuner.cmd tune --start-ccd0 -20 --start-ccd1 -20            # zeigt nur den Plan
.\cotuner.cmd tune --start-ccd0 -20 --start-ccd1 -20 --start ja # startet
.\cotuner.cmd zuordnung-pruefen --dir runs\tune-<Zeit>          # rechnet die Kernzuordnung eines Laufs nach; liest nur
.\cotuner.cmd ui-demo --ansicht test                            # zeigt eine Ansicht mit künstlichen Werten
.\cotuner.cmd dry-run --scenario Quelltext\scenarios\beispiel-16-kerne.json --seed 1 --out lauf1   # Simulation
```

Befehle, die etwas starten oder schreiben, zeigen ohne `--start ja` nur ihren Plan.

## Ordner

```
CoTuner-<version>\
  CoTuner.exe             Start per Doppelklick (Menü)
  CoTuner starten.cmd     Ersatzweg: Menü in PowerShell
  cotuner.cmd             einzelne Befehle auf der Kommandozeile
  Readme.txt              Erklärung aus Menüpunkt 1 als Text
  README.md               diese Datei
  LICENSE                 Lizenz von CoTuner: GPL-3.0
  app\                    fertiges Programm samt Bibliotheken
  lizenzen\               Lizenzübersicht und Lizenztexte
  ryzen-smu-cli\          Hilfsprogramm, unverändert bis auf drei weggelassene WinIo-Dateien
  y-cruncher\             Hilfsprogramm, unverändert
  tools-manifest.json     Quelle, Version und SHA-256 jeder Datei der Hilfsprogramme
  Quelltext\              Quelltext, Tests, Architektur (docs\ARCHITEKTUR.md), Bauskript
```

## Lizenz und Weitergabe

Copyright (C) 2026 mi271. CoTuner ist freie Software: Es darf unter den Bedingungen der GNU General Public
License, Version 3 oder (nach Wahl) jeder späteren Version, verwendet, verändert und weitergegeben werden. Es
gibt keine Gewährleistung. Der Lizenztext steht in `LICENSE`, der vollständige Quelltext im Ordner `Quelltext`.

Die mitgelieferten Hilfsprogramme haben eigene Lizenzen, die von der GPL nicht berührt werden:

| Programm | Lizenz |
|---|---|
| y-cruncher | darf kostenlos weitergegeben und nur nicht kommerziell genutzt werden |
| ryzen-smu-cli | GPL-3.0; die WinIo-Dateien des Originals liegen seit 0.34.1 nicht mehr bei |
| InpOut (`inpoutx64.dll` im Ordner ryzen-smu-cli) | MIT-artig, Weitergabe frei |

Einzelheiten und offene Punkte stehen in `lizenzen\FREMDPROGRAMME.md`. Vor einer öffentlichen Weitergabe bitte diese
Datei lesen.

## Selbst bauen

Linux oder WSL mit .NET SDK 10 und python3, im Ordner `Quelltext`:

```sh
dotnet test tests/CoTuner.Tests -c Release
sh paket-bauen.sh
```

Das Skript schreibt `app\` und `CoTuner.exe` im Hauptordner neu. Ein Bau direkt unter Windows ist nicht erprobt.

## Stand der Erprobung

- Die Testsuite prüft die Logik gegen eine nachgebildete CPU.
- Auf Hardware ist das Programm nur an einem einzelnen Ryzen 9 9950X3D erprobt; die übrigen unterstützten Modelle (6, 8
  und 12 Kerne, ein CCD, SMT aus) kennt bisher nur die Testsuite.
- Auf dem 9950X3D ist die CO-Suche über alle 16 Kerne gelaufen (mit Versionen bis 0.33.0), auch über viele Abstürze
  hinweg fortgesetzt, und die Endprüfung hat mit angehobenem Taktbereich Maximum bestanden.
- Die CO-Suche stammte dabei aus einer früheren Version und wurde übernommen; ein Suchlauf, der von Anfang bis Ende mit
  dem jetzigen Verfahren läuft, steht noch aus.
- Was im Einzelnen offen ist, steht in `Quelltext\docs\ARCHITEKTUR.md`, Abschnitt 9.
