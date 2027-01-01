# CoTuner: Architektur

Stand: Version 0.34.2. Dieses Dokument beschreibt Aufbau, Suchverfahren, Schutzregeln und offene Punkte.
Es enthält bewusst keine Messprotokolle einzelner Rechner.

## 1. Zweck und Grenzen

CoTuner sucht für einen AMD Ryzen 9000 für den Sockel AM5 (Zen 5, Granite Ridge) selbstständig die tiefsten Curve-Optimizer-Werte (CO) je Kern, die
seine Tests bestehen, prüft das Ergebnis 60 Minuten und hebt bei Bedarf einzelne Taktbereiche des Curve Shapers an, bis
es stabil ist. Auf Wunsch versucht es danach tiefere CO-Werte oder eine höhere Taktgrenze (Boost Override). Ziel ist
mehr Leistung bei stabilem System.

- Das Programm ändert nichts im UEFI. Es setzt Werte zur Laufzeit über die SMU, stellt sie am Ende zurück und
  gibt ein Blatt aus, dessen Werte der Benutzer selbst ins UEFI einträgt.
- Ein bestandener Lauf beweist keine dauerhafte Stabilität. Er zeigt, dass diese Tests in dieser Zeit fehlerfrei
  liefen. Deshalb gibt es einen zweiten Wertesatz mit Reserve und einen reinen Stabilitätstest.
- Ein Einfrieren des Rechners während der Suche ist möglich und wird als Befund behandelt, nicht als Fehler des
  Programms. Einen automatischen Neustart oder Autostart gibt es nicht; fortgesetzt wird von Hand.
- Nicht verändert werden: PBO-Scalar, PPT/TDC/EDC, Kernabschaltung, Energieschema, Treiber, Schutzfunktionen von
  Windows.

**Unterstützte Prozessoren (ab 0.34.0):** Ryzen 9000 für den Sockel AM5 mit 6, 8, 12 oder 16 Kernen, ein oder zwei
CCDs, mit und ohne 3D-V-Cache, SMT an oder aus. Alle anderen Prozessoren lehnt das Programm vor dem Start ab
(Abschnitt 6), auch die übrigen Zen-5-Reihen. Erprobt ist es nur an einem Ryzen 9 9950X3D. Einzelheiten, Gründe und
offene Punkte stehen im Abschnitt "Ab 0.34.0". Neue feste Annahmen über Kernzahl, CCDs oder Modell sollen nicht
hinzukommen.

## 2. Technik

- C# auf .NET (`net10.0`, Roll-Forward auf neuere Hauptversionen), Konsole. Warnungen sind Fehler.
- Gebaut und getestet wird unter Linux mit dem .NET SDK 10; die Testsuite (xUnit) arbeitet gegen eine
  nachgebildete CPU und nachgebildete Hilfsprogramme. Zugriffe auf echte Hardware gibt es nur unter Windows.

| Projekt | Inhalt |
|---|---|
| `CoTuner.Core` | Suchlogik, Zustände, Checkpoints, Protokollauswertung, Lastprofile, Sensorabbildung, Berichte, Übertragungsblatt, Systemprüfung. Keine Hardwarezugriffe, keine Prozessstarts. |
| `CoTuner.Preflight` | Alles, was Prozesse startet: ryzen-smu-cli, y-cruncher, Abfrage des Windows-Ereignisprotokolls; Suchlauf, Stabilitätstest, Probeläufe. |
| `CoTuner.Sensors` | Temperatur, Takt, Leistung, Auslastung über LibreHardwareMonitorLib und den Treiber PawnIO. Nur lesend. |
| `CoTuner.Zen` | Curve Shaper und Taktgrenze über ZenStates-Core (`PawnIo.RyzenSmu`, `SendRsmuCommand`). |
| `CoTuner.Simulation` | Nachgebildete CPU für `dry-run`, `compare`, `phase-sim` und die Tests. |
| `CoTuner.Cli` | Befehle, Menü, Farbausgabe, Mitschrift, Fenster. |

Hilfsprogramme (eigene Prozesse, Dateien unverändert, per SHA-256 im `tools-manifest.json` geprüft; bei ryzen-smu-cli
fehlen seit 0.34.1 drei WinIo-Dateien, siehe Abschnitt "Ab 0.34.1"):

- **ryzen-smu-cli 0.1.5.0-sp00n** liest und setzt CO. Verwendet werden nur `--version`, `--get-offsets-terse`
  und `--offset {Kern}:{Wert}`.
- **y-cruncher 0.8.7 Build 9547** erzeugt die Last und meldet Rechenfehler. Gestartet wird die Binary direkt
  (`24-ZN5 ~ Komari` für schwere Last, `05-A64 ~ Kasumi` mit dem skalaren Test BKT für leichte Last), gesteuert
  über eine erzeugte Konfigurationsdatei. Deren Aufbau ist dem Skript des Projekts CoreCycler nachgebildet,
  weil y-cruncher das Format nicht dokumentiert.

## 3. Suchverfahren

### Messgrößen und Anzeige

- Takt unter Volllast (Bericht "Leistung je Runde"; Rückfallgröße, wenn die Messung unter leichter Last fehlt):
  Mittel des effektiven Takts je Kern, nur aus Messpunkten, in denen der Kern mit mindestens 90 % rechnete
  (`HardwareStressPort.FullLoadClocks`). An- und Auslauf sowie Pausen zwischen den Rechenverfahren zählen nicht;
  ihre Zahl schwankt von Test zu Test und verschob das einfache Mittel um zweistellige MHz-Beträge.
- Zeile "Stand" der Laufanzeige: augenblicklicher Zustand je Kern. "fertig" (grün; "Grenze" bei erreichter
  Untergrenze) hat in Phase 1 Vorrang, "testet" (gelb) steht, solange die laufende Laststufe den Kern belegt,
  sonst "idle" (grau). Grundlage ist die Laststufe (`IRunView.Loaded`, gemeldet von `MonitoredLoad`), nicht der
  gemessene Lastwert. In den Phasen 2 und 3 wird an allen Kernen gemeinsam gesucht; dort gibt es kein "fertig".
  Läuft auf einem Kern keine Last, steht dort in Phase 1 sein letztes Ergebnis: "bestanden" (grün) nach einem
  bestandenen Test, in dem sein Wert vom bestätigten abwich, oder "Fehler" (rot), sobald das Suchverfahren ihm
  einen Fehler zuordnet (Ereignis `candidate_failed`, `IRunView.CoreFailed`; das geschieht auch beim Fortsetzen
  nach einem Einfrieren). Ein Fehler ohne eindeutigen Kern markiert keinen Kern. Das Ergebnis bleibt stehen, bis
  der Kern mit einem anderen Wert geprüft wird. Nur mitbelastete Kerne und Tests ohne Stabilitätsergebnis
  ergeben nichts.
- Die Laufanzeige nennt keine Testnummern und keine Zähler; "Letztes Ergebnis" nennt Kern und Wert. Die Nummern
  stehen weiter im Protokoll und in den Dateinamen.
