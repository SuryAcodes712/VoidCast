@echo off
title Suryacast 4K - Direct Phone Download Server
cd /d "%~dp0"

echo ======================================================================
echo           Suryacast 4K - Phone Download Server
echo ======================================================================
echo.

set "APK_DIR=%~dp0"
if exist "%~dp0release\app-debug.apk" set "APK_DIR=%~dp0release"

echo [*] Serving APK folder: "%APK_DIR%"
echo.
echo ======================================================================
echo   OPEN THIS LINK IN CHROME ON YOUR POCO PHONE RIGHT NOW:
echo.
echo       http://192.168.1.8:8080/app-debug.apk
echo.
echo ======================================================================
echo.
echo 1. Type the link above into Chrome on your phone.
echo 2. Tap 'Download anyway' if prompted.
echo 3. Tap 'Open' and 'Install'.
echo.
echo [*] Server is active and waiting for your phone to download...
echo [*] Press Ctrl+C anytime to close this window when installed.
echo.

python -m http.server 8080 -d "%APK_DIR%"
pause