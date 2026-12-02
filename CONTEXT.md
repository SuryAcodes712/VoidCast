# Suryacast 4K — Project Context & Architecture Guide

## 1. Executive Summary

**Suryacast 4K** is a commercial-grade, ultra-low-latency screen mirroring and internal audio streaming system from Android devices to Windows PCs. It is purpose-built for mobile gamers, streamers, and content creators requiring up to 4K resolution at 60 FPS with minimal end-to-end latency (<30 ms over USB).

---

## 2. System Architecture

The project consists of two core components communicating over a custom binary protocol:

```
┌─────────────────────────────────────────┐          ┌─────────────────────────────────────────┐
│           Android Device                │          │               Windows PC                │
│       (Companion Mobile App)            │          │         (Receiver Desktop App)          │
├─────────────────────────────────────────┤          ├─────────────────────────────────────────┤
│ • MediaProjection (Screen Capture)      │          │ • TcpReceiverServer (Port 55555)        │
│ • MediaCodec (H.264 Hardware Encoder)   │          │ • FFmpeg Native Decoder (P/Invoke)      │
│ • AudioPlaybackCapture (Internal Audio) │          │ • WriteableBitmap WPF Video Renderer    │
│ • Dynamic Orientation & Config Handler  │───TCP───▶│ • NAudio Wasapi Audio Player            │
│ • UDP Beacon Discovery (Port 55554)     │          │ • AdbService (USB Device Auto-Setup)    │
│ • System Notification & Native Prompts  │          │ • ApkHttpServer (Wi-Fi QR Code Download)│
└─────────────────────────────────────────┘          └─────────────────────────────────────────┘
```

---

## 3. Technology Stack

### Android Companion App (`/android`)
- **Language / Toolchain**: Kotlin, Android Gradle Plugin, Gradle Wrapper.
- **SDK Target**: Min SDK 26 (Android 8.0 Oreo), Target SDK 34/35 (Android 14/15).
- **Core APIs**:
  - `MediaProjectionManager`: Captures screen display content.
  - `MediaProjectionConfig.createConfigForUserChoice()`: Native Android 14+ permission dialog allowing user to choose between sharing **A single app** or the **Entire screen**.
  - `MediaCodec`: Hardware-accelerated H.264 video encoding with dynamic SPS/PPS generation.
  - `AudioRecord` + `AudioPlaybackCaptureConfiguration`: Captures internal device audio at 48 kHz stereo (Android 10+).
  - `ForegroundService` with `FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION`: Ensures persistent streaming with an active notification featuring an instant **"Stop Mirroring"** action.
  - `DatagramSocket`: UDP broadcast beacon client for zero-touch local network discovery.

### Windows Receiver App (`/windows`)
- **Language / Framework**: C# .NET 8.0, WPF (Windows Presentation Foundation), x64 architecture.
- **Projects**:
  - `Suryacast.App`: Desktop GUI, WPF controls, DirectX-compatible `WriteableBitmap` rendering, NAudio playback.
  - `Suryacast.Core`: Networking, binary protocol deserializer, ADB management, Wi-Fi HTTP APK server, metrics pipeline.
  - `Suryacast.Core.Tests`: xUnit unit test suite.
- **Dependencies & Native Binaries**:
  - `FFmpeg.AutoGen` + FFmpeg 7.x 64-bit DLLs (`avcodec-61.dll`, `avutil-59.dll`, `swscale-8.dll`, `swresample-5.dll`, `zlib.dll`, `libx264-164.dll`).
  - `NAudio`: Low-latency audio playback buffer.
  - Google Android Platform-Tools: Embedded `adb.exe`, `AdbWinApi.dll`, `AdbWinUsbApi.dll`.

---

## 4. Binary Framing Protocol (`SURY`)

All streaming data between Android and Windows runs over TCP port `55555` using a unified 18-byte binary frame header:

| Field | Size | Type | Description |
|---|---|---|---|
| **Magic** | 4 bytes | ASCII | `0x53 0x55 0x52 0x59` ("SURY") |
| **PacketType** | 1 byte | Byte | `0x01` = Config, `0x02` = Video, `0x03` = Audio, `0x04` = KeepAlive, `0x05` = Disconnect |
| **PayloadLength** | 4 bytes | Int32 (Big-Endian) | Size in bytes of the following payload data |
| **Timestamp** | 8 bytes | Int64 (Big-Endian) | Presentation timestamp in milliseconds |
| **Flags** | 1 byte | Byte | Bit 0: `0x01` = Keyframe (I-frame) |
| **Payload** | N bytes | Raw Bytes | Video NAL units, audio PCM bytes, or UTF-8 JSON configuration |

---

## 5. Directory Structure & Key Files