- "Letzte Ereignisse" zeigt die letzten fünf Einträge (`LiveRunView.MaxEvents`): bestandene Tests (grün, mit Kern
  und, falls bei allen geprüften Kernen gleich, dem Wert), Fehler, Tests ohne Stabilitätsergebnis und Entscheidungen
  des Suchverfahrens. Ältere Einträge stehen nur im Protokoll.

### Phase 1: Curve Optimizer (Abstiegssuche)

1. Vorprüfung, nur lesend: CO steht auf allen Kernen auf 0, Ereignisprotokoll lesbar, Sensoren lesbar,
   Temperatur plausibel. Sonst kein Schreibzugriff.
2. Kernzuordnung: Für jeden Kern wird geprüft, ob eine Absenkung über die SMU tatsächlich diesen Kern trifft:
   drei Lasttests auf diesem Kern (ohne, mit und wieder ohne Absenkung). Verglichen wird der effektive Takt
   Messpunkt für Messpunkt an gleicher Stelle nach Lastbeginn, und nur dort, wo der Kern in allen drei Tests
   voll rechnete (Last ab 90 %). An- und Auslauf und die Pausen zwischen den Rechenverfahren liefern halbe
   Taktwerte und haben in einem einfachen Mittel das Ergebnis verfälscht; deshalb zählen sie nicht. Bestätigt
   ist ein Kern bei mindestens 50 MHz Gewinn (Median) und höchstens 40 MHz Abstand der beiden Kontrollen. Ohne
   Bestätigung keine Suche, und ein solcher Lauf wird auch nicht fortgesetzt. `zuordnung-pruefen --dir` rechnet
   die Prüfung aus den Sensordateien eines Laufordners nach, ohne etwas zu starten.
3. Messstreuung: drei Wiederholungen bei CO 0 bestimmen, wie stark die Taktmessung von Lauf zu Lauf schwankt.
   Daraus entsteht die Schwelle, ab der ein Taktgewinn als echt gilt (mindestens 5 MHz). Ist die Streuung
   größer als 30 MHz, wird das Kriterium "kein Gewinn mehr" abgeschaltet, statt etwas zu behaupten.
4. Start mit dem vom Benutzer genannten Wert je CCD. Nach jeder bestandenen Runde sinken alle noch offenen Kerne
   um 2 Punkte (`--step`, 1 bis 5).
5. Vortest (`TrialKind.PreTest`): Bevor eine Runde mit mehr als einem abgesenkten Kern getestet wird, läuft
   je abgesenktem Kern ein kurzer Test, in dem nur dieser Kern auf dem neuen Wert steht und alle anderen auf
   dem bestätigten Stand. Last: die acht Stufen "schwere Last auf einem Kernpaar" mit ihren Übergängen
   (`LoadChangeProfile.PretestStages`), ohne vorangehende Volllast. Ein Fehler im Vortest ist diesem Kern
   zugeordnet (`AttributionBasis.SingleVariable`). Ein bestandener Vortest bestätigt nichts; er entscheidet
   nur, ob der Kern in den Test der Runde mitgeht. Die Reihenfolge ist fest (Kernnummer) und hängt nicht von
   früheren Fehlern ab.
   Besteht eine Runde nicht, wird der Auslöser gesucht: Ist der Fehler einer Kerngruppe zuzuordnen, geht nur
   diese zurück; sonst wird die Gruppe halbiert. Der betroffene Kern fällt auf seinen letzten bestandenen Wert.
   Der Wert einen Punkt über dem Fehlerwert ist bei 2er-Schritten noch nie getestet; er wird in der nächsten
   Runde geprüft und gilt nur, wenn er selbst besteht. Danach ist der Kern gefunden, die anderen sinken weiter.
6. Taktregel, vom Benutzer gewählt (Menüpunkte 2 und 3, `--taktregel`), gespeichert je Lauf in `taktregel.txt`
   und nicht Teil des Prüfwerts (`NoGainStop` in `TunerConfig` und `PlatformConfig`), also bei jedem Fortsetzen
   änderbar. "weitersuchen" (Vorgabe, auch für Läufe ohne gespeicherte Wahl): Fehlender Taktgewinn beendet
   nichts. "aufhören": Ein Kern gilt als gefunden, wenn sein Takt unter Last über zwei Runden (4 Punkte; bei
   1er-Schritten drei Runden) nicht mehr messbar steigt. Wechsel auf "weitersuchen": Kerne mit dem Vermerk
   "kein Taktgewinn mehr" suchen wieder (`Optimizer.ReopenNoGainCores`), solange die Endprüfung der Phase 1
   nicht bestanden ist; durch Fehler gefundene Kerne bleiben.
7. Die Zahl der Abstürze beendet weder Phase 1 noch die Phasen 2 und 3 (`NoCrashLimit`; der Schalter gehört
   nicht zum Prüfwert der Konfiguration, damit ältere Läufe fortsetzbar bleiben). Angehalten wird weiterhin,
   wenn ein bereits bestätigter Stand selbst scheitert. Unverändert begrenzt: 8 Fehler je Kern (der Kern
   bleibt dann auf seinem besten Wert), 2000 Tests und 96 Stunden Testzeit (danach Endprüfung mit dem
   bestätigten Stand). Auch die Zahl der Rücknahmen in der Endprüfung und in der Schlussprüfung ist nicht
   begrenzt (`NoFinalRelaxationLimit`, ebenfalls nicht im Prüfwert): Schluss ist erst, wenn auch CO 0 auf allen
   Kernen nicht besteht.
8. Vorzeitig abschließen (`Optimizer.FinishEarly`, `tune --resume … --abschliessen ja`, im Menü Punkt 4): Übernommen wird der
   beste Stand, der als Ganzes einen Test bestanden hat. Mitten in einer Eingrenzung ist das deren
   Ausgangsstand, sonst der bestätigte Stand. Angefangene Werte verfallen ungeprüft. Danach Endprüfung.
9. Eine feste Untergrenze gibt es nicht; die Schranke ist der Wertebereich des Curve Optimizer (bis -50).

### Ab 0.30.0: Endprüfung, Stabilisieren, Folgeschritte (ersetzt die Phasen 2 und 3 im Suchlauf)

Der Suchlauf mit vollem Umfang (`SearchPlan.PlatformPhases`) setzt `PlatformConfig.Stabilize` und
`TunerConfig.SkipFinalValidation`: Die CO-Suche endet ohne eigene Endprüfung, denn diese kann den Curve Shaper nicht
setzen und hat keine Leerlaufphase. Die 60-Minuten-Prüfung läuft im Plattformteil (`PlatformOptimizer`,
`PlatformRunner`, Zustand `PlatformState.Procedure` = 2). Die unten beschriebenen Phasen 2 (Absenken des Curve Shapers),
der Anhebungsversuch und die frühere Schlussprüfung bleiben im Quelltext und in den Tests, sind in diesem Modus aber
nicht erreichbar. Alle neuen Schalter sind `[JsonIgnore]`, der Konfigurations-Hash der CO-Suche bleibt gleich.

