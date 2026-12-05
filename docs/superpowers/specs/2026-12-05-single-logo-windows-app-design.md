# Single-Logo Windows App Launch Design

**Date:** 2026-12-05  
**Size:** Small change  
**Status:** Draft (awaiting user approval)

## Intent & Why
Turn **Suryacast 4K** from a folder of loose `.dll`/`.bat`/`.exe` files into a Windows application that launches with one click from a single **Suryacast 4K** logo on the Desktop and Start Menu—no installer wizard and no `.bat` scripts—and opens ready to connect over USB or Wi-Fi.

## Approaches Considered
1. **Desktop & Start Menu Logo Shortcuts + Embedded App Icon on Unpacked `release/` (Picked)**
   - Embeds a multi-resolution `Suryacast.ico` (`16x16`, `32x32`, `48x48`, `256x256`) into `Suryacast.exe` and `MainWindow.xaml`, publishes cleanly to `release/`, and creates **Suryacast 4K** shortcuts in the user's Desktop and Start Menu pointing directly to `release/Suryacast.exe`.
   - **Why:** Starts instantaneously (FFmpeg DLLs, `adb.exe`, and `app-debug.apk` stay directly readable in `AppDomain.CurrentDomain.BaseDirectory`), requires no installer wizard, and appears with a clean icon in Taskbar, Alt+Tab, Start Menu search, and Desktop.
2. **Full `Suryacast4K-Setup.exe` Installer**
   - Registers Add/Remove Programs and installs into `%LocalAppData%\Programs\Suryacast 4K\`. Deferred per user request ("launch by single logo, not installer").
3. **Portable Single-File `Suryacast.exe` (`PublishSingleFile`)**
   - Extracts ~55 MB of native DLLs/tools into `%TEMP%` on cold start and requires custom extraction logic in `AdbService`. Rejected due to slower cold launch and unnecessary complexity.

## Goals
- **Single Suryacast 4K Logo:** Add `windows/src/Suryacast.App/Assets/Suryacast.ico` wired to `<ApplicationIcon>` in `Suryacast.App.csproj` and `Icon` on `MainWindow.xaml`.
- **Single-Instance Click Behavior:** Guard `App.xaml.cs` with a named `Mutex` + named-pipe / window-activation signal so clicking the **Suryacast 4K** logo while the app is already open focuses the existing window instead of opening a duplicate instance that fails to bind port `7777`.
- **One-Click Phone Setup Inside the App:** When clicking **Install Phone App** (`BtnDeployPhone_Click` in `MainWindow.xaml.cs`) without a USB-debugging device attached, automatically open an in-app QR code & browser download dialog powered by `ApkHttpServer` (`port 8889`), eliminating reliance on `Start-Phone-Download-Link.bat`.
- **Ready-to-Use Desktop & Start Menu Launch:** Publish updated `Suryacast.exe` into `release/` and create **Suryacast 4K** shortcuts on the Windows Desktop and Start Menu pointing directly to `release/Suryacast.exe`.

## Non-Goals & Anti-Goals
- **Non-Goals:** No `Setup.exe` installer, no uninstaller entry, and no changes to the Android APK (`android/`).
- **Anti-Goals:** Console/CMD windows flashing on launch, duplicate `Suryacast.exe` processes failing on port `7777`, or slow temp extraction delays.

## Constraints & Implementation Notes
- Unpacked files remain inside `release/` (including `adb.exe`, `app-debug.apk`, FFmpeg DLLs, and `Suryacast.exe`) so `AdbService` and `VideoDecoder` work unchanged with zero startup overhead.
- Shortcuts point directly to `release/Suryacast.exe` (keeping a single clean Desktop/Start Menu **Suryacast 4K** icon without requiring `.bat` wrappers).
- Desktop and Start Menu `.lnk` shortcuts carry a working-directory (`WorkingDirectory`) set to `release\` so `Suryacast.exe` always resolves native DLLs and `app-debug.apk` reliably.
