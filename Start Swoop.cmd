@echo off
set "SWOOP=%~dp0bin\swoop.exe"
if not exist "%SWOOP%" (
  echo Swoop is not built yet: bin\swoop.exe is missing.
  pause
  exit /b 1
)
rem With options such as --check or --once the output stays in this window.
if "%~1"=="" (start "" /d "%~dp0bin" "%SWOOP%") else ("%SWOOP%" %*)
