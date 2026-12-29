# Hinweis zu diesem Repository

Jeder Commit mit Tag `vX.Y.Z` entspricht dem Inhalt des Pakets `CoTuner-X.Y.Z.zip`, mit diesen Ausnahmen:

- Nicht enthalten sind die gebauten Dateien (`app/`, `CoTuner.exe`) und die unverändert beigelegten Fremdprogramme
  (`y-cruncher/`, `ryzen-smu-cli/`). Ein Klon ist deshalb allein nicht lauffähig.
- Hinzugekommen sind nur diese Datei und `.gitignore` im Hauptordner.
- Der Urhebervermerk ist im Repository für alle Versionen einheitlich "mi271". In den Paketen steht er so ab 0.34.2.

Die vollständigen, lauffähigen Pakete liegen derzeit nicht in diesem Repository und hängen auch nicht an Releases. Die
Prüfsumme (SHA-256) des jeweiligen ZIPs steht in der Commit-Nachricht. `tools-manifest.json` nennt die Prüfsummen aller
Dateien der Fremdprogramme.

Bauen: siehe `README.md`, Abschnitt "Selbst bauen", und `Quelltext/paket-bauen.sh`.
