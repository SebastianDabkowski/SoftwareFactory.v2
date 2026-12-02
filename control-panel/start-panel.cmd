@echo off
title SoftwareFactory - Panel operatora
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0start-panel.ps1" %*
if errorlevel 1 (
    pause
    exit /b 1
)
