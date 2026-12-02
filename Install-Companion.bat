@echo off
setlocal enabledelayedexpansion
title Suryacast 4K - Smart Phone Installer

echo ======================================================================
echo           Suryacast 4K - Smart Companion Installer
echo ======================================================================
echo.

set "SCRIPT_DIR=%~dp0"

:: 1. Locate adb.exe
set "ADB="
if exist "%SCRIPT_DIR%adb.exe" set "ADB=%SCRIPT_DIR%adb.exe"
if not defined ADB if exist "%SCRIPT_DIR%release\adb.exe" set "ADB=%SCRIPT_DIR%release\adb.exe"
if not defined ADB if exist "%LOCALAPPDATA%\Android\Sdk\platform-tools\adb.exe" set "ADB=%LOCALAPPDATA%\Android\Sdk\platform-tools\adb.exe"
if not defined ADB if exist "X:\Downloads\Suryacast\release\adb.exe" set "ADB=X:\Downloads\Suryacast\release\adb.exe"

if not defined ADB (
    where adb >nul 2>&1
    if !ERRORLEVEL! equ 0 set "ADB=adb"
)

if not defined ADB (
    echo [ERROR] adb.exe was not found. Please ensure Android Platform Tools are installed.
    pause
    exit /b 1
)

:: 2. Locate app-debug.apk
set "APK="
if exist "%SCRIPT_DIR%app-debug.apk" set "APK=%SCRIPT_DIR%app-debug.apk"
if not defined APK if exist "%SCRIPT_DIR%release\app-debug.apk" set "APK=%SCRIPT_DIR%release\app-debug.apk"
if not defined APK if exist "%SCRIPT_DIR%android\app\build\outputs\apk\debug\app-debug.apk" set "APK=%SCRIPT_DIR%android\app\build\outputs\apk\debug\app-debug.apk"

if not defined APK (
    echo [ERROR] app-debug.apk was not found. Please build the Android project first.
    pause
    exit /b 1
)

echo [*] Using ADB: "%ADB%"
echo [*] Using APK: "%APK%"
echo.

:: 3. Check for connected device with smart auto-retry
echo [*] Scanning for connected Android phone...
"%ADB%" start-server >nul 2>&1

set "ATTEMPTS=0"
:DETECT_LOOP
set "SERIAL="
set "UNAUTH="

for /f "tokens=1,2" %%A in ('"%ADB%" devices') do (
    if "%%B"=="device" (
        set "SERIAL=%%A"
    )
    if "%%B"=="unauthorized" (
        set "UNAUTH=%%A"
    )
)

if defined SERIAL goto DEVICE_FOUND

if defined UNAUTH (
    echo.
    echo ======================================================================
    echo   [!] Phone detected [!UNAUTH!], but UNAPPROVED!
    echo ======================================================================
    echo     1. Unlock your phone screen right now.
    echo     2. Look for the prompt: 'Allow USB debugging?'
    echo     3. Check the box '[x] Always allow from this computer'
    echo     4. Tap 'Allow' or 'OK'.
    echo ======================================================================
    echo [*] Waiting for you to tap Allow on your phone...
    ping 127.0.0.1 -n 4 >nul
    set /a ATTEMPTS+=1
    if !ATTEMPTS! lss 20 goto DETECT_LOOP
    pause
    exit /b 1
)

:: Check if phone is connected in Charging Only mode
reg query "HKLM\SYSTEM\CurrentControlSet\Enum\USB" /s /f "VID_2717" >nul 2>&1
if !ERRORLEVEL! equ 0 (
    echo.
    echo ======================================================================
    echo   [!] POCO / Xiaomi Phone is connected, but in CHARGING ONLY mode!
    echo ======================================================================
    echo     Xiaomi phones disable USB Debugging when in 'Charging only'.
    echo.
    echo     PLEASE DO THIS ON YOUR PHONE SCREEN RIGHT NOW:
    echo       1. Swipe down the notification drawer from the top of your phone.
    echo       2. Tap the notification: 'Charging this device via USB'.
    echo       3. Select: 'File Transfer' or 'MTP'.
    echo       4. Check '[x] Always allow from this computer' and tap 'Allow'.
    echo ======================================================================
    echo [*] Waiting for you to switch to File Transfer... [auto-detecting]
    ping 127.0.0.1 -n 4 >nul
    set /a ATTEMPTS+=1
    if !ATTEMPTS! lss 30 goto DETECT_LOOP
)

