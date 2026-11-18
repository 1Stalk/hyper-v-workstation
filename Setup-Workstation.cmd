@echo off
title Hyper-V Workstation - First-Time Setup Wizard
cd /d "%~dp0"
powershell.exe -NoProfile -ExecutionPolicy Bypass -STA -File "%~dp0scripts\Setup-Workstation.ps1"
if %errorlevel% neq 0 (
    echo.
    echo An error occurred while running Setup Wizard.
    pause
)
