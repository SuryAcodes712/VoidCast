# Suryacast 4K — Zero-USB-Debugging `scrcpy`-Grade Mirroring Design

**Date:** 2026-12-02  
**Status:** Ready for User Approval

---

## 1. Intent & Why

End users want **Suryacast 4K** to mirror mobile games and apps to a Windows PC with the smoothness, visual sharpness, low latency, and clean internal audio of `scrcpy --audio-source=playback`, **without**:
- Enabling **USB Debugging** / Developer Options on Android
- Typing terminal commands
- Giving up the two-application workflow (Windows desktop GUI + Android companion app)
- Losing Android 14+'s native **"Share a single app or entire screen"** picker

This is a **full-project pipeline upgrade** across the Windows receiver (`windows/src/Suryacast.App` and `Suryacast.Core`) and the Android companion (`android/app`).

---

## 2. Approaches Considered

1. **Hybrid Engine (Embedded `scrcpy 5.0.1` + Suryacast GUI & Lightweight Companion):**
   - *Trade-off:* Instant `scrcpy` smoothness and audio, **but** strictly requires USB/Wireless Debugging (ADB) and bypasses Android's "Share a single app or entire screen" chooser.
2. **Upgraded Native Two-App Pipeline *(Selected)*:**
   - *Trade-off:* Keeps the native Android companion (`MediaProjection` + `createConfigForUserChoice()`) so it works **without USB Debugging** and prompts for **Single App vs. Entire Screen**, while replacing CPU WPF rendering, raw shared-socket PCM, and pre-decode packet dropping with GPU YUV presentation, AAC-LC audio on a separate stream, and UDP + QR discovery. Games that forbid `AudioPlaybackCapture` remain subject to Android OS policy.
3. **Pure `scrcpy` GUI Wrapper (Desktop Only):**
   - *Trade-off:* Simplest over USB, **but** eliminates the Android companion app and still requires USB Debugging.

**Selection Rationale:** Option 2 is the only path that satisfies both hard user requirements—**no USB Debugging** and **Android's Single App / Entire Screen prompt**—while eliminating the pipeline bottlenecks responsible for Suryacast's past lag and visual glitches.

---

## 3. Goals, Non-Goals & Anti-Goals

### Goals
1. **Zero USB Debugging Requirement:** Pairing, APK installation, mirroring, and audio work out-of-the-box over Wi-Fi (and over USB Tethering) using only normal Android app permissions. (If USB Debugging happens to be enabled, `adb reverse` can remain an optional accelerator, never a requirement or blocker.)
2. **Native "Single App or Entire Screen" Prompt:** Keep `MediaProjectionConfig.createConfigForUserChoice()` on Android 14+ (standard projection prompt on Android 10–13) so the user chooses per session whether to share one game/app or the entire screen.
3. **`scrcpy`-Grade Video Smoothness & Clarity:** Eliminate macroblock smearing, motion jitter, still-frame stalls, and CPU conversion overhead by decoding every compressed frame in order and presenting YUV frames via GPU hardware rendering inside the existing WPF UI (including OBS Clean Mode `F11`).
4. **Clean, Synchronized Internal Audio:** Replace raw uncompressed PCM over a shared video lock with compressed AAC-LC / Opus audio sent over a dedicated non-blocking stream/queue and smooth adaptive playback buffering.
5. **Zero-Friction End-User Setup:** Fix virtual adapter IP selection (e.g., VirtualBox `192.168.56.1`), add instant UDP LAN discovery + an in-app QR code on Windows for 1-scan APK download and PC pairing, and make the Android UI minimal and automatic.
6. **Optional Touch/Mouse Control Without ADB:** Support PC mouse-to-touch injection via an optional Android `AccessibilityService` when enabled by the user.

### Non-Goals
- Bypassing Android OS security restrictions on non-rooted devices without ADB (e.g., silently starting `MediaProjection` without the user tapping the Android system dialog, or forcing audio capture on games that explicitly set `ALLOW_CAPTURE_BY_NONE`).
- Bundling `scrcpy-server` as the primary transport (since `scrcpy` strictly requires ADB/USB Debugging).

### Anti-Goals
- Dropping compressed H.264/HEVC P-frames in a pre-decode queue (causes decoder reference corruption and pixel smearing).
- Performing CPU `YUV -> BGRA` conversion and multi-buffer copies on the UI path at 60/120 FPS.
- Spamming `adb install` or showing ADB errors to non-developer end users when USB Debugging is off.

---

## 4. Known Constraints (OS & Hardware)