if not defined SERIAL (
    echo.
    echo [!] No Android phone detected in USB debugging mode.
    echo.
    echo     Troubleshooting:
    echo       1. Ensure USB cable is plugged in firmly.
    echo       2. In Developer Options: 'USB debugging' must be ON.
    echo       3. On phone notification shade: change USB mode to 'File Transfer'.
    echo.
    echo     ------------------------------------------------------------------
    echo     [TIP] NO USB CABLE? INSTALL OVER WI-FI DIRECTLY:
    echo     Open Chrome on your phone and go to:
    echo     http://192.168.1.8:8889
    echo     Tap 'Download Companion APK' and install!
    echo     ------------------------------------------------------------------
    echo.
    pause
    exit /b 1
)

:DEVICE_FOUND
echo.
echo ======================================================================
echo   [OK] Connected Phone Ready: %SERIAL%
echo ======================================================================
echo.

:: 4. Check if app is already installed
echo [*] Checking companion app status on phone...
set "PACKAGE=com.suryacast.companion"
set "INSTALLED=0"

"%ADB%" -s %SERIAL% shell pm list packages %PACKAGE% | findstr "%PACKAGE%" >nul 2>&1
if !ERRORLEVEL! equ 0 (
    set "INSTALLED=1"
)

:: Check APK timestamp against marker
set "MARKER=%SCRIPT_DIR%.last_installed_time_%SERIAL%.txt"
set "CURRENT_APK_TIME="

for %%F in ("%APK%") do set "CURRENT_APK_TIME=%%~tF"

set "PREV_APK_TIME="
if exist "%MARKER%" (
    set /p PREV_APK_TIME=<"%MARKER%"
)

set "NEED_INSTALL=0"
if "!INSTALLED!"=="0" (
    echo [*] App is not installed on phone yet.
    set "NEED_INSTALL=1"
) else (
    if not "!CURRENT_APK_TIME!"=="!PREV_APK_TIME!" (
        echo [*] New build detected [code changed]. Updating without uninstalling...
        set "NEED_INSTALL=1"
    ) else (
        echo [OK] App is already installed and up to date! Skipping re-installation.
    )
)

if "!NEED_INSTALL!"=="1" (
    echo [*] Installing / Updating companion app [flags: -r -d]...
    "%ADB%" -s %SERIAL% install -r -d "%APK%"
    if !ERRORLEVEL! equ 0 (
        echo [SUCCESS] Companion installed/updated successfully!
        echo !CURRENT_APK_TIME!>"%MARKER%"
    ) else (
        echo [!] Notice: If installation was blocked on Xiaomi/POCO:
        echo     Go to Settings -^> Developer Options -^> Turn ON 'Install via USB'.
    )
)

echo.
echo [*] Setting up zero-latency USB tunnel [port 8888]...
"%ADB%" -s %SERIAL% reverse --remove-all >nul 2>&1
"%ADB%" -s %SERIAL% forward --remove-all >nul 2>&1
"%ADB%" -s %SERIAL% reverse tcp:8888 tcp:8888 >nul 2>&1

echo [*] Granting screen recording permissions...
"%ADB%" -s %SERIAL% shell appops set %PACKAGE% PROJECT_MEDIA allow >nul 2>&1
"%ADB%" -s %SERIAL% shell pm grant %PACKAGE% android.permission.RECORD_AUDIO >nul 2>&1
"%ADB%" -s %SERIAL% shell pm grant %PACKAGE% android.permission.POST_NOTIFICATIONS >nul 2>&1

echo [*] Launching Suryacast Companion on phone...
"%ADB%" -s %SERIAL% shell am start -n %PACKAGE%/.MainActivity >nul 2>&1

echo.
echo ======================================================================
echo   [READY] Phone setup complete! Streaming is active.
echo ======================================================================
echo.
pause