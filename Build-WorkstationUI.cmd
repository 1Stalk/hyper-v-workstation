@echo off
setlocal
title Building Hyper-V Workstation UI (.NET 8)
cd /d "%~dp0"

where dotnet >nul 2>&1
if %errorlevel% neq 0 (
    echo [ERROR] .NET SDK not found. Install .NET 8+ SDK to build the native UI.
    pause
    exit /b 1
)

echo [*] Building Hyper-V Workstation (.NET 8 + WPF-UI)...
dotnet build "src\HyperVWorkstation\HyperVWorkstation.csproj" -c Release -o "dist"
if %errorlevel% neq 0 (
    echo [ERROR] Build failed.
    pause
    exit /b %errorlevel%
)

echo [+] Build succeeded: dist\HyperVWorkstation.exe
endlocal
