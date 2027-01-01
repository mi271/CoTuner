# Lizenzen im Paket

Stand 01.01.2027 (CoTuner 0.34.1). Diese Übersicht beruht auf den Lizenztexten, die im Paket oder im jeweiligen Repository liegen.
Sie ist keine Rechtsberatung. Unklare Punkte stehen am Ende.

## CoTuner selbst

Copyright (C) 2026 mi271. CoTuner ist freie Software unter der GNU General Public License, Version 3 oder (nach
Wahl) jeder späteren Version. Der Text steht in der Datei `LICENSE` im Hauptordner. Es gibt keine Gewährleistung.
Der vollständige Quelltext samt Tests und Bauanleitung liegt im Ordner `Quelltext`.

Die GPL gilt für CoTuner (Ordner `app`, `Quelltext`, Startdateien, Dokumente). Die Hilfsprogramme in den Ordnern
`ryzen-smu-cli` und `y-cruncher` sind eigenständige Programme anderer Urheber. CoTuner startet sie als getrennte
Prozesse und bindet sie nicht ein. Für sie gelten ausschließlich ihre eigenen Lizenzen.

## Mitgelieferte Hilfsprogramme

| Ordner | Programm | Urheber | Lizenz | Belegt durch |
|---|---|---|---|---|
| `y-cruncher\` | y-cruncher 0.8.7 Build 9547 | Alexander J. Yee | eigene Lizenz, kein Open Source | `y-cruncher\Read Me.txt`, Abschnitt "License" |
| `ryzen-smu-cli\` | ryzen-smu-cli 0.1.5.0-sp00n | rawhide-kobayashi, angepasst von sp00n | GPL-3.0 | Datei `LICENSE` im Repository, Stand des gebauten Commits |
| `ryzen-smu-cli\` | InpOut (`inpoutx64.dll`) | Phil Gibbons, logix4u.net | MIT-artig | `ryzen-smu-cli\InpOut.LICENSE.txt` |

### y-cruncher

Wortlaut aus `Read Me.txt`: "You may mirror and distribute this software free of charge for any purpose. You may use
this software free of charge for any non-commercial purpose. You may also use this software for any academic purpose
(including technology reviews), even if they are commercial." Für kommerzielle Nutzung verweist der Text an den
Entwickler. Der Text behält sich Änderungen vor und nennt als maßgebliche Fassung
www.numberworld.org/y-cruncher/license.html.

Folge: Kostenlose Weitergabe ist erlaubt. Wer CoTuner kommerziell einsetzen will, darf das mit CoTuner (GPL), braucht
für y-cruncher aber eine eigene Erlaubnis des Entwicklers. Der Ordner ist vollständig und unverändert.

### ryzen-smu-cli

- Quelle der Dateien: https://github.com/sp00n/CoreCycler, Tag v0.11.0.3, Ordner `tools/ryzen-smu-cli`. Die
  vorhandenen Dateien sind unverändert; drei Dateien des Originals fehlen seit 0.34.1, siehe "Weggelassen: WinIo".
- Quelltext: https://github.com/sp00n/ryzen-smu-cli, Commit 4eef23b4093fa8f27a2f6c12dee24fb3bddf30e5 (steht so in
  der Versionsangabe der Datei). Ursprung: https://github.com/rawhide-kobayashi/ryzen-smu-cli. Beide Repositories
  enthalten als `LICENSE` die GPL-3.0 (am 29.12.2026 abgerufen). Derselbe Text liegt hier als `LICENSE` im Hauptordner.
- Im Ordner selbst liegt kein Lizenztext für das Programm. Damit die GPL-Pflicht zur Mitgabe des Quelltexts erfüllbar
  ist, liegt der Quelltext dieses Commits unverändert bei: `lizenzen\ryzen-smu-cli-quelltext-4eef23b.zip`
  (Archiv von GitHub). Er verweist als Git-Untermodul auf ZenStates-Core (GPL-3.0); dieses Untermodul ist in dem
  Archiv nicht enthalten, siehe "Unklare Punkte".

### Weggelassen: WinIo (seit 0.34.1)

Das Original enthält zusätzlich `WinIo32.dll`, `WinIo32.sys` und `WinIo32.LICENSE.txt` (WinIo, Yariv Kaplan). Diese
drei Dateien liegen seit CoTuner 0.34.1 nicht mehr bei. `tools-manifest.json` nennt sie unter `Removed`.

- Grund: Die WinIo-Lizenz erlaubt die Weitergabe nur als Teil einer eigenen Anwendung und verlangt unter 1.a (iii)
  "you will not permit further redistribution of the Redistributable Code" sowie unter (iv) eine Freistellung des
  Autors. Das verträgt sich nicht mit einem Paket, das jeder weitergeben darf.
- Folge für die Funktion: keine. Beide Dateien sind 32-Bit-Dateien (PE32, i386). `ryzen-smu-cli.exe` ist ein
  64-Bit-Programm (PE32+, x64) und kann sie nicht laden; ein 64-Bit-Windows lädt auch keinen 32-Bit-Treiber. Der
  Quelltext von ZenStates-Core wählt `WinIo32.dll` nur, wenn kein 64-Bit-System vorliegt, sonst `inpoutx64.dll`
  (`IOModule.cs`, in neueren Ständen `Drivers/IODriver.cs`).
- Belegt durch Dateityp und Quelltext. Ein Lauf ohne die Dateien unter Windows ist für 0.34.1 noch nicht bestätigt.
- Wer den Ordner wieder vollständig haben will, findet die Dateien in der oben genannten Quelle.

## Nicht mehr im Paket: CoreCycler

CoreCycler (sp00n, CC BY-NC-SA 4.0) war bis 0.20.0 als Ordner enthalten und ist seit 0.20.1 entfernt, weil CoTuner
es nicht benutzt. Aus dem Projekt stammen weiterhin:

- die Dateien der Ordner `ryzen-smu-cli` und `y-cruncher` (dort mitgeliefert, eigene Lizenzen siehe oben);
- Wissen aus Anleitung und Skript, im Quelltext an der jeweiligen Stelle genannt: der Aufbau der
  y-cruncher-Konfigurationsdatei für den Stresstest, das Fehlerbild "Exception Encountered", der direkte Start der
  Binary und der Hinweis, dass alte Binaries wenig Wärme erzeugen. Code aus dem Skript wurde nicht übernommen.

## Bibliotheken im Ordner app

Siehe `FREMDBIBLIOTHEKEN.md`: LibreHardwareMonitorLib und Begleitpakete (MPL-2.0 und andere), ZenStates-Core
(GPL-3.0, Quelltext unter `Quelltext\third_party\ZenStates-Core`).

Der Treiber PawnIO gehört nicht zum Paket und wird nicht mitgeliefert.

## Unklare Punkte

1. **ZenStates-Core in ryzen-smu-cli.** Der beigelegte Quelltext von ryzen-smu-cli (Commit 4eef23b) verweist als
   Git-Untermodul auf ZenStates-Core, Commit 878e742980b7e0c92b16612fc3702694ce7d3b38 (10.01.2025). Dieser Stand
   kennt PawnIO noch nicht, die mitgelieferte `ryzen-smu-cli.dll` enthält aber PawnIO-Aufrufe. Sie wurde also mit
   einem neueren, nicht dokumentierten Stand von ZenStates-Core gebaut. Der genaue Quelltext zu dieser Datei liegt
   deshalb nicht bei; im Paket liegt nur der Stand, den CoTuner selbst verwendet. Quelle aller Stände:
   https://github.com/irusanov/ZenStates-Core (GPL-3.0). Der Punkt ist offen.
2. **WinIo.** Erledigt seit 0.34.1: Die Dateien liegen nicht mehr bei, siehe "Weggelassen: WinIo". InpOut
   (`inpoutx64.dll`) steht laut `InpOut.LICENSE.txt` unter einer MIT-artigen Lizenz (Weitergabe frei).
3. **Begleitpakete von ryzen-smu-cli** (`System.*.dll`, Microsoft): Im Ordner liegt dafür kein Lizenztext; die Pakete
   stehen laut nuget.org unter MIT. Nicht einzeln geprüft.
4. **Nachgebildetes Format.** Der Aufbau der y-cruncher-Konfigurationsdatei ist dem CoreCycler-Skript nachgebildet.
   Annahme: Ein Dateiformat eines Drittprogramms ist kein geschütztes Werk des Skripts, die Lizenz CC BY-NC-SA von
   CoreCycler greift dafür nicht. Rechtlich nicht geprüft.
5. **y-cruncher-Lizenz kann sich ändern.** Maßgeblich ist laut Text die Fassung auf der Webseite des Entwicklers.
   Am 01.01.2027 abgerufen (dort Stand 6. Mai 2019): gleicher Wortlaut wie in `Read Me.txt`.
6. **Testdaten.** Die Dateien unter `Quelltext\tests\CoTuner.Tests\fixtures` sind nachgebildet: Sie haben Aufbau
   und Wortlaut von y-cruncher-Protokollen und von Ausgaben der Sensorbibliothek, die Werte sind frei gesetzt.
