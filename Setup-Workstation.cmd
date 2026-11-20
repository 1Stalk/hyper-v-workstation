@echo off
setlocal
title Hyper-V Workstation - First-Time Setup Wizard
cd /d "%~dp0"

set "APP_EXE=%~dp0dist\HyperVWorkstation.exe"

if exist "%APP_EXE%" (
    start "" "%APP_EXE%" --setup %*
    exit /b 0
)

where dotnet >nul 2>&1
if %errorlevel% equ 0 (
    echo [*] First launch: building native Hyper-V Workstation UI...
    dotnet build "%~dp0src\HyperVWorkstation\HyperVWorkstation.csproj" -c Release -o "%~dp0dist" --nologo
    if exist "%APP_EXE%" (
        start "" "%APP_EXE%" --setup %*
        exit /b 0
    )
)

echo [*] Falling back to legacy PowerShell Setup Wizard...
powershell.exe -NoProfile -ExecutionPolicy Bypass -STA -File "%~dp0scripts\Setup-Workstation.ps1"
if %errorlevel% neq 0 (
    echo.
    echo An error occurred while running Setup Wizard.
    pause
)
endlocal
