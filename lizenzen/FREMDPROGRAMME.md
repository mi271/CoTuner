# Lizenzen im Paket

Stand 29.12.2026. Diese Übersicht beruht auf den Lizenztexten, die im Paket oder im jeweiligen Repository liegen.
Sie ist keine Rechtsberatung. Unklare Punkte stehen am Ende.

## CoTuner selbst

Copyright (C) 2026 mi271. CoTuner ist freie Software unter der GNU General Public License, Version 3 oder (nach
Wahl) jeder späteren Version. Der Text steht in der Datei `LICENSE` im Hauptordner. Es gibt keine Gewährleistung.
Der vollständige Quelltext samt Tests und Bauanleitung liegt im Ordner `Quelltext`.

Die GPL gilt für CoTuner (Ordner `app`, `Quelltext`, Startdateien, Dokumente). Die Hilfsprogramme in den Ordnern
`ryzen-smu-cli` und `y-cruncher` sind eigenständige Programme anderer Urheber. CoTuner startet sie als getrennte
Prozesse und bindet sie nicht ein. Für sie gelten ausschliesslich ihre eigenen Lizenzen.

## Mitgelieferte Hilfsprogramme

| Ordner | Programm | Urheber | Lizenz | Belegt durch |
|---|---|---|---|---|
| `y-cruncher\` | y-cruncher 0.8.7 Build 9547 | Alexander J. Yee | eigene Lizenz, kein Open Source | `y-cruncher\Read Me.txt`, Abschnitt "License" |
| `ryzen-smu-cli\` | ryzen-smu-cli 0.1.5.0-sp00n | rawhide-kobayashi, angepasst von sp00n | GPL-3.0 | Datei `LICENSE` im Repository, Stand des gebauten Commits |
| `ryzen-smu-cli\` | WinIo (`WinIo32.dll`, `WinIo32.sys`) | Yariv Kaplan | eigene Lizenz, Weitergabe eingeschränkt | `ryzen-smu-cli\WinIo32.LICENSE.txt` |
| `ryzen-smu-cli\` | InpOut (`inpoutx64.dll`) | Phil Gibbons, logix4u.net | MIT-artig | `ryzen-smu-cli\InpOut.LICENSE.txt` |

### y-cruncher

Wortlaut aus `Read Me.txt`: "You may mirror and distribute this software free of charge for any purpose. You may use
this software free of charge for any non-commercial purpose. You may also use this software for any academic purpose
(including technology reviews), even if they are commercial." Für kommerzielle Nutzung verweist der Text an den
Entwickler. Der Text behält sich Änderungen vor und nennt als massgebliche Fassung
www.numberworld.org/y-cruncher/license.html.

Folge: Kostenlose Weitergabe ist erlaubt. Wer CoTuner kommerziell einsetzen will, darf das mit CoTuner (GPL), braucht
für y-cruncher aber eine eigene Erlaubnis des Entwicklers. Der Ordner ist vollständig und unverändert.

### ryzen-smu-cli

- Quelle der Dateien: https://github.com/sp00n/CoreCycler, Tag v0.11.0.3, Ordner `tools/ryzen-smu-cli`, unverändert.
- Quelltext: https://github.com/sp00n/ryzen-smu-cli, Commit 4eef23b4093fa8f27a2f6c12dee24fb3bddf30e5 (steht so in
  der Versionsangabe der Datei). Ursprung: https://github.com/rawhide-kobayashi/ryzen-smu-cli. Beide Repositories
  enthalten als `LICENSE` die GPL-3.0 (am 29.12.2026 abgerufen). Derselbe Text liegt hier als `LICENSE` im Hauptordner.
- Im Ordner selbst liegt kein Lizenztext für das Programm. Damit die GPL-Pflicht zur Mitgabe des Quelltexts erfüllbar
  ist, liegt der Quelltext dieses Commits unverändert bei: `lizenzen\ryzen-smu-cli-quelltext-4eef23b.zip`
  (Archiv von GitHub). Er verweist als Git-Untermodul auf ZenStates-Core (GPL-3.0); dieses Untermodul ist in dem
  Archiv nicht enthalten, siehe "Unklare Punkte".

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

1. **ZenStates-Core in ryzen-smu-cli.** Welchen Stand von ZenStates-Core die mitgelieferte `ryzen-smu-cli.exe`
   enthält, ist nicht geprüft. Der Quelltext dieses Stands liegt nicht bei; im Paket liegt nur der Stand, den CoTuner
   selbst verwendet. Für eine öffentliche Weitergabe wäre das nachzuziehen.
2. **WinIo schränkt die Weitergabe ein.** `WinIo32.LICENSE.txt` erlaubt die Weitergabe nur als Teil einer eigenen
   Anwendung und verlangt unter 1.a (iii): "you will not permit further redistribution of the Redistributable Code".
   Das verträgt sich nicht ohne Weiteres mit einem Paket, das jeder weitergeben darf. Die GPL von CoTuner erstreckt
   sich nicht auf diese Dateien; wer das Paket weitergibt, muss die WinIo-Bedingungen selbst beachten. Ob
   ryzen-smu-cli die Dateien auf Systemen mit PawnIO überhaupt lädt, ist nicht geprüft. Ohne sie wäre der Ordner
   nicht mehr unverändert. InpOut steht laut `InpOut.LICENSE.txt` unter einer MIT-artigen Lizenz (Weitergabe frei).
3. **Begleitpakete von ryzen-smu-cli** (`System.*.dll`, Microsoft): Im Ordner liegt dafür kein Lizenztext; die Pakete
   stehen laut nuget.org unter MIT. Nicht einzeln geprüft.
4. **Nachgebildetes Format.** Der Aufbau der y-cruncher-Konfigurationsdatei ist dem CoreCycler-Skript nachgebildet.
   Annahme: Ein Dateiformat eines Drittprogramms ist kein geschütztes Werk des Skripts, die Lizenz CC BY-NC-SA von
   CoreCycler greift dafür nicht. Rechtlich nicht geprüft.
5. **y-cruncher-Lizenz kann sich ändern.** Massgeblich ist laut Text die Fassung auf der Webseite des Entwicklers;
   diese wurde nicht abgerufen.
6. **Testdaten.** Die Dateien unter `Quelltext\tests\CoTuner.Tests\fixtures` sind nachgebildet: Sie haben Aufbau
   und Wortlaut von y-cruncher-Protokollen und von Ausgaben der Sensorbibliothek, die Werte sind frei gesetzt.
