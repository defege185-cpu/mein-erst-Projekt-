@echo off
title Dashboard PC
echo.
echo   Lancement du Dashboard PC...
echo.
echo   Windows va demander l'autorisation administrateur : repondez "Oui".
echo   (necessaire pour analyser et reparer Windows)
echo.
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -STA -File "%~dp0DashboardPC.ps1"
if errorlevel 1 pause
