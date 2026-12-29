@echo off
rem CoTuner per Doppelklick. Diese Datei oeffnet nur ein PowerShell-Fenster mit Administratorrechten (normale
rem Windows-Abfrage) und startet darin das Auswahlmenue. PowerShell 7 (pwsh), falls vorhanden, sonst Windows
rem PowerShell 5.1. Es wird keine Skriptdatei ausgefuehrt und keine Windows-Einstellung geaendert, auch nicht die
rem Ausfuehrungsrichtlinie von PowerShell. Das PowerShell-Fenster bleibt nach dem Ende offen.
setlocal
set "COTUNER_DLL=%~dp0app\cotuner.dll"
if not exist "%COTUNER_DLL%" (
  echo Die Datei "%COTUNER_DLL%" fehlt. Das Paket bitte vollstaendig entpacken.
  pause
  exit /b 1
)
where dotnet >nul 2>&1
if errorlevel 1 (
  echo Die .NET Runtime fehlt: Der Befehl "dotnet" wurde nicht gefunden.
  echo Benoetigt wird die .NET Runtime 10 oder neuer, x64: https://dotnet.microsoft.com/download
  pause
  exit /b 1
)
set "COTUNER_PS=powershell"
where pwsh >nul 2>&1 && set "COTUNER_PS=pwsh"
rem Laeuft dieses Fenster schon mit Administratorrechten, startet das Menue hier, in PowerShell, ohne neues Fenster.
net session >nul 2>&1
if not errorlevel 1 (
  "%COTUNER_PS%" -NoLogo -NoProfile -Command "& dotnet $env:COTUNER_DLL menu"
  exit /b
)
echo CoTuner oeffnet ein PowerShell-Fenster mit Administratorrechten. Windows fragt jetzt danach.
powershell -NoProfile -Command "$q=[string][char]39; $c='& dotnet '+$q+$env:COTUNER_DLL.Replace($q,$q+$q)+$q+' menu'; Start-Process -FilePath $env:COTUNER_PS -Verb RunAs -ArgumentList '-NoLogo','-NoProfile','-NoExit','-Command',$c"
if errorlevel 1 (
  echo.
  echo Das Fenster konnte nicht geoeffnet werden, oder die Abfrage wurde abgelehnt. CoTuner wurde nicht gestartet.
  echo Ersatzweg: PowerShell als Administrator oeffnen und eingeben:
  echo   dotnet "%COTUNER_DLL%" menu
  pause
)