```
Suryacast4K/
├── android/                                 # Android Companion Project
│   ├── app/src/main/
│   │   ├── AndroidManifest.xml              # Service declarations & foreground types
│   │   ├── java/com/suryacast/companion/
│   │   │   ├── MainActivity.kt              # UI & MediaProjection user-choice prompt
│   │   │   ├── ScreenCaptureService.kt      # Foreground service, auto-rotation & notification
│   │   │   ├── VideoEncoder.kt              # MediaCodec H.264 hardware pipeline
│   │   │   ├── AudioCaptureEngine.kt        # Internal audio capture pipeline
│   │   │   ├── ServerDiscovery.kt           # UDP beacon auto-discovery
│   │   │   └── Protocol.kt                  # Binary frame builder
│   │   └── res/layout/activity_main.xml     # Clean, modern companion UI
│   └── build.gradle
│
├── windows/                                 # Windows .NET 8 Project
│   ├── Suryacast.slnx                       # Solution definition
│   ├── native/                              # 64-bit FFmpeg native DLLs
│   ├── src/
│   │   ├── Suryacast.App/
│   │   │   ├── MainWindow.xaml[.cs]         # WPF UI & display window auto-resizing
│   │   │   ├── Audio/AudioPlayer.cs         # NAudio playback engine
│   │   │   └── Rendering/VideoDecoder.cs    # FFmpeg H.264 software/hardware decoder
│   │   └── Suryacast.Core/
│   │       ├── Adb/AdbService.cs            # Device detection, APK install, reverse port
│   │       ├── Adb/ApkHttpServer.cs         # Local HTTP server for Wi-Fi download link
│   │       ├── Protocol/                    # SURY frame serializer & control messages
│   │       └── Transport/TcpReceiverServer.cs# TCP listener & frame dispatcher
│   └── tests/Suryacast.Core.Tests/          # Protocol & transport unit tests
│
├── release/                                 # Ready-to-run distribution directory
│   ├── Suryacast.exe                        # Self-contained Windows receiver
│   ├── app-debug.apk                        # Compiled Android companion APK
│   ├── adb.exe & DLLs                       # Bundled ADB tools
│   ├── avcodec-61.dll & native DLLs         # Bundled FFmpeg libraries
│   └── Run-Suryacast.bat                    # Standalone execution launcher
│
├── Run-Suryacast.bat                        # Root launcher script
├── Install-Companion.bat                    # ADB companion installer script
├── Fix-USB-Driver.bat                       # USB/ADB troubleshooting tool
├── Start-Phone-Download-Link.bat            # Standalone Wi-Fi APK download server
├── README.md                                # General user instructions
├── HOW_TO_BUILD.md                          # Detailed build procedures
└── CONTEXT.md                               # This file
```

---

## 6. Key Workflows & Features

### 1. Automatic Zero-Touch Connection (USB)
1. User connects Android phone with USB Debugging enabled and starts Suryacast on PC.
2. `AdbService` automatically detects the device ID.
3. It checks whether `com.suryacast.companion` is installed. If absent or outdated, it automatically installs `app-debug.apk`.
4. Executes `adb reverse tcp:55555 tcp:55555`.
5. Prompts the phone directly to bring up the screen-casting dialog (`MainActivity`).

### 2. Native Screen Share Mode (Android 14+)
- Utilizes `MediaProjectionConfig.createConfigForUserChoice()`.
- Android natively presents the user with choices:
  - **Single App**: User selects a specific app to cast.
  - **Entire Screen**: Mirrored display of the whole device.

### 3. Screen Auto-Rotation
- When device orientation changes (Portrait $\leftrightarrow$ Landscape), `ScreenCaptureService` automatically detects the change.
- `VideoEncoder` resets the `VirtualDisplay` to match new aspect ratio/dimensions and requests an immediate keyframe.
- PC's `VideoDecoder` and `MainWindow` recalculate aspect ratio dynamically and resize the rendering canvas smoothly without restart.

### 4. Continuous Re-Listening & Start/Stop Controls
- Stopping listening on the PC stops capture gracefully and clears memory buffers.
- Restarting listening sends an intent to wake up the companion app on the connected phone so the user can immediately resume mirroring.
- An ongoing notification on the phone allows stopping casting at any time with a single tap.

---

## 7. Build and Verification Instructions

### Building Android Companion
From repo root:
```bash
cd android
./gradlew.bat assembleDebug
```
Output: `android/app/build/outputs/apk/debug/app-debug.apk` (copied to `release/app-debug.apk`).

### Building Windows Receiver
From repo root:
```bash
cd windows
dotnet build Suryacast.slnx
```

### Running Unit Tests
```bash
dotnet test windows/Suryacast.slnx
```

### Publishing Standalone Release
```bash
dotnet publish windows/src/Suryacast.App/Suryacast.App.csproj -c Release -r win-x64 --self-contained true -o release/
```
