@echo off
title Suryacast 4K Launcher
cd /d "%~dp0"

echo ======================================================================
echo           Suryacast 4K - Ultra-Fast Mirroring Launcher
echo ======================================================================
echo.

:: 1. Check for EXE
set "PC_EXE=%~dp0windows\src\Suryacast.App\bin\Debug\net8.0-windows\Suryacast.exe"
if not exist "%PC_EXE%" (
    if exist "%~dp0release\Suryacast.exe" set "PC_EXE=%~dp0release\Suryacast.exe"
    if exist "%~dp0Suryacast.exe" set "PC_EXE=%~dp0Suryacast.exe"
)

if not exist "%PC_EXE%" (
    echo [ERROR] Could not find Suryacast.exe!
    echo Please run 'dotnet build windows' first.
    pause
    exit /b 1
)

:: 2. Auto-run Companion Installer if phone connected
if exist "%~dp0Install-Companion.bat" (
    echo [*] Checking for connected phone...
    call "%~dp0Install-Companion.bat"
)

echo.
echo [*] Launching Suryacast 4K Receiver for PC...
start "" "%PC_EXE%"
exit /b 0