1. **Vorprüfung bei CO 0** (`SearchRun.RunPrecheck`, auf Wunsch): 8 min Lastwechsel, 2 min Leerlauf, ohne
   Schreibzugriff, Stand in `vorpruefung.json`. Nicht bestanden oder dabei eingefroren: Der Lauf beginnt nicht und
   wird nicht fortgesetzt.
2. **Reihenfolge im vollen Test** (`HardwareStressPort.Split`, `RunParts`): Aufwärmen (ein Sechstel, höchstens
   180 s), Lastwechsel (zwei Drittel), Leerlauf (nur Endprüfung), Volllast. 12 min: 2/8/0/2. 60 min: 3/30/15/12.
   Der Volllast-Takt stammt aus dem letzten Teil.
3. **Vermerk des geweckten Kerns:** Vor jedem Aufwecken in der Leerlaufphase steht `id;Leerlauf;kern` in
   `testteil.txt` (auf den Datenträger geschrieben), danach wieder `id;Leerlauf`. Nach einem Einfrieren liefert
   `HardwareStressPort.InterruptedCore` den Kern; der Runner trägt ihn als `SuspectCores` ein.
4. **Wecktest im Vortest** (`LoadChangeProfile.WakeStages`): viermal 2 s leichte Last auf dem geprüften Kern mit
   3 s Ruhe, rund 20 s je Vortest.
5. **Stabilisieren** (`ApplyStabilize`), nach nicht bestandener Endprüfung, danach Wiederholung:
   Absturz im Aufwärmen, im Lastwechsel oder ohne bekannten Testteil: `TopRelief` hebt Maximum um
   `TopLiftStep` (2) bis `HardTopLiftCeiling` (6) und höchstens so weit, dass Curve Shaper plus höchster CO-Wert 0
   nicht überschreitet; danach `RelaxAfterBaseline` (alle abgesenkten Kerne 1 Punkt zurück). Leerlauf mit gewecktem
   Kern: nur dieser Kern 1 Punkt zurück. Leerlauf ohne Kern: `IdleRelief` (Minimum/Niedrig +3 bis +15). Volllast
   oder Rechenfehler: `RelaxAfterBaseline` (Rechenfehler mit Lastgruppe: nur diese Kerne). Hänger und Werkzeugfehler:
   wie bisher Wiederholung oder fortsetzbare Pause, keine Änderung. Nimmt die CPU eine Anhebung nicht an
   (`ReplaceRefusedIdleRaise`), geht CO zurück und es wird nicht mehr angehoben.
6. **Ein Punkt weniger** (`Trim`): nach bestandener Prüfung mit angehobenem Maximum einmal Maximum -1.
7. **Folgeschritte** (`PlatformOptimizer.Begin`, nur aus `Done`): `Deepen` senkt alle abgesenkten Kerne je Prüfung
   um 1 Punkt mit angehobenem Maximum, höchstens `MaxDeepenDepth` (10) unter das Ergebnis der CO-Suche und nie unter
   die Untergrenze des Laufs; `Boost` hebt die Taktgrenze wie die frühere Phase 3 und endet mit einer Endprüfung.
   Scheitert ein Folgeschritt, gilt wieder `PassedCo`/`PassedShaper`/`PassedBoostMHz`.
8. **Übernahme eines Laufs bis 0.29** (`SearchRun.PlanTakeover`, `TakeOver`): neuer Laufordner aus Kopien von Plan,
   Zuordnung, Messstreuung, Ausgangswerten und einem auf das Ende der CO-Suche gesetzten Stand
   (`CoreState.BestValidPass`). Gezählt werden Abstürze der alten Endprüfung mit bestätigtem Schreiben (Beginn mit
   Maximum +2) und Leerlauf-Einfrieren des alten zweiten Teils: Stand in der letzten vollständigen Zeile der
   Leerlauf-Messdatei genau ein Kern unter Last, beginnt dieser Kern 1 Punkt über dem eingefrorenen Wert; sonst
   Beginn mit Minimum/Niedrig +3. Der alte Ordner wird nur gelesen.
9. **Schranken:** `PlatformGuard` (CO nicht unter `DeepenFloor`, Maximum höchstens +6, angehobener Bereich plus
   höchster CO-Wert höchstens 0, kein Bereich unter seinem Ausgangswert) und unabhängig davon
   `ZenPlatformPort.IsShaperAllowed` (Maximum bis `MaxTopLift` = 6).

### Phase 2: Curve Shaper

Fünf Taktbereiche, je Bereich ein Wert für alle drei Temperaturstufen. Abgesenkt werden nur Mittel, Hoch und
Maximum: erst 1 Punkt (nach Phase 1 steht CO schon an der Grenze; scheitert der kleine Schritt, kostet der
Bereich nur einen Test), danach in 2er-Schritten. Scheitert ein 2er-Schritt, wird der Wert dazwischen geprüft.
Mit der Taktregel "aufhören" endet ein Bereich außerdem, wenn zwei Schritte in Folge keinen messbaren
Taktgewinn bringen; diese Schritte werden zurückgenommen. Mit "weitersuchen" sinkt ein Bereich bis zum Fehler
(samt Zwischenwert) oder bis -50, und bestandene Schritte bleiben. Beim Fortsetzen gleicht
`PlatformOptimizer.ApplyGainRule` den Stand ab: Bereiche, die nur wegen fehlenden Gewinns geschlossen wurden,
werden wieder geöffnet, solange Phase 2 noch läuft; nach einem Wechsel auf "aufhören" beginnt die
Gewinnmessung beim jetzigen Wert neu, bestätigte tiefere Werte bleiben. Phase 3 und der Anhebungsversuch
behalten ihre Regel.

Minimum und Niedrig werden nicht abgesenkt. Begründung: Das Gewinnkriterium misst Takt unter Last, und die
Lasten des Programms laufen deutlich über dem Takt, in dem diese beiden Bereiche wirken. Ein Gewinn wäre dort
nicht messbar, jeder Schritt würde wieder zurückgenommen, und weniger Spannung bei niedrigem Takt erhöht das
Risiko im Leerlauf. AMD nennt keine Grenzen der Bereiche; die Annahme stützt sich auf eine veröffentlichte
Messung an einem Ryzen 9 9950X (siehe Quellen), nach der der Bereich Niedrig oberhalb von rund 4700 MHz nicht
mehr wirkt. Auf anderer Hardware ist das nicht nachgemessen.

**Eingangstest nicht bestanden** (`RelaxAfterBaseline`): Regel wie bei der Endprüfung der CO-Suche. Ein eindeutiger
Kern geht einen CO-Punkt zurück, sonst alle abgesenkten; dann läuft der Eingangstest erneut. Schluss ist erst bei CO 0.
Wurden Werte zurückgenommen, entfällt der Anhebungsversuch.

