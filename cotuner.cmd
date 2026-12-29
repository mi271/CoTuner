@echo off
rem Startet CoTuner aus dem Unterordner app. Aendert nichts am System.
dotnet "%~dp0app\cotuner.dll" %*