1. **Android `MediaProjection` Dialog:** Without ADB shell privileges, Android always displays the system screen-share confirmation dialog (which gives the user the requested "Single app / Entire screen" choice).
2. **Android `AudioPlaybackCapture` Policy:** Apps/games that allow audio capture (`USAGE_MEDIA`, `USAGE_GAME`, `USAGE_UNKNOWN`) stream cleanly. Games/DRM apps that explicitly opt out in Android (`ALLOW_CAPTURE_BY_NONE`) are muted by the Android OS when USB Debugging is off; Suryacast must handle missing/silent audio gracefully without failing video.
3. **Mouse Control Without ADB:** Injecting touch events from PC requires an Android `AccessibilityService` (`dispatchGesture`), which is strictly opt-in if the user wants remote mouse control; viewing and audio require zero Accessibility setup.

---

## 5. Root Causes Identified in Current Codebase

1. **Pre-decode packet dropping (`VideoDecoder.cs`):** `_decodeQueue` (capacity 2) discards queued compressed packets (`TryTake`), destroying H.264/HEVC inter-frame reference chains and producing macroblock corruption during motion.
2. **CPU-heavy rendering (`VideoDecoder.cs` + `MainWindow.xaml.cs`):** Each frame runs CPU `sws_scale` (`YUV -> BGRA`), `Marshal.Copy` into `_convertedFrameBuffer`, `Marshal.Copy` into `_stagedFrameBuffer`, UI dispatcher scheduling, and another copy into WPF `WriteableBitmap.BackBuffer`.
3. **Socket contention & uncompressed audio (`ScreenCaptureService.kt` + `AudioCaptureEngine.kt` + `AudioPlayer.cs`):** Video frames (up to 30 Mbps) and uncompressed 48 kHz PCM audio (1.536 Mbps, 50 flushed writes/sec) share `synchronized(outputStream)`, causing TCP bursts followed by `AudioPlayer` hitting its 140 ms limit and calling `ClearBuffer()` (robotic chops/clicks).
4. **Slow & misrouted discovery (`ApkHttpServer.cs` + `ServerDiscovery.kt`):** `ApkHttpServer.GetLocalIpAddress()` picks virtual host-only adapters (`192.168.56.1`) over real Wi-Fi LAN IPs, and `ServerDiscovery` sequentially scans up to 254 IPs via TCP connect instead of UDP discovery.
5. **Unwired touch control (`ScreenCaptureService.kt`):** PC sends `TYPE_CONTROL_TOUCH`, but Android has no handler or gesture injector for it.

---

## 6. Target Architecture

### Component Overview
- **Windows (`Suryacast.App` + `Suryacast.Core`)**:
  - **UDP Discovery Responder + QR Pairing (`ApkHttpServer` + `DiscoveryResponder`)**:
    - Filters out virtual/loopback/tunnel NICs (`VirtualBox`, `VMware`, `vEthernet`, `Hyper-V`, `WSL`) and selects the primary LAN/Wi-Fi IPv4 address (with dropdown if multiple real adapters exist).
    - Generates an in-app QR code for `http://<lan-ip>:8889/` (one scan downloads APK in phone browser) and responds immediately to UDP broadcast probes (`SURYACAST_DISCOVER` on UDP port `8887`) with its active control/stream ports and host name.
  - **Dual-Channel / Prioritized Transport (`TcpReceiverServer`)**:
    - Separates video stream and audio/control stream (or accepts independent TCP connections on Video Port `8888` and Audio/Control Port `8886`, or dedicated priority framing) so large I-frames never stall audio packets.
    - Supports both Wi-Fi LAN and USB Tethering seamlessly, plus optional opportunistic `adb reverse` only when an authorized ADB device is already attached (no automatic `adb install` popups or error spam).
  - **Ordered Video Decoder + Hardware GPU Renderer**:
    - **Ordered Decode with Hardware-First Acceleration:** Decoder thread consumes *every* compressed H.264/HEVC packet in strict arrival order (`avcodec_send_packet` -> `avcodec_receive_frame`) with no pre-decode packet dropping. Automatically probes **D3D11VA hardware decoding** at startup (near-zero CPU usage even on integrated Intel HD / low-end laptops) with seamless fallback to low-delay software FFmpeg decoding. Reuses pooled frame buffers (`ArrayPool<byte>`) to eliminate per-frame GC pauses.
    - **Lightweight GPU YUV Presentation & Visual Enhancement (`D3D11` + `D3DImage` inside WPF):**
      - Uploads decoded `YUV420P`/`NV12` planes directly to GPU textures (or keeps D3D11VA surfaces on GPU) and reads `AVFrame.color_range` (`FULL` vs. `LIMITED`) and `colorspace` (`BT.709` vs. `BT.601`) dynamically in the D3D11 shader so blacks, whites, and UI colors match the phone accurately without washed-out contrast.
      - Uses single-pass **hardware bilinear YUV-to-RGB + optional lightweight 5-tap luma Contrast-Adaptive Sharpening** (`Quality Enhance` toggle) instead of heavy multi-tap Bicubic shaders—keeping GPU load minimal on older integrated GPUs while keeping small game text and HUD elements crisp.
      - Preserves WPF overlays (`PlaceholderPanel`, `CleanModeNotice`, right-click context menu, `MouseDown/Move/Up`, and OBS Window Capture / Clean Mode `F11`).
    - **Latest-Frame Drop at Presentation Only (User Choice: `scrcpy`-Style Lowest Lag):** Video frames are presented to the GPU/UI **immediately upon decode** (zero artificial A/V sync delay). If the UI/GPU is busy when multiple decoded frames complete, only the *decoded* display slot is overwritten (`latest frame wins`), keeping visual responsiveness at minimum latency without corrupting decoder reference state.
  - **Compressed Audio Decoder & Adaptive Player:**
    - Decodes incoming AAC-LC frames via FFmpeg `avcodec` + `swresample-5.dll` into 48 kHz stereo PCM (preserving backward compatibility if raw PCM is sent).
    - Runs independently from video presentation with a tight adaptive ring buffer (~30–40 ms target) and smooth drift trimming when buffered audio exceeds ~90 ms—avoiding abrupt `ClearBuffer()` clicks/robotic artifacts without slowing down video frames.

