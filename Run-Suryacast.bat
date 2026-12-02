@echo off
title Suryacast 4K Launcher
cd /d "%~dp0"

echo ======================================================================
echo           Suryacast 4K - Ultra-Fast Mirroring Launcher
echo ======================================================================
echo.

:: Locate Suryacast
if exist "%~dp0Suryacast.dll" (
    echo [*] Found PC App: "%~dp0Suryacast.dll"
    echo [*] Launching Suryacast 4K PC Receiver...
    start "" dotnet "%~dp0Suryacast.dll"
    goto :started
)

set "PC_EXE="
if exist "%~dp0Suryacast.exe" set "PC_EXE=%~dp0Suryacast.exe"
if not defined PC_EXE if exist "%~dp0release\Suryacast.exe" set "PC_EXE=%~dp0release\Suryacast.exe"
if not defined PC_EXE if exist "%~dp0windows\src\Suryacast.App\bin\Debug\net8.0-windows\Suryacast.exe" set "PC_EXE=%~dp0windows\src\Suryacast.App\bin\Debug\net8.0-windows\Suryacast.exe"

if not defined PC_EXE (
    echo [ERROR] Could not find Suryacast.exe!
    echo Looked in:
    echo   - %~dp0Suryacast.exe
    echo   - %~dp0release\Suryacast.exe
    echo.
    pause
    exit /b 1
)

echo [*] Found PC App: "%PC_EXE%"
echo [*] Launching Suryacast 4K PC Receiver...
start "" "%PC_EXE%"

:started

echo.
echo ======================================================================
echo   [OK] Suryacast 4K Receiver window is now opening on your screen!
echo ======================================================================
echo.
echo Note: Suryacast PC app will automatically detect your phone, install
echo the companion app, and start 4K streaming.
echo.
ping 127.0.0.1 -n 3 >nul
exit /b 0
