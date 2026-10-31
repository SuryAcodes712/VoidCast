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

:: 3. Check for connected device
echo [*] Checking for connected Android devices via USB...
"%ADB%" start-server >nul 2>&1

set SERIAL=
for /f "tokens=1,2" %%A in ('"%ADB%" devices') do (
    if "%%B"=="device" (
        set "SERIAL=%%A"
    )
)

if not defined SERIAL (
    echo [!] No Android phone detected in USB debugging mode.
    echo     Please make sure:
    echo       1. Phone is plugged in via USB cable.
    echo       2. USB Debugging is turned ON in Developer Options.
    echo       3. You approved the 'Allow USB debugging' prompt on your phone screen.
    echo.
    pause
    exit /b 1
)

echo [*] Connected Phone Detected: %SERIAL%
echo.

:: 4. Check if app is already installed
echo [*] Checking installation status on phone...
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
        echo [*] New APK version detected (Code or build was updated).
        set "NEED_INSTALL=1"
    ) else (
        echo [OK] App is already installed and up to date! Skipping re-installation.
    )
)

if "!NEED_INSTALL!"=="1" (
    echo [*] Installing / Updating companion app (keeping existing settings)...
    "%ADB%" -s %SERIAL% install -r -d -g "%APK%"
    if !ERRORLEVEL! equ 0 (
        echo [SUCCESS] Companion installed/updated successfully!
        echo !CURRENT_APK_TIME!>"%MARKER%"
    ) else (
        echo [!] Notice: Standard install reported an issue.
        echo     If on Xiaomi/POCO: Make sure 'Install via USB' is enabled in Developer Options.
    )
)

echo.
echo [*] Setting up zero-latency USB tunnel (port 8888)...
"%ADB%" -s %SERIAL% forward tcp:8888 tcp:8888 >nul 2>&1
"%ADB%" -s %SERIAL% reverse tcp:8888 tcp:8888 >nul 2>&1

echo [*] Granting screen recording permissions...
"%ADB%" -s %SERIAL% shell appops set %PACKAGE% PROJECT_MEDIA allow >nul 2>&1
"%ADB%" -s %SERIAL% shell pm grant %PACKAGE% android.permission.RECORD_AUDIO >nul 2>&1
"%ADB%" -s %SERIAL% shell pm grant %PACKAGE% android.permission.POST_NOTIFICATIONS >nul 2>&1

echo [*] Launching Suryacast Companion on phone...
"%ADB%" -s %SERIAL% shell am start -n %PACKAGE%/.MainActivity >nul 2>&1

echo.
echo ======================================================================
echo   [READY] Phone setup complete! You can now start streaming.
echo ======================================================================
echo.
pause