**Anhebungsversuch** (`PlatformLift`, Phase `Lift` zwischen Eingangstest und Absenken). Er findet nur statt,
wenn in Phase 1 bei mindestens einem Kern der Wert direkt unter seinem Ergebnis geprüft wurde und laut
Fehlerliste an einem Einfrieren oder Neustart gescheitert ist (`PlatformLift.From`, liest nur den gespeicherten
Stand). Ablauf:

1. Minimum und Niedrig um 3 Punkte anheben (innerhalb der Leerlauf-Obergrenze) und die gebremsten Kerne mit dem
   eingefrorenen Wert testen, alle anderen mit ihrem Ergebnis der Phase 1.
2. Besteht der Test nicht: zurückstellen und dasselbe mit dem Taktbereich Maximum versuchen, höchstens +3.
3. Behalten wird ein Versuch nur, wenn der Test besteht und der gemessene Takt nicht um die Messschwelle oder mehr
   sinkt. Ein Gewinn von einem CO-Punkt an einzelnen Kernen liegt unter der Messstreuung; verlangt wird deshalb
   "kein messbarer Verlust", nicht "messbarer Gewinn". Ein behaltener Bereich Maximum wird danach nicht abgesenkt.
4. Sonst bleibt alles beim Ergebnis der Phase 1. Ein Einfrieren im Versuch zählt als nicht bestanden, ist
   fortsetzbar und löst weder eine Leerlauf-Anhebung noch eine CO-Rücknahme aus.
5. Liest das Programm nach dem Setzen einen anderen Curve-Shaper-Wert, als es gesetzt hat, hat die CPU den Wert
   nicht angenommen: Der Versuch wird übersprungen und im Bericht genannt. Das ist kein Stabilitätsergebnis.
6. Scheitert später die Schlussprüfung, gehen nach der Taktgrenze zuerst die gebremsten Kerne auf das Ergebnis der
   Phase 1 zurück (und ein angehobener Bereich Maximum auf den Startwert).

Ohne gebremste Kerne enthält die gespeicherte Konfiguration keinen Eintrag `Lift`; ihr Prüfwert ist dann derselbe
wie vor Einführung des Schritts. Ein mit einer älteren Version begonnener Stand der Phasen 2 und 3 läuft ohne den
Versuch weiter.

Friert der Rechner im Leerlauf ein, hebt das Programm Minimum und Niedrig an (bis höchstens +15), danach
notfalls alle CO-Werte um einen Punkt.

### Phase 3: Taktgrenze

In Schritten von 25 MHz höher, höchstens 200 MHz über dem Ausgangswert. Ein Schritt bleibt nur, wenn der Test
besteht und der Takt unter leichter Last je CCD messbar steigt. Ein zuordenbarer Fehler nimmt den CO-Wert des
Kerns um einen Punkt zurück. Bei X3D-Prozessoren kann das CCD mit V-Cache deutlich unter der Grenze bleiben;
der Bericht nennt deshalb je CCD den Takt vor und nach dieser Phase.

### Schlussprüfung und Ergebnis

60 Minuten mit dem Gesamtergebnis. Besteht sie nicht, geht erst die Taktgrenze, dann der Curve Shaper zurück,
zuletzt CO auf allen abgesenkten Kernen um je einen Punkt, bis die Prüfung besteht. Curve Shaper plus CO bleibt dabei
je Kern höchstens 0.
Am Ende entstehen `ergebnis.json` und `uebertragung-uefi.txt` mit Satz A (Suchergebnis) und Satz B (A mit
2 Punkten Reserve) sowie eine Fehlerübersicht mit Testteil und Ursache jedes nicht bestandenen Tests.

## 4. Ein Test

Ein Test dauert in der Voreinstellung 12 Minuten und besteht aus:

- **Volllast** auf allen Kernen (y-cruncher-Stresstest, 512 MiB je Thread).
- **Lastwechsel**: Kernpaare nacheinander unter schwerer Last, dann unter leichter, höher taktender Last (je
  12 s; daraus stammt die Taktmessung), danach Stufenfolgen (bei 16 Kernen 1, 2, 4, 8, 16 Kerne und zurück; bei 12 Kernen bis 12, bei 8 bis 8, bei 6 Kernen 1, 2, 4, 6), Sprünge
  zwischen Leerlauf, Teillast und Volllast.
- **Leerlauf** (ab Phase 2 und in der Schlussprüfung): kurze leichte Last auf einem Kern, dann Pause.

Bestanden ist ein Test nur ohne Rechenfehler, ohne Absturz oder Hänger des Lastprogramms, ohne neues
WHEA-Ereignis und mit vollständig auswertbarem Protokoll. Alles Unklare gilt als nicht bestanden und führt zu
keiner Korrektur.

**Fortsetzbare Unterbrechung** (`PauseWhenUnclear`). Bleibt ein Ergebnis unklar, ändert der Lauf keinen Wert, sondern
unterbricht mit Grund und Hinweis (`PausedDetail`, Ereignisse `paused`/`platform_paused`); Menüpunkt 3 setzt den Test neu an:
Endprüfung, Eingangstest oder Schlussprüfung hängt zweimal hintereinander; der Gegentest mit bestätigten Werten scheitert;
Hilfsprogramm oder Messung versagt dreimal hintereinander oder mit einer Ausnahme. Endgültig hält der Lauf nur noch bei CO 0
ohne bestandenen Test und bei Werten, die anders zurückgelesen werden als gesetzt.

**Anhebung nach Leerlauf-Freeze abgelehnt** (`ReplaceRefusedIdleRaise`). Liest sich nur die Anhebung der unteren Taktbereiche
anders zurück als gesetzt, geht stattdessen CO auf allen Kernen einen Punkt zurück; weitere Anhebungen entfallen.

**Absturz vor Testbeginn.** Stürzt der Rechner ab, bevor das Setzen der Testwerte durch Zurücklesen bestätigt ist, hat
der Test nicht begonnen. Das Fortsetzen wertet ihn als "ohne Ergebnis": keine Rücknahme, kein ausgeschlossener Wert, derselbe
Test läuft erneut (`UnconfirmedStart`, Ereignis `start_crash_inconclusive`, in allen Phasen). Erst der dritte solche Absturz
in Folge mit denselben Werten zählt als nicht bestanden, damit ein Lauf nicht an derselben Stelle hängen bleibt. Den Vermerk
führt der Checkpoint (`InFlightWritten`); fehlt er (Lauf mit einer Version vor 0.29.0 unterbrochen), entscheidet das
Ereignisprotokoll.

**Taktmessung.** Der Sensor "Core #n (Effective)" ist ein Mittel über beide Threads und das ganze
Messintervall. Gewertet werden deshalb nur Intervalle, die ganz in einem Lastfenster liegen (nach 3 s
Anlaufzeit), in denen keine andere Lastart läuft und der Kern zu mindestens 90 % rechnet; der Wert wird auf die
rechnende Zeit umgerechnet. Mindestens drei Messpunkte, sonst gibt es keinen Wert.

**Messraster und schnelle Messung.** Sensoren werden alle 2 s gelesen (festes Raster). Rund um jedes Lastende
kommt eine schnelle Messung alle 100 ms dazu: ab 1 s vor dem geplanten Ende einer Last bis 2 s nach ihrem
tatsächlichen Ende, höchstens 8 s über das geplante Ende hinaus (`MonitoredLoad.AroundEnd`,
`SensorRecorder.Fast`). Die schnellen Messpunkte stehen nur in der Sensordatei (Spalte `art` = `schnell`) und
werden wie alle Messpunkte sofort bis auf den Datenträger geschrieben, damit sie ein Einfrieren überstehen. Alle
Auswertungen (Takt, Kernzuordnung, Zusammenfassung, Anzeige) verwenden nur das Raster. Einschränkungen: Der
Sensor "Effective" misst seit der vorigen Abfrage; ein Rasterpunkt direkt nach schnellen Messpunkten deckt
deshalb nur rund 100 ms statt 2 s ab und streut stärker. Die dichtere Abfrage belastet in diesen Sekunden einen
Thread zusätzlich. Das geplante Lastende ist nur ungefähr bekannt, weil y-cruncher seine Laufzeit selbst zählt.

**Temperaturschutz.** Abgebrochen wird, wenn die höchste gelesene Temperatur über zwei Messabstände hinweg (4 s)
durchgehend und in mindestens drei Messpunkten in Folge bei oder über der Grenze liegt. Die Regel hängt an der
Zeit, damit die schnelle Messung sie weder verschärft noch verzögert.

**Protokollauswertung.** Dateien werden mit Wiederholungen gelesen; eine gesperrte oder abgeschnittene Datei
ist ein eigener Befund ("unvollständig"), nie "bestanden" und nie "Rechenfehler". Welche Zeilen ein
y-cruncher-Protokoll als bestanden oder fehlerhaft ausweisen, steht in `YCruncherLogs.cs`.

## 5. Zustand, Fortsetzen, Ablage

- Vor jedem Schreibzugriff wird ein Checkpoint gespeichert (welcher Test, welche Werte). Nach einem Einfrieren
  erkennt das Programm den unterbrochenen Test, wertet ihn als nicht bestanden und setzt fort
  (`tune --resume letzter`, im Menü Punkt 3).
- Fortgesetzt wird nur ein Lauf mit bestätigter Kernzuordnung.
- Beim Fortsetzen werden zuerst CO, Taktgrenze und Curve Shaper gelesen. Passen sie weder zum Ausgangszustand
  noch zum letzten bestätigten Stand noch zum unterbrochenen Test, endet das Programm ohne Schreibzugriff.
- Temperaturgrenze (95 °C) und Strg+C unterbrechen ohne Stabilitätsergebnis: kein Fehler des Kandidaten, der
  Test wird später wiederholt.
- Ende, Fehler und Abbruch stellen CO auf 0 und Taktgrenze und Curve Shaper auf die beim Start gelesenen Werte
  und lesen das nach.
