#!/bin/sh
# Baut aus diesem Ordner (Quelltext) das Programm: den Ordner app (portabel) und das Startprogramm CoTuner.exe
# (Windows x64), beide eine Ebene höher im Hauptordner. Aufruf: im Ordner Quelltext "sh paket-bauen.sh".
# Voraussetzung: .NET SDK 10, python3. Mit Versionsangabe ("sh paket-bauen.sh 0.20.1") entsteht zusätzlich
# /tmp/pkg/CoTuner-<v>.zip mit dem ganzen Hauptordner (ohne bin, obj, runs).
set -e
# PathMap: In den gebauten Dateien steht statt des Bauordners der neutrale Pfad /cotuner. zip -X: ohne Benutzerkennungen.
cd "$(dirname "$0")"
rm -rf ../app ../runs runs /tmp/cotuner-winpub
dotnet publish src/CoTuner.Cli -c Release -o ../app -p:UseAppHost=false -p:DebugType=none "-p:PathMap=$PWD=/cotuner"
mv ../app/README.md ../app/ZenStates-Core-README.md
mv ../app/LICENSE ../app/ZenStates-Core-LICENSE.txt
dotnet publish src/CoTuner.Cli -c Release -r win-x64 --self-contained false -o /tmp/cotuner-winpub -p:DebugType=none "-p:PathMap=$PWD=/cotuner"
python3 -I - <<'PY'
data = bytearray(open('/tmp/cotuner-winpub/cotuner.exe', 'rb').read())
old, new = b'cotuner.dll', b'app\\cotuner.dll'
at = data.find(old + b'\x00')
assert at > 0 and data.count(old) == 1, 'Name der Anwendung im Startprogramm nicht eindeutig gefunden'
assert data[at:at + 64].rstrip(b'\x00') == old, 'Feld ist nicht mit Nullen aufgefuellt'
data[at:at + len(new)] = new
assert b'requireAdministrator' in data, 'Manifest fehlt im Startprogramm'
open('../CoTuner.exe', 'wb').write(data)
PY
# Readme.txt entsteht aus der Erklärung des Programms (Menüpunkt 1).
dotnet ../app/cotuner.dll readme --out ../Readme.txt
rm -rf /tmp/cotuner-winpub third_party/ZenStates-Core/bin third_party/ZenStates-Core/obj src/*/bin/Release/net10.0/win-x64 src/*/obj/Release/net10.0/win-x64
echo "app und CoTuner.exe gebaut."
[ -n "$1" ] || exit 0
N="CoTuner-$1"
MAIN=$(cd .. && pwd)
rm -rf /tmp/pkg && mkdir /tmp/pkg && ln -s "$MAIN" "/tmp/pkg/$N"
cd /tmp/pkg
zip -q -r -X "$N.zip" "$N/" -x "*/bin/*" "*/obj/*" "$N/runs/*" "$N/Quelltext/runs/*"
rm "/tmp/pkg/$N"
ls -la /tmp/pkg
