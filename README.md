# Suryacast 4K (VoidCast)

**Low-latency Android-to-Windows screen mirroring & internal audio capture for gaming and OBS Studio.**

> **Downloads:** Grab **`VoidCast-Setup-v*.exe`** (1-click Windows installer), **`VoidCast-Windows-x64-v*.zip`** (portable ZIP), and **`VoidCast-Android-v*.apk`** from [GitHub Releases](https://github.com/SuryAcodes712/VoidCast/releases).

---

## Features

- **Windows Desktop Receiver (`Suryacast 4K`)**
  - Auto-starts listening on launch (`8888` video, `8886` audio control, `8887` UDP auto-discovery)
  - Custom app logo with single-instance window focus (re-clicking the icon brings the open window to the front)
  - Hardware-accelerated video decoding (FFmpeg + D3D11 YUV shaders) and low-latency audio playback (NAudio AAC/PCM)
  - **OBS Clean Mode (`F11`)** hides toolbars, metrics, and borders for a clean OBS **Window Capture** source
  - Presets up to **4K UHD @ 120 FPS**, **Quality Enhance**, **Always on Top**, and **Forward PC Mouse to Phone**
  - Automatic USB phone setup (SHA-256 APK update + ADB audio bridge) plus an in-app **QR Code / Browser APK Installer** (`8889`) fallback over Wi-Fi

- **Android Companion (`com.suryacast.companion`)**
  - `MediaProjection` H.264 / HEVC streaming with live portrait/landscape auto-rotation tracking
  - Guided **Permissions & Setup** checklist (Notifications, Microphone/Capture permission, Battery Optimization, and Accessibility for PC mouse touch control)
  - USB (`adb`) audio routing on Android 13–16 for silent phone speakers and game + VoIP (`VOICE_COMMUNICATION`) capture

---

## How to Use

### 1. Install & Open on Windows
- **From GitHub Releases (1-Click Setup):** Download **`VoidCast-Setup-v*.exe`** from [Releases](https://github.com/SuryAcodes712/VoidCast/releases) and double-click it — it installs to `%LocalAppData%\Programs\VoidCast`, creates **Desktop** and **Start Menu** **Suryacast 4K** icons, registers in **Installed apps**, and launches automatically.
- **Portable / Local:** Launch **Suryacast 4K** from your **Desktop** / **Start Menu** icon (or unzip **`VoidCast-Windows-x64-v*.zip`** and run `Suryacast.exe`).
- The app opens straight into listening mode (`Stop Listening` active, status `"Ready — waiting for phone connection..."`).

### 2. Connect Your Phone

#### Option A: USB Mode *(Recommended for gaming audio & voice chat)*
1. Connect your Android phone to the PC via USB cable and set the USB mode on the phone to **File Transfer** (on Xiaomi/POCO, swipe down the notification shade and switch away from *Charging only*).
2. Enable **USB Debugging** in Android Developer Options and accept the RSA prompt on your phone.
3. Suryacast automatically verifies/installs the companion app, configures ADB audio routing, and launches the phone app.
4. On first use on the phone, complete the **Permissions & Setup** prompts and approve screen capture to start streaming.

#### Option B: Wi-Fi / Hotspot Mode *(No USB Debugging needed)*
1. Connect your PC and Android phone to the same Wi-Fi network or mobile/USB hotspot.
2. If the companion app is not installed on the phone yet, click **📱 Install Phone App** in the top bar — when no USB-debugging device is found, Suryacast opens a **QR Code** popup so you can scan it or open the `http://<pc-ip>:8889/` link in your phone browser to download and install the APK.
3. Open **Suryacast** on your phone, find/connect to your PC, and approve screen capture.

| Capability | USB Mode (ADB) | Wi-Fi / No Developer Mode |
| --- | :---: | :---: |
| Screen Mirroring (Video + Auto-Rotate) | Yes | Yes |
| PC Mouse Touch Control (Accessibility) | Yes | Yes |
| Game / Media Playback Audio | Yes | Yes (Android 10+ standard playback apps) |
| Mute Phone Speaker + Capture In-Game Voice Chat | Yes | No *(blocked by Android OS without ADB/Root)* |

### 3. Capture in OBS Studio & Controls
- **Quality Presets:** Select a preset under **Streaming Quality Preset** (`1080p @ 60 FPS`, `Native / 1440p+ @ 60 FPS`, `4K UHD @ 60 FPS`, or `4K UHD @ 120 FPS`) and click **Apply Preset to Phone**.
- **OBS Clean Mode:** Click **🎬 OBS Clean Mode (F11)**, press `F11`, or double-click the video area to strip all UI borders (`Esc` or double-click again to exit). In OBS Studio, add a **Window Capture** source and select **Suryacast 4K**.
- **Mouse Touch Control:** Enable **Forward PC Mouse to Phone** (requires **Touch Control / Accessibility** enabled on Android).
- **Quick Menu:** Right-click anywhere inside the video viewport to toggle OBS Clean Mode, **Always on Top**, or switch presets.

---

## Project Structure

```text
├── android/      Android Companion app (Kotlin, minSdk 24, targetSdk 34)
├── windows/      Windows WPF receiver, core networking/ADB library, and xUnit tests (.NET 8)
├── docs/         Design specifications and implementation plans
├── CONTEXT.md
├── HOW_TO_BUILD.md
├── DEPLOYMENT.md
└── AUTOMATIC_CONNECTION.md
```

*(Note: local build outputs such as `release/` and `*.apk` are excluded via `.gitignore`.)*

---

## Building & Running Tests from Source

### Prerequisites
- **Windows:** .NET 8.0 SDK (plus FFmpeg native DLLs in `windows/native/` and `adb.exe` + `app-debug.apk` in `release/` for full deployment)
- **Android:** JDK 17+ and Android SDK (or Android Studio)

### Windows Tests & Publish
```powershell
dotnet test windows/tests/Suryacast.Core.Tests/Suryacast.Core.Tests.csproj
dotnet publish windows/src/Suryacast.App/Suryacast.App.csproj -c Release -r win-x64 -o release
```

### Android Tests & APK Build
```powershell
cd android
.\gradlew.bat testDebugUnitTest assembleDebug
```
Output APK: `android/app/build/outputs/apk/debug/app-debug.apk` (copy into `release/app-debug.apk` for Windows auto-deploy and QR install).

### Desktop & Start Menu Shortcut (Optional)
After publishing to `release/`, create Windows `.lnk` shortcuts pointing to `release\Suryacast.exe` with `WorkingDirectory` set to `release\` and `IconLocation` set to `release\Suryacast.exe,0` so **Suryacast 4K** launches directly from your Desktop or Start Menu.

---

## Troubleshooting

- **Phone not detected over USB:** Ensure **File Transfer** is selected (not *Charging only*), **USB Debugging** is enabled, and accept the *"Allow USB debugging"* prompt on your phone.
- **QR code / Wi-Fi fails to connect:** Confirm both devices are on the same Wi-Fi/hotspot subnet and allow **Suryacast 4K** through Windows Defender Firewall if prompted.
- **Missing audio during in-game voice chat (e.g., BGMI):** Connect via **USB Mode (ADB)** so Suryacast's shell `AdbAudioServer` bridge can route playback and voice communication cleanly without phone speaker leak.