- Jeder Lauf hat einen Ordner unter `runs\` mit Plan, Checkpoints, y-cruncher-Protokollen, Sensordaten, Bericht
  und Übertragungsblatt. Das Menü schreibt zusätzlich alles, was ein Menüpunkt am Bildschirm ausgibt, nach
  `runs\menue-ausgaben\` (zeilenweise, ohne Zwischenpuffer), weil das Fenster bei der Rückkehr ins Menü geleert
  wird.

## 6. Schutzregeln und ihr Nachweis

| Regel | Umsetzung | Nachweis |
|---|---|---|
| Ein einziger Schreibweg für CO | `SmuSingleCoreWriter`: je Aufruf ein Kern, Kern 0 bis 15 (zusätzlich nie über die Kernzahl des erkannten Prozessors hinaus), Wert -50 bis 0 | Quelltext-Test prüft den Wortlaut der Schranke und dass kein anderer Code Prozesse startet |
| Ein einziger Schreibweg für Curve Shaper und Taktgrenze | `ZenPlatformPort`: Curve Shaper -50 bis 0 (zwei unterste Bereiche bis +15, Bereich Maximum bis +6; `PlatformGuard` begrenzt zusätzlich Curve Shaper plus höchsten CO-Wert auf 0), Taktgrenze vom beim Start gelesenen Wert bis 200 MHz darüber in 25er-Schritten, nie über 5950 MHz; ohne gelesenen Ausgangswert wird nichts geschrieben | Quelltext-Test |
| Jeder gesetzte Wert wird danach gelesen und verglichen | Runner und Ports | Tests mit nachgebildeter SMU, die falsch antwortet |
| Start nur nach ausdrücklicher Eingabe | Befehle zeigen ohne `--start ja` nur den Plan; das Menü fragt nach "ja" | Tests je Befehl |
| Kein Start auf unpassendem Rechner | `SystemRequirements` mit `CpuSupport`: AMD, Familie 26, Modell Granite Ridge, kein Notebook-Modell, 1 oder 2 CCDs mit je 6 oder 8 Kernen, Aufbau lesbar und gleichmäßig, Arbeitsspeicher, Administratorrechte; geprüft, bevor irgendetwas startet | Tests |
| Kein Start ohne Überwachung | Sensoren und Ereignisprotokoll müssen lesbar sein | Tests |
| Hilfsprogramme unverändert | SHA-256 jeder Datei gegen das Manifest, vor dem Suchlauf und mit Menüpunkt 9 | Test gegen das Paket |
| Keine Systemänderungen | Kein Dienst, kein Autostart, keine Registry, keine Schutzeinstellung, keine Skriptdatei | Quelltext-Test über verbotene Aufrufe |
| Aufrufe der Windows-API | `Screen.cs`: drei Konsolenfunktionen aus kernel32 (Fenster leeren, Steuerfolgen einschalten); `SaveDialog.cs`: Speicherdialog aus comdlg32 und Fenstergriff der Konsole. Sonst keine | Quelltext-Test |

Ohne PawnIO endet jeder Lauf mit der Meldung, dass die Sensoren nicht verfügbar sind. Auf einer anderen
Prozessorgeneration als Granite Ridge werden für Curve Shaper und Taktgrenze keine Befehle gesendet. Steht die
Taktgrenze beim Start außerhalb von 4500 bis 5950 MHz oder nicht im 25-MHz-Raster, beginnen die Phasen 2 und 3 nicht.

## 7. Bedienung

- `CoTuner.exe` (Startprogramm von .NET mit Manifest für Administratorrechte) zeigt ohne Parameter das Menü:
  Startseite mit Kurzeinführung, darunter 1 Erklärung, 2 Suchlauf, 3 Fortsetzen, 4 Lauf abschließen,
  5 Stabilitätstest, 6 aktive Werte, 7 Übertragungsblatt, 8 Probelauf, 9 Programme prüfen.
- Erklärung (`Cli/Program.Explanation.cs`): zehn Seiten, je Thema was geschieht, wie und warum; eine Seitenzahl
  springt zur Seite. `Readme.txt` im Hauptordner entsteht beim Bau aus denselben Seiten (Befehl `readme`). Wer das Suchverfahren ändert, passt die Texte mit an.
- Bei jeder Rückkehr ins Menü wird das Fenster samt Verlauf geleert (`Console.Clear` und die Steuerfolge
  "Verlauf löschen"). Vorher wartet das Programm auf die Eingabetaste und nennt die Datei mit der Mitschrift.
- Jeder Menüpunkt hat eine eigene Ansicht auf geleertem Fenster (`Cli/Program.Menu.cs`, Bausteine in
  `Cli/Ui.cs`, Fenster 102 x 36 Zeichen). Punkt 2 fragt Umfang und Startwerte ab und zeigt den Plan als
  Übersicht; die Einzelheiten gibt es auf Wunsch.
- Laufanzeige: Suchlauf, Stabilitätstest und Probelauf melden über die Schnittstelle `IRunView`
  (`Preflight/RunView.cs`) Abschnitt, Test, Messpunkte und Ergebnisse. `Cli/LiveRunView.cs` zeichnet daraus
  eine feste Anzeige, die sich an Ort und Stelle aktualisiert. Sie ist nur mit `--anzeige tafel` aktiv (so ruft
  das Menü auf); der vollständige Text geht dann in die Mitschrift. Ohne die Option läuft der Text wie bisher
  durch. Fehler der Anzeige werden abgefangen und beeinflussen den Lauf nicht. Ein Zeitgeber zeichnet jede
  Sekunde neu; im Kopf stehen ein wechselndes Zeichen und die Uhrzeit mit Sekunden als Lebenszeichen. Die Zeile
  "CO im Test" nennt für jeden Kern die Zahl.
- Ansichten der Punkte 5 bis 9 (`Cli/Ui.Views.cs`): Funktionen ohne Nebenwirkung, die aus Daten farbige Zeilen machen.
- Speicherdialog (`Cli/SaveDialog.cs`, `Program.SaveSheetAs`): Nach einem Suchlauf mit Ergebnis und in Menüpunkt 7. Er
  öffnet sich erst, wenn der Lauf beendet und alles zurückgestellt ist, wirft nie und schreibt eine Kopie; das Blatt
  im Laufordner bleibt unberührt. Aufgerufen wird GetSaveFileNameW direkt, weil Windows Forms die Desktop-Laufzeit
  von .NET verlangen würde.
- Ergebnisansicht nach dem Lauf; nach einem vorzeitigen Ende je Kern der zuletzt bestätigte CO-Wert und die
  Zahl der Fehler.
- `ui-demo --ansicht ...` zeigt jede Ansicht mit künstlichen, so beschrifteten Werten; es startet, liest und
  schreibt nichts.
- Farben tragen Bedeutung (Gelb schreibt, Hinweis oder selbst vorzunehmende Einstellung; Grün ändert nichts
  oder bestanden; Rot Fehler; Blau #3A96DD Überschrift oder nötige Software; Weiß hervorgehoben) und sind immer nur
  Zusatz zum Text. Ansichten färben ausdrücklich; nur durchlaufender Text wird nach Stichwörtern gefärbt.
- Alle Befehle gibt es auch einzeln: `cotuner.cmd help`.

## 8. Quellen

- ryzen-smu-cli: github.com/sp00n/ryzen-smu-cli (GPL-3.0), Ursprung github.com/rawhide-kobayashi/ryzen-smu-cli.
- ZenStates-Core: github.com/irusanov/ZenStates-Core (GPL-3.0). Daraus die SMU-Befehle für Granite Ridge:
  Taktgrenze lesen 0x6E und setzen 0x70, Curve Shaper lesen 0x84 und setzen 0xA6.
- LibreHardwareMonitorLib 0.9.6 (MPL-2.0): Sensornamen und Berechnung des effektiven Takts.
- CoreCycler (github.com/sp00n/CoreCycler): Aufbau der y-cruncher-Konfiguration, Fehlerbilder im Protokoll,
  Hinweis auf wenig Wärme bei alten Binaries. Kein Code übernommen.
- y-cruncher: numberworld.org/y-cruncher.
- Curve Shaper, Wirkung der Taktbereiche: skatterbencher.com/amd-curve-shaper (Messung an einem Ryzen 9 9950X;
  dort auch der Hinweis, dass die Bereiche nicht klar definiert sind).

## 9. Annahmen und offene Punkte

Feste Annahmen im Quelltext:

- Ein oder zwei CCDs mit je 6 oder 8 Kernen; mit SMT hat Kern k die logischen Prozessoren 2k und 2k+1, ohne SMT den
  logischen Prozessor k. Kernnummer der SMU = Kernnummer in Windows (wird vor jeder Suche durch Messung geprüft).
- Taktgrenze im Ausgangszustand zwischen 4500 und 5950 MHz im 25-MHz-Raster; geschrieben wird höchstens 200 MHz über
  dem gelesenen Wert und nie über 5950 MHz.
- Wertebereich des Curve Optimizer -50 bis 0, des Curve Shaper -50 bis 0 (unten bis +15, Maximum bis +6; ab 0.30.0 wird nur angehoben).
- y-cruncher-Binary für Zen 5; 512 MiB je Thread.

Auf Hardware nur an einem einzelnen Ryzen 9 9950X3D erprobt und dort nicht vollständig:

- Erprobt: Lesen und Setzen von CO, Curve Shaper und Taktgrenze; Sensoren; schwere und leichte Last; Kernzuordnung und
  CO-Suche über alle 16 Kerne; Fortsetzen nach echtem Einfrieren und Neustart; Übernahme eines Laufs aus dem früheren
  Verfahren; Endprüfung mit positivem Wert im Taktbereich Maximum.
- Nicht erprobt: ein Suchlauf, der von Anfang bis Ende mit dem Verfahren ab 0.30.0 läuft; die Folgeschritte "CO tiefer"
  und "Taktgrenze"; Minimum und Niedrig als Mittel gegen Einfrieren im Leerlauf in diesem Verfahren.
- Nicht belegt: dass eine Anhebung im Taktbereich Maximum Abstürze unter wechselnder Last allgemein verhindert (eine
  bestandene Endprüfung ist ein Hinweis, kein Nachweis); dass der Wecktest im Vortest ein Einfrieren beim Aufwecken
  zuverlässig auslöst. Ein Absturz im Aufwärmen wird wie einer im Lastwechsel behandelt (Festlegung, kein Messergebnis).
- Nicht geprüft: ob die Kernnummern im UEFI den Nummern des Programms entsprechen; ob die Taktbereiche den UEFI-Feldern
  Min bis Max entsprechen; ob im UEFI eingetragene Werte genau so wirken wie zur Laufzeit gesetzte; die Wirkung der
  Taktgrenze auf das CCD mit V-Cache.
- Unter Windows nicht geprüft (neu in 0.32.0): Speicherdialog, Blauton über Steuerfolge, neue Ansichten der Punkte 5
  bis 9. Der Bau des Programms unter Windows ist ebenfalls nicht erprobt.

Für eine spätere Version notiert: Laut CoreCycler-Anleitung zeigen die y-cruncher-Binaries `04-P4P` und
`19-ZN2 ~ Kagari` auf Ryzen Fehler am schnellsten; die leichte Last verwendet bisher `05-A64 ~ Kasumi`.

## 10. Bauen und Paket

Im Ordner `Quelltext`: `dotnet test tests/CoTuner.Tests -c Release`, dann `sh paket-bauen.sh <version>`. Das
Skript baut `app\` (portabel), `Readme.txt` (aus der Erklärung) und `CoTuner.exe` (Startprogramm für Windows x64, eingetragener Pfad auf
`app\cotuner.dll` angepasst) in den Hauptordner und packt den ganzen Hauptordner als ZIP. Die Testdaten unter
`tests/CoTuner.Tests/fixtures` sind nachgebildet und so gekennzeichnet.

## Ab 0.31.0: Reihenfolge der Kernpaare, Absturzstellen, Häufung

- `LoadChangeProfile.MeasurementStages(…, shift)`: Die Paarstufen (schwer und leicht) beginnen je Test mit einem anderen Paar
  (`shift` = Testnummer modulo Kerne je CCD). Kerne und Rechenverfahren eines Paars bleiben gleich. Gilt für Vortest und
  vollen Lastwechsel des Suchlaufs; Messstreuung, Vorprüfung und Stabilitätstest bleiben bei der festen Folge.
- `testteil.txt` im Lastwechsel: `Test;Lastwechsel;;Stufe;Kerne;L|P;Kerne der Stufe davor`, geschrieben vor dem Start jeder
  Stufe (L) und nach dem Ende ihrer Last (P). Die Formen `Test;Teil` und `Test;Leerlauf;Kern` gelten weiter.
- `CrashSites` (`absturzstellen.jsonl` im Laufordner): Beim Fortsetzen nach einem Absturz im Lastwechsel wird die Stelle angehängt
  (`HardwareStressPort.InterruptedPart`). Stand der Vermerk auf L, zeigt der letzte Messpunkt aber keine Last auf den Kernen der
  Stufe, ist die Stelle nicht eindeutig: Sie zählt zur Pause nach der Stufe davor und führt die beginnende Stufe als `Other`.
- Häufung (`CrashSites.Focus`): letzte 5 Stellen, 3 von 3, 4 von 4 oder 4 von 5 bei denselben Kernen; mit nicht eindeutigen
  Stellen 4 von 4 oder 5 von 5. Dann stellt `LoadChangeProfile.WithFocus` diese Stufe an den Anfang und wiederholt sie zweimal.
  Es entfällt keine Stufe, ein bestandener Test bedeutet dasselbe wie vorher. `CrashSites.PositionCluster` zählt die Stelle im
  Ablauf getrennt und wird nur berichtet.
- Suchlogik, Konfiguration, Zustandsdateien und Schreibgrenzen sind unverändert; Läufe aus 0.30.x lassen sich fortsetzen
  (ältere Vermerke ohne Stufe ergeben keine Absturzstelle).

## Ab 0.32.0: nur Anzeige und Texte

- Suchlogik, Schreibgrenzen, Konfiguration und Laufdateien sind gegenüber 0.31.1 unverändert; Läufe ab 0.30.0 lassen sich
  fortsetzen.
- Die Versionsnummer steht an zwei Stellen (`Program.Version`, `Directory.Build.props`); ein Test vergleicht sie.

## Ab 0.33.0: Häufung am Übergang statt am Kernpaar

- Anlass: In den Protokollen lag ein Teil der Abstürze nach dem Lastende eines Paars erst beim Start der nächsten Last. Ob das
  Ende der einen oder der Beginn der anderen Last auslöst, ist offen; gezählt und wiederholt wird deshalb der Übergang.
- `testteil.txt` im Lastwechsel hat ein achtes Feld: Kerne der folgenden Stufe. `CrashSite` führt dazu `Next` (Phase Pause) und
  `Previous` (Phase Last); `From`/`To` leiten daraus den Übergang ab. Einträge aus 0.31.x/0.32.0 bleiben lesbar; kennen sie nur
  eine Seite, zählen sie mit, wenn diese passt.
- `CrashSites.Focus`: letzte 5 Stellen, 3 von 3, 4 von 4 oder 4 von 5 am selben Übergang, mindestens ein Eintrag mit beiden
  Seiten. Die Sonderregel für nicht eindeutige Stellen entfällt, weil Pause und Lastbeginn zum selben Übergang gehören.
- `LoadChangeProfile.WithFocus(stages, from, to)`: stellt beide Stufen an den Anfang, dreimal im Wechsel (von, nach, von, nach,
  von, nach), dann die übrigen Stufen. Es entfällt keine Stufe. Fehlt eine der beiden Stufen in der Folge, bleibt sie unverändert.
- Grenze: Die Reihenfolge der Paare wechselt zyklisch, das folgende Paar eines Paars ist deshalb fast immer dasselbe. Ende des
  einen und Beginn des anderen Paars lassen sich so nicht trennen; nur die Stelle im Ablauf wird davon unabhängig.

## Ab 0.34.0: alle Ryzen 9000 für den Sockel AM5

**Unterstützt:** Familie 1Ah (26), Modell 44h (Granite Ridge), 1 oder 2 CCDs mit je 6 oder 8 Kernen, SMT an oder aus.
Das sind die Ryzen 9000 mit 6, 8, 12 und 16 Kernen, mit und ohne 3D-V-Cache. Erprobt ist davon nur ein Ryzen 9 9950X3D
(mit Versionen bis 0.33.0). Auf allen anderen Modellen ist das Programm nie gelaufen; was dort gilt, ist aus Quelltexten
abgeleitet und an einer nachgebildeten CPU getestet, nicht gemessen.

**Abgelehnt, mit Grund (aus den Quelltexten von ZenStates-Core und ryzen-smu-cli im Paket):**

- Ryzen 9000HX für Notebooks (Fire Range): meldet dasselbe Modell 44h; wird am Namen erkannt (vier Ziffern, dann "HX").
  Notebooks sind nicht vorgesehen (Kühlung, Akku, herstellerabhängige Grenzen).
- Ryzen AI 300 und verwandte (Strix Point, Krackan, Strix Halo): ZenStates-Core führt für sie keine Befehle für Curve
  Shaper und Taktgrenze.
- Threadripper 9000 (Shimada Peak): keine Befehle für Curve Shaper und zum Lesen der Taktgrenze in ZenStates-Core;
  ryzen-smu-cli rechnet nur mit höchstens zwei CCDs zu je acht Kernplätzen.
- EPYC (Turin): Server, nicht vorgesehen; mehr als zwei CCDs.
- Alles andere: nicht Zen 5.

**Erkennung** (`CpuTopology.ReadIdentity`, `ReadLayout`, `CpuLayout.FromLogical`, `CpuSupport.Check`): Hersteller, Familie,
Modell und Name aus CPUID (Blatt 0, 1 und 80000002h bis 80000004h); je logischem Prozessor die APIC-ID und daraus Kern
und gemeinsamer L3-Cache (Blatt 8000001Dh, Unterblatt 3). Ein L3-Cache = ein CCD. Gelesen wird wie beim Befehl
`topology` mit kurz umgestellter Bindung des eigenen Prozesses; sonst ändert die Erkennung nichts. Verlangt wird ein
gleichmäßiger Aufbau: gleich viele Kerne je CCD, gleich viele Threads je Kern, logische Prozessoren in der Reihenfolge
der Kerne. Lässt sich der Aufbau nicht lesen oder ist er ungleichmäßig (zum Beispiel abgeschaltete Kerne), startet kein
Lauf. Einzige Ausnahme: Granite Ridge mit 32 logischen Prozessoren, dessen Aufbau nicht lesbar ist, gilt als 2 CCDs mit
je 8 Kernen und SMT, wie bis 0.33.0 fest eingebaut. Die Option `--aufbau 2x6x2` (CCDs x Kerne x Threads) ersetzt die
Erkennung nur für die Anzeige eines Plans; mit `--start ja` wird sie abgelehnt.

**Was dem Aufbau folgt:**

- Kernzahl überall (`Program.Cpu`); `SearchPlan` trägt `CcdCount` und `CoresPerCcd` und steht so in `lauf.json`. Läufe
  aus früheren Versionen nennen den Aufbau nicht und gelten als 2 x 8. Ein Lauf wird nur auf einem Prozessor mit
  demselben Aufbau fortgesetzt oder übernommen. Der Konfigurations-Hash für 16 Kerne ist unverändert.
- Startwert je CCD: Das Menü fragt so viele Werte ab, wie CCDs erkannt sind.
- Lastprofil (`LoadChangeProfile`): Kernpaare bestehen aus je einem Kern der unteren und der oberen Hälfte der Kerne. Bei
  zwei CCDs ist das je ein Kern aus jedem CCD (wie bisher), bei einem CCD liegen beide im selben CCD. Die Treppe endet
  bei der Kernzahl (6 Kerne: 1, 2, 4, 6; 8: 1, 2, 4, 8; 12: 1, 2, 4, 8, 12; 16: 1, 2, 4, 8, 16). Teillast "halbe Kerne"
  ist bei zwei CCDs ein CCD. Für 16 Kerne ist das Profil Stufe für Stufe dasselbe wie in 0.33.0 (verglichen).
- Bindung der Last: mit SMT beide logischen Prozessoren des Kerns, ohne SMT der eine.
- Speicher: 512 MiB je logischem Prozessor, dazu 2 GiB Reserve als Voraussetzung.
- Taktgrenze: Der beim Start gelesene Wert ist der Anker (`IPlatformPort.Anchor`); geschrieben wird nur vom Anker bis
  200 MHz darüber und nie über 5950 MHz. Vor 0.34.0 war der Bereich fest 5750 bis 5950 MHz. `zen-write-test` geht
  ebenfalls vom gelesenen Wert aus (vorher nur von 5750 MHz) und schreibt gelesenen Wert + 25 MHz und zurück.
- Übertragungsblatt: Zeile zur Lage der CCDs und Zahl der Spalten folgen dem Aufbau.

**Unverändert für alle Modelle:** Vor der Suche Kernzuordnung durch Messung (CO auf einem Kern senken, Taktgewinn muss
an diesem Kern erscheinen), Zurücklesen nach jedem Schreiben, Wertebereiche für CO und Curve Shaper, Ende auf den
Ausgangswerten.

**Offen, nur auf der jeweiligen Hardware zu klären:**

- Ob APIC-IDs und L3-Angaben auf jedem Modell und Mainboard den erwarteten gleichmäßigen Aufbau ergeben. Wenn nicht,
  startet kein Lauf.
- Ob ryzen-smu-cli auf Modellen mit 6 Kernen je CCD die Kerne so zählt wie Windows. Dort sind von 8 Kernplätzen je CCD
  zwei nicht belegt; das Werkzeug zählt laut Quelltext die belegten der Reihe nach. Stimmt die Zählung nicht, scheitert
  die Kernzuordnung und die Suche beginnt nicht.
- Ob die Schwelle der Kernzuordnung (Taktgewinn bei gesenktem CO) auf Modellen ohne 3D-V-Cache oder mit kleinerer
  Taktgrenze erreicht wird. Sie stammt vom 9950X3D. Wird sie nicht erreicht, beginnt die Suche nicht.
- Ob Taktgrenze und Curve Shaper auf den anderen Modellen im selben Format gelesen und geschrieben werden (dieselbe
  Befehlstabelle in ZenStates-Core, aber nur am 9950X3D belegt).
- Betrieb mit ausgeschaltetem SMT und alle Lastprofile für 6, 8 und 12 Kerne: nur an der nachgebildeten CPU gelaufen.
  Die festen Zeiten und Schwellen des Verfahrens stammen vom 9950X3D.
- Vorschaubilder im Paket zeigen weiter 16 Kerne.

## Ab 0.34.1: Paket ohne WinIo

- Aus dem Ordner `ryzen-smu-cli` sind `WinIo32.dll`, `WinIo32.sys` und `WinIo32.LICENSE.txt` entfernt, weil die
  WinIo-Lizenz keine freie Weitergabe gestattet. `tools-manifest.json` führt sie nicht mehr unter `Files`, sondern
  mit Begründung unter `Removed`. Die Prüfung der Hilfsprogramme (Menüpunkt 9, vor jedem Lauf) verlangt sie nicht
  mehr und meldet sie als unerwartet, falls sie wieder im Ordner liegen.
- Die Dateien sind 32-Bit-Dateien, die das 64-Bit-Programm `ryzen-smu-cli.exe` nicht laden kann. Belegt durch
  Dateityp und Quelltext von ZenStates-Core, unter Windows für dieses Paket noch nicht bestätigt.
- Programmcode, Suchverfahren, Konfiguration und Laufdateien sind gegenüber 0.34.0 unverändert; Läufe lassen sich
  fortsetzen. Geändert sind nur Versionsnummer, Manifest, README und die Lizenzübersichten.

## Ab 0.34.2: Urhebervermerk

- Der Urhebervermerk lautet jetzt "Copyright (C) 2026 mi271" (Programm, Dateieigenschaften, README, Readme.txt,
  Lizenzübersicht). Sonst ist gegenüber 0.34.1 nur die Versionsnummer geändert; Läufe lassen sich fortsetzen.
