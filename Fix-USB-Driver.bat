@echo off
title Suryacast - Fix POCO / Android USB ADB Driver
cd /d "%~dp0"

echo ======================================================================
echo           Suryacast: POCO X7 Pro USB Driver Fix (Auto-Elevated)
echo ======================================================================
echo.

:: Check for Administrator privileges; if not elevated, relaunch with UAC prompt
net session >nul 2>&1
if %errorLevel% neq 0 (
    echo [*] Requesting Administrator privileges...
    powershell -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b 0
)

echo [*] Administrator privileges confirmed.
echo.

:: 1. Remove the Zadig / libwdi driver (oem42.inf and any previous packages)
echo [1/3] Removing blocking Zadig/libusb driver packages...
pnputil /delete-driver oem42.inf /uninstall /force >nul 2>&1
pnputil /delete-driver oem40.inf /uninstall /force >nul 2>&1
pnputil /delete-driver oem25.inf /uninstall /force >nul 2>&1

:: 2. Restart adb server
echo [2/3] Restarting ADB server...
"%~dp0release\adb.exe" kill-server >nul 2>&1
"%~dp0release\adb.exe" start-server >nul 2>&1

echo [3/3] Scanning for connected phone...
"%~dp0release\adb.exe" devices

echo.
echo ======================================================================
echo   IMPORTANT STEPS ON YOUR POCO PHONE:
echo.
echo   1. UNPLUG and RE-PLUG the USB cable now.
echo.
echo   2. Pull down notification shade on phone:
echo      - Tap "Charging this device via USB"
echo      - Switch it to "File Transfer / Android Auto" (MTP)
echo.
echo   3. Look at your phone screen:
echo      - A popup will say: "Allow USB debugging?"
echo      - Check: [x] "Always allow from this computer"
echo      - Tap: "Allow"
echo.
echo   4. In Developer Options:
echo      - "USB debugging" = ON
echo      - "Install via USB" = ON
echo      - "USB debugging (Security settings)" = ON
echo ======================================================================
echo.
pause
