# Fremdbibliotheken im Ordner app

CoTuner bindet genau eine Fremdbibliothek ein: LibreHardwareMonitorLib 0.9.6 (NuGet), unverändert.
Sie bringt weitere Pakete mit. Alle Dateien stammen unverändert von nuget.org.

| Paket | Version | Lizenz laut Paket | Quelle |
|---|---|---|---|
| LibreHardwareMonitorLib | 0.9.6 | MPL-2.0 | https://github.com/LibreHardwareMonitor/LibreHardwareMonitor, Commit 3d331e3370efb858411f19511373eff65a218701 |
| DiskInfoToolkit | 1.1.2 | MPL-2.0 | https://github.com/Blacktempel/DiskInfoToolkit |
| RAMSPDToolkit-NDD | 1.4.2 | MPL-2.0 | https://github.com/Blacktempel/RAMSPDToolkit |
| BlackSharp.Core | laut app\cotuner.deps.json | MPL-2.0 | https://github.com/Blacktempel/BlackSharp |
| HidSharp | 2.6.4 | siehe HidSharp-LICENSE.txt | https://software.seekye.com/hidsharp |
| System.Management, System.IO.Ports, System.CodeDom | 10.0.x | MIT | https://dot.net/ |
| Mono.Posix.NETStandard | 1.0.0 | im Paket nur als Verweis angegeben (https://go.microsoft.com/fwlink/?linkid=869050) | |

CoTuner aktiviert in der Bibliothek ausschließlich die CPU. Die übrigen Pakete werden mitgeliefert,
weil die Bibliothek sie als Abhängigkeit verlangt; CoTuner ruft sie nicht auf.
Der Treiber PawnIO gehört nicht zum Paket. Er muss wie bisher separat installiert sein.

## ZenStates-Core (seit 0.16.0)

- Quelle: https://github.com/irusanov/ZenStates-Core, Commit 66af5ae4871a478e492cef1f65db83c0ce2c41f6 (20.12.2026)
- Lizenz: GPL-3.0, Text in `ZenStates-Core-GPL-3.0.txt`
- Quelltext liegt vollständig unter `Quelltext\third_party\ZenStates-Core` (ohne den Ordner `External` mit den Treiberdateien
  InpOut und WinIo, die CoTuner nicht verwendet). Gebaut wird das Ziel netstandard2.1; es zieht die NuGet-Pakete
  System.Management, System.ServiceProcess.ServiceController, System.IO.FileSystem.AccessControl und
  System.Threading.AccessControl (Microsoft, MIT) nach.
- Verwendung: nur `PawnIo.RyzenSmu` und `SendRsmuCommand` (Lesen und Setzen von Curve Shaper und Taktgrenze). Die
  Klasse `Cpu` wird nicht benutzt.
- Eingebettet in `ZenStates-Core.dll` sind vier signierte PawnIO-Module (`AMDFamily17.bin`, `RyzenSMU.bin`,
  `LpcIO.bin`, `SmbusPIIX4.bin`) aus https://github.com/namazso/PawnIO.Modules, Release 0.2.11, Lizenz LGPL-2.1.
  Lizenztext und Quellenangabe: `Quelltext\third_party\ZenStates-Core\Resources\PawnIo` (`COPYING`, `README`). Der
  Quelltext der Module liegt nicht bei, er steht unter der genannten Adresse. CoTuner lädt davon nur `RyzenSMU.bin`.
- Folge der Lizenz: CoTuner steht deshalb als Ganzes unter der GPL-3.0 (siehe `LICENSE` im Hauptordner); der
  Quelltext liegt im Ordner `Quelltext` bei.