- **Android Companion (`android/app`)**:
  - **UDP Instant Discovery + Camera QR Link (`ServerDiscovery.kt`):**
    - Sends UDP broadcast (`255.255.255.255` and subnet broadcast on port `8887`) + probes `127.0.0.1` (if USB reverse happens to exist) and saved last-known PC IP; discovers PC in <150 ms instead of scanning 254 IPs.
    - **Design Call — No In-App Camera Scanner:** The Windows QR code opens `http://<lan-ip>:8889/` in the phone's system camera/browser for 1-tap APK download (plus a `suryacast://connect?host=<ip>&port=8888` deep-link if UDP broadcast is blocked on a router), alongside a simple manual IP entry field—avoiding `CAMERA` permission prompts and CameraX/MLKit APK bloat.
    - **Design Call — Zero-Prompt Auto-Connect on LAN:** Windows and Android auto-connect on the local LAN/USB-tether without an extra PIN/approval dialog so end users have zero pairing friction; `TYPE_CONTROL_TOUCH` only executes when the user has explicitly enabled both PC Mouse Forwarding and Android Accessibility permission.
  - **Clean Companion UI (`MainActivity.kt`):**
    - Minimal 1-screen experience: shows PC connection status (Wi-Fi / USB), active preset summary synced from Windows, and one **Start Mirroring** button (auto-launches Android 14+ Single App / Entire Screen dialog).
  - **Dedicated Video & Audio Streaming (`ScreenCaptureService.kt`, `VideoEncoder.kt`, `AudioCaptureEngine.kt`):**
    - **High-Quality Video Encoding (Tuned for Both Sharpness & Low-End PCs):**
      - Removes the old `1920`-pixel clamp on high-res presets so **Native / 1440p+ / 4K** presets encode at true sharp resolution (matching physical device aspect ratio with 16-pixel alignment), while keeping a lightweight **1080p @ 60 FPS (H.264 High)** default that every low-end PC decodes effortlessly via hardware acceleration.
      - Defaults to **H.264 High Profile** on the balanced/low-end preset (universally hardware-decoded on old CPUs/iGPUs) and **HEVC Main Profile** on 1440p/4K presets (only auto-selected when PC D3D11VA supports HEVC, or manually chosen). Requests `KEY_COLOR_STANDARD = BT709`, `KEY_COLOR_RANGE = FULL` (when supported), `KEY_MAX_B_FRAMES = 0`, `KEY_PREPEND_HEADER_TO_SYNC_FRAMES = 1` + cached SPS/PPS/VPS, `KEY_REPEAT_PREVIOUS_FRAME_AFTER = 100_000L` (100 ms idle refresh so static screens don't waste CPU/battery), and dynamic `TYPE_KEYFRAME_REQUEST`.
    - **Design Call — Windows Preset Source of Truth & Balanced-High Bitrate Tiers:** Windows sends its active `CmbPreset` in the UDP discovery reply and pushes `TYPE_CONFIG_REQUEST` upon connect (extended with `BitrateKbps`). `VideoEncoder` uses crisp VBR tiers sized so high quality looks sharp without saturating older PCs or Wi-Fi adapters:
      - `1080p @ 60 FPS (Crisp Low-End PC Safe — Default)`: **16 Mbps** (Wi-Fi) / **24 Mbps** (USB/Tether) — H.264 High + GPU Crispness pass
      - `Native / 1440p+ @ 60 FPS (High Quality)`: **24 Mbps** (Wi-Fi) / **35 Mbps** (USB/Tether) — HEVC (if PC HW-supported) / H.264 High
      - `4K UHD @ 60 FPS (Ultra Sharp)`: **35 Mbps** (Wi-Fi) / **48 Mbps** (USB/Tether) — HEVC
      - `4K UHD @ 120 FPS (Pro Gaming PC)`: **45 Mbps** (Wi-Fi) / **65 Mbps** (USB/Tether) — HEVC
      *(Includes a UI "Sharpness Enhance" toggle for crisp HUD/text without extra bitrate.)*
    - **Audio:** Encodes `AudioPlaybackCapture` 48 kHz 16-bit stereo via Android `MediaCodec` (`audio/mp4a-latm` AAC-LC at 128 kbps) and transmits over its own non-blocked audio/control socket (`8886`) so video keyframes never stall audio.
  - **Optional Touch Injection (`SuryacastAccessibilityService.kt`):**
    - Receives `TYPE_CONTROL_TOUCH` from PC and maps normalized `(x, y)` coordinates against current screen dimensions to `GestureDescription` (`ACTION_DOWN/MOVE/UP`). Only active if user opts in to PC Mouse Control and grants Accessibility permission.

---

## 7. Protocol Updates (`SURY` / `SC`)

Keep existing 15-byte `ProtocolConstants` / `Protocol.kt` header compatibility (`MAGIC = 0x5343`) and extend cleanly:
- Add `TYPE_AUDIO_AAC = 0x06` (AAC-LC frames with ADTS or raw frame + `AudioSpecificConfig` packet) alongside existing `TYPE_AUDIO_DATA` (PCM).
- Add `TYPE_KEYFRAME_REQUEST = 0x13` (PC -> Android to force instant IDR sync frame on connect/glitch recovery).
- Transport ports:
  - Video: TCP `8888` (default)
  - Audio + Control: TCP `8886` (or `port - 2`, configurable; fallback to single-port multiplexing if `8886` is blocked)
  - UDP Discovery: `8887`
  - Wi-Fi APK Web & QR Server: `8889`

---

## 8. Builder Scope & Decisions Reserved for Implementation

The following implementation details are left to the builder's plan:
- Exact NuGet package choice for D3D11 + `D3DImage` interop in .NET 8 WPF (`Vortice.Direct3D11` + `Vortice.Direct3D9` / native C++ tiny helper DLL vs `SharpDX` vs `SDL3` if airspace workarounds are preferred — **D3D11 + `D3DImage` is preferred** for seamless WPF overlays and OBS capture).
- QR code generation library or lightweight pure-C# QR generator in `Suryacast.Core`.
- Exact AAC-LC vs Opus choice inside Android `MediaCodec` (AAC-LC is natively supported hardware/software across all Android 8+ devices; Opus requires API 29+ and Ogg/raw framing — AAC-LC is recommended for universal Android compatibility).
- Exact adaptive audio ring-buffer threshold constants and retry/reconnect backoff timings.

---

## 9. Verification Plan (Post-Implementation)

1. Unit tests (`dotnet test windows/Suryacast.slnx`) covering protocol serialization (`TYPE_AUDIO_AAC`, `TYPE_KEYFRAME_REQUEST`), NIC filtering (`GetLocalIpAddress`), and audio/video framing edge cases.
2. Android APK build (`gradlew.bat assembleDebug`) and manual install/download test over Wi-Fi `http://<lan-ip>:8889/` with **USB Debugging turned OFF**.
3. Live game mirroring validation on physical Android device (POCO X6 Pro / Android 14+):
   - Single-app capture selection & full-screen capture selection
   - Fast camera/gameplay motion without macroblock corruption or frame stalls
   - Clean, uninterrupted internal game audio with no robotic clicks
   - Rotation portrait <-> landscape resizing cleanly and OBS Clean Mode (`F11`) capture
