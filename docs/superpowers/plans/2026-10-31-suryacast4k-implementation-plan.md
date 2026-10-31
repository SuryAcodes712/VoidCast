# Suryacast 4K Dual-Software Implementation & Automated Testing Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build both software components of the commercial Suryacast 4K system—the .NET 8 Windows receiver application and the Kotlin Android companion app—along with automated unit and integration test suites.

**Architecture:** 
- **Windows (`windows/`)**: Modular .NET 8 solution (`Suryacast.sln`) containing `Suryacast.Core` (binary protocol parser with sliding-window recovery, frame deserializer, TCP receiver server, stream metrics tracker), `Suryacast.App` (WPF receiver UI with real-time statistics, presets for 1080p/1440p/4K @ 60/120fps, and audio playback engine), and `Suryacast.Core.Tests` (automated xUnit test suite).
- **Android (`android/`)**: Production-ready Android Gradle project containing `com.suryacast.companion` with `Protocol.kt` (exact binary spec compatibility), `ServerDiscovery.kt` (zero-config automatic discovery via USB localhost `127.0.0.1:8888` and Wi-Fi subnet probe), `ScreenCaptureService.kt` (MediaProjection foreground streaming service), `VideoEncoder.kt` (hardware H.264/HEVC surface encoding), `AudioCaptureEngine.kt` (internal audio capture), `MainActivity.kt` (Material Design controls), and JUnit test suite for protocol and discovery logic.

**Tech Stack:**
- Windows: C#, .NET 8.0, WPF, System.Net.Sockets, NAudio, xUnit, FluentAssertions
- Android: Kotlin, Android SDK 34 (minSdk 24), AndroidX, Material Design 3, Coroutines, JUnit 4/5

**Spec:** `README.md`, `HOW_TO_BUILD.md`, `AUTOMATIC_CONNECTION.md`, `DEPLOYMENT.md`

## Global Constraints
- Target Framework: `net8.0-windows` for Windows app, `net8.0` for Core and Core.Tests.
- Target Output: `windows/src/Suryacast.App/bin/Debug/net8.0-windows/Suryacast.exe` as specified in `HOW_TO_BUILD.md`.
- Android compileSdk: 34, minSdk: 24, targetSdk: 34.
- Binary Protocol: 15-byte header (`0x5343` magic short, 1-byte type, 4-byte payload length, 8-byte PTS timestamp big-endian).
- Zero-config auto-discovery: USB localhost probe fallback to Wi-Fi subnet scanning.

## Review Focus
1. Header byte misalignment / corrupted stream: Protocol must resync on sliding window without crashing or dropping connection.
2. Incomplete TCP packets / fragmented payloads: Socket receiver must buffer until full payload length is consumed.
3. Big-endian vs little-endian serialization: Cross-platform parity between Kotlin (JVM) and C# (.NET).
4. Config info negotiation: Correctly packing and unpacking width, height, dpi, rotation, codec, and fps.
5. Auto-discovery timeout & cancellation: Subnet scanner must properly timeout on closed ports without hanging threads.

---

### Task 1: Windows Core Protocol & Automated Unit Tests
- Create `windows/` solution with `Suryacast.Core` and `Suryacast.Core.Tests`.
- Implement `ProtocolConstants`, `FrameHeader`, `ProtocolSerializer` with Big-Endian encoding and sliding-window resynchronization.
- Implement `ConfigInfo` and touch/key control structures.
- Implement comprehensive xUnit tests in `Suryacast.Core.Tests` verifying magic, endianness, sliding-window recovery, and config parsing.
- Verify tests pass with `dotnet test`.

### Task 2: Windows Transport, Stream Metrics, & Receiver Server
- Implement `StreamMetrics` (FPS counter, bitrate Mbps, latency tracker, frame loss).
- Implement `TcpReceiverServer` with asynchronous client handling and frame stream dispatching.
- Implement loopback streaming integration tests in `Suryacast.Core.Tests`.
- Verify with `dotnet test`.

### Task 3: Windows Desktop Application (`Suryacast.App`)
- Implement `Suryacast.App` WPF project referencing `Suryacast.Core`.
- Implement `MainViewModel` with reactive status, presets (1080p, 1440p, 4K @ 60/120fps), start/stop listening commands, live metrics display.
- Implement modern WPF UI (`MainWindow.xaml`) with clean dark theme, statistics cards, and stream canvas.
- Configure build properties to produce `Suryacast.exe` on `dotnet build`.
- Verify full Windows build with `dotnet build windows`.

### Task 4: Android Project Structure & Protocol Implementation
- Create `android/` Gradle project with Kotlin support, Gradle wrapper, and dependencies.
- Implement `Protocol.kt` mirroring exact 15-byte binary structure and endianness.
- Implement Android unit tests `ProtocolTest.kt` verifying binary compatibility against Windows receiver test vectors.

### Task 5: Android Automated Server Discovery & Streaming Pipeline
- Implement `ServerDiscovery.kt` (USB localhost fast-check followed by Wi-Fi subnet scan with timeout).
- Implement `ServerDiscoveryTest.kt` automated tests.
- Implement `VideoEncoder.kt`, `AudioCaptureEngine.kt`, and `ScreenCaptureService.kt`.
- Implement `MainActivity.kt` with Material Design 3 UI and "Find Windows PC" workflow.

### Task 6: End-to-End Build & Automated Test Verification
- Run `dotnet test` on Windows test suite.
- Run `dotnet build` to confirm output executable.
- Run Gradle test / lint check on Android.
- Verify documentation alignment and write summary.
