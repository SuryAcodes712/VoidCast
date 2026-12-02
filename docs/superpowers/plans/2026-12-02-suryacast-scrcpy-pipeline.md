# Suryacast 4K Zero-USB-Debugging `scrcpy`-Grade Pipeline Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Upgrade Suryacast 4K's Windows receiver and Android companion into a `scrcpy`-smooth, high-clarity, low-end-PC-friendly mirroring and internal audio system that works **without USB Debugging** and preserves Android 14+'s **"Share a single app or entire screen"** picker.

**Architecture:** Android captures video via `MediaProjection` (`createConfigForUserChoice`) and `MediaCodec` (H.264 High / HEVC, BT.709/Full-range, cached SPS/PPS/VPS, no B-frames) over TCP `8888`, while AAC-LC encoded internal playback audio and control messages flow independently on TCP `8886` (with UDP broadcast discovery on `8887` and Wi-Fi APK + QR server on `8889`). On Windows, FFmpeg (`avcodec-61.dll`) decodes **every** compressed video packet in strict order (auto-probing `D3D11VA` GPU decode first, low-delay CPU fallback), uploads YUV planes into a lightweight Direct3D11 + `D3DImage` pixel shader (bilinear + optional 5-tap luma Contrast-Adaptive Sharpening), and decodes AAC-LC via `swresample-5.dll` into an adaptive NAudio jitter buffer.

**Tech Stack:** C# .NET 8.0 WPF (`FFmpeg.AutoGen` 7.0, `NAudio` 2.2.1, `Vortice.Direct3D11` / `Vortice.Direct3D9` / `Vortice.DXGI` / `Vortice.D3DCompiler`, `QRCoder`, `xUnit`), Kotlin / Android SDK 34 (`MediaProjection`, `MediaCodec`, `AudioPlaybackCapture`, `AccessibilityService`, `JUnit`).

**Spec:** [`docs/superpowers/specs/2026-12-02-suryacast-scrcpy-pipeline-design.md`](file:///x:/Downloads/Suryacast4K_Documentation_and_Antigravity_Prompts/docs/superpowers/specs/2026-12-02-suryacast-scrcpy-pipeline-design.md)

## Global Constraints

- **No USB Debugging required:** Pairing, APK installation, mirroring, audio, and optional touch control must work without Developer Options or ADB debugging enabled; optional `adb reverse` may run only silently when an authorized ADB device is already attached.
- **Preserve Single App / Entire Screen prompt:** Android 14+ must continue launching `MediaProjectionConfig.createConfigForUserChoice()`.
- **Instant lowest-lag video presentation:** Decode every compressed video packet in strict arrival order (never drop compressed P-frames pre-decode); overwrite only the *decoded* frame slot if presentation lags.
- **Low-end PC efficiency:** Probe `D3D11VA` hardware decode first; default preset is `1080p @ 60 FPS (H.264 High)` at `16 Mbps` Wi-Fi / `24 Mbps` USB; use lightweight single-pass bilinear + optional 5-tap luma sharpening shader (no 16-tap Bicubic); reuse pooled buffers (`ArrayPool<byte>`) to avoid GC stutter.
- **Protocol compatibility:** Keep 15-byte header `MAGIC = 0x5343` (`HEADER_SIZE = 15`) and all existing `ProtocolTests` / `TransportAndMetricsTests` passing.
- **Graceful audio-opt-out handling:** Games returning blocked/silent `AudioPlaybackCapture` must never crash or stall the video stream.

## Review Focus

1. **Corrupt/oversized `PayloadLength` on TCP (`PayloadLength < 0` or `> 16 MB`):** Validate packet size bounds in `TcpReceiverServer` and reject invalid frames safely instead of allocating gigabytes or crashing.
2. **Virtual NIC adapters (`VirtualBox`, `VMware`, `vEthernet`, `Hyper-V`, `WSL`) hiding the real LAN IP:** Filter virtual adapters deterministically in `LanIpResolver` so Windows QR code and UDP discovery advertise the real Wi-Fi/Ethernet IP.
3. **Letterbox black-bar mouse clicks when mirroring portrait phone in widescreen PC window:** Normalize mouse `(x, y)` coordinates strictly against the rendered video sub-rectangle (`ViewportTouchMapper`) rather than full `ViewportGrid` dimensions.
4. **H.264/HEVC decoder state errors or mid-stream rotation/resolution swaps:** Trigger `OnKeyframeRequested` (`TYPE_KEYFRAME_REQUEST`) on `avcodec_send_packet` error and handle dynamic `frame->width`/`height` changes cleanly without crashing Direct3D textures.
5. **Android games blocking `AudioPlaybackCapture` or missing `AudioSpecificConfig`:** Handle `AAC` decode failure or silent/zero-byte audio frames safely on both Android and Windows without dropping the TCP audio/control socket.

---

### Task 1: Extended Protocol (`TYPE_AUDIO_AAC`, `TYPE_KEYFRAME_REQUEST`, Bitrate Tier Config) & Packet Guard

**Files:**
- Modify: `windows/src/Suryacast.Core/Protocol/ProtocolConstants.cs`
- Modify: `windows/src/Suryacast.Core/Protocol/ConfigInfo.cs`
- Modify: `windows/src/Suryacast.Core/Protocol/ProtocolSerializer.cs`
- Create: `windows/src/Suryacast.Core/Protocol/PresetCatalog.cs`
- Modify: `android/app/src/main/java/com/suryacast/companion/Protocol.kt`
- Test: `windows/tests/Suryacast.Core.Tests/ProtocolTests.cs`

**Interfaces:**
- Produces:
  - `ProtocolConstants.TYPE_AUDIO_AAC = 0x06`
  - `ProtocolConstants.TYPE_KEYFRAME_REQUEST = 0x13`
  - `ProtocolConstants.DEFAULT_AUDIO_CONTROL_PORT = 8886`
  - `ProtocolConstants.DEFAULT_DISCOVERY_PORT = 8887`
  - `ProtocolConstants.MAX_FRAME_PAYLOAD_BYTES = 16 * 1024 * 1024`
  - `ConfigInfo.BitrateKbps` (`int`, serialized in optional bytes 21..24 of `SerializeConfigInfo`, defaulting to `0` when parsing 21-byte legacy payloads)
  - `PresetCatalog.GetPreset(int index, bool isUsbTransport) -> ConfigInfo`
  - Android `Protocol.TYPE_AUDIO_AAC`, `Protocol.TYPE_KEYFRAME_REQUEST`, `Protocol.Config.bitrateKbps`

- [ ] **Step 1: Write failing unit tests in `windows/tests/Suryacast.Core.Tests/ProtocolTests.cs`**

Add tests asserting:
- `ConfigInfo_SerializeAndParse_WithBitrateKbps`: serializes 25-byte payload including `BitrateKbps = 24000` and parses all 7 fields cleanly.
- `ConfigInfo_ParseLegacy21BytePayload_DefaultsBitrateToZero`: passing a 21-byte buffer succeeds with `BitrateKbps == 0`.
- `PresetCatalog_DefaultIndex0_Returns1080p60H264_16MbpsWifi_24MbpsUsb`: asserts exact preset table values from the spec (`1080p60`: 16000/24000 kbps H.264; `Native/1440p60`: 24000/35000 kbps HEVC; `4K60`: 35000/48000 kbps HEVC; `4K120`: 45000/65000 kbps HEVC).
- `IsValidPayloadLength_RejectsNegativeAndOversized`: `0` and `1048576` valid; `-1` and `16 * 1024 * 1024 + 1` invalid.

- [ ] **Step 2: Run tests to verify failure**

Run: `dotnet test windows/Suryacast.slnx --filter ProtocolTests`
Expected: FAIL (compile error: missing `BitrateKbps`, `PresetCatalog`, `MAX_FRAME_PAYLOAD_BYTES`).

- [ ] **Step 3: Implement protocol extensions in `Suryacast.Core` and `Protocol.kt`**

- Update `ProtocolConstants.cs` with `TYPE_AUDIO_AAC`, `TYPE_KEYFRAME_REQUEST`, `DEFAULT_AUDIO_CONTROL_PORT`, `DEFAULT_DISCOVERY_PORT`, `MAX_FRAME_PAYLOAD_BYTES`, and helper `IsValidPayloadLength(int length)`.
- Update `ConfigInfo.cs` adding `public int BitrateKbps { get; set; }` (keeping existing 6-arg constructor backward compatible via optional `bitrateKbps = 0`).
- Update `ProtocolSerializer.SerializeConfigInfo` (25 bytes when `BitrateKbps > 0`, 21 bytes otherwise, or always 25 bytes since `ParseConfigInfo` checks `>= 25`) and `ParseConfigInfo` (`if (payload.Length >= 25) config.BitrateKbps = ...`).
- Create `PresetCatalog.cs` mapping preset indices `0..3` and transport (`isUsb`) to `(Width, Height, Fps, Codec, BitrateKbps)`.
- Mirror constants and 25-byte `Config` parsing/serialization into `android/app/src/main/java/com/suryacast/companion/Protocol.kt`.

- [ ] **Step 4: Run tests to verify pass**

Run: `dotnet test windows/Suryacast.slnx --filter ProtocolTests`
Expected: PASS (all existing + new `ProtocolTests`).

- [ ] **Step 5: Commit**

```bash
git add windows/src/Suryacast.Core/Protocol/ windows/tests/Suryacast.Core.Tests/ProtocolTests.cs android/app/src/main/java/com/suryacast/companion/Protocol.kt
git commit -m "feat(protocol): add AAC audio, keyframe request, bitrate tiers, and payload bounds"
```

---

### Task 2: Real LAN IP Filtering, UDP Discovery Responder & In-App QR Generator

**Files:**
- Create: `windows/src/Suryacast.Core/Network/LanIpResolver.cs`
- Create: `windows/src/Suryacast.Core/Network/UdpDiscoveryResponder.cs`
- Modify: `windows/src/Suryacast.Core/Adb/ApkHttpServer.cs`
- Modify: `windows/src/Suryacast.Core/Adb/AdbService.cs`
- Modify: `windows/src/Suryacast.Core/Suryacast.Core.csproj` (add `QRCoder` package if generating QR in Core, or generate QR bytes in Core)
- Test: `windows/tests/Suryacast.Core.Tests/DiscoveryAndNetworkTests.cs`

**Interfaces:**
- Consumes: `ConfigInfo`, `ProtocolConstants.DEFAULT_DISCOVERY_PORT`
- Produces:
  - `LanIpResolver.SelectBestLanIp(IEnumerable<NicCandidate> candidates) -> string`
  - `LanIpResolver.GetLocalLanIpAddresses() -> IReadOnlyList<NicCandidate>`
  - `UdpDiscoveryResponder(Func<ConfigInfo> activeConfigProvider, int videoPort = 8888, int audioControlPort = 8886, int discoveryPort = 8887)` with `Start()`, `Stop()`, `Dispose()`
  - `ApkHttpServer.BuildQrPngBytes(string url) -> byte[]`

- [ ] **Step 1: Write failing tests in `windows/tests/Suryacast.Core.Tests/DiscoveryAndNetworkTests.cs`**

Tests:
- `SelectBestLanIp_PrefersRealWifiOverVirtualBoxHostOnly`: given `[("VirtualBox Host-Only Ethernet Adapter", Ethernet, "192.168.56.1"), ("Wi-Fi", Wireless80211, "192.168.1.42")]`, returns `"192.168.1.42"`.
- `SelectBestLanIp_FiltersHyperVAndVmwareAndWsl`: ignores `"vEthernet (WSL)"`, `"VMware Network Adapter VMnet8"`, returns real Ethernet/Wi-Fi IP.
- `UdpDiscoveryResponder_RepliesWithPortsAndPresetConfig`: starts `UdpDiscoveryResponder` on ephemeral port, sends `"SURYACAST_DISCOVER"` UDP datagram, asserts reply contains `SURYACAST_HOST`, `videoPort=8888`, `audioPort=8886`, and preset dimensions/bitrate.

- [ ] **Step 2: Run tests to verify failure**

Run: `dotnet test windows/Suryacast.slnx --filter DiscoveryAndNetworkTests`
Expected: FAIL (`LanIpResolver` and `UdpDiscoveryResponder` do not exist).

- [ ] **Step 3: Implement `LanIpResolver`, `UdpDiscoveryResponder`, update `ApkHttpServer` & quiet `AdbService`**

- `LanIpResolver.cs`: inspects `NetworkInterface.GetAllNetworkInterfaces()`, excludes loopback, down adapters, tunnel/PPP, and adapter names/descriptions matching `virtualbox|vbox|vmware|vmnet|hyper-v|vethernet|wsl|docker|nordlynx|tailscale|wireguard`, and ranks `Wireless80211` / `Ethernet` IPv4 private addresses (`192.168.`, `10.`, `172.16-31.`).
- `ApkHttpServer.cs`: switch `GetLocalIpAddress()` to `LanIpResolver.GetBestLanIpAddress()`, add a `suryacast://connect?host=<ip>&port=8888&audioPort=8886` button on the mobile download page, and add `BuildQrPngBytes(string url)` using `QRCoder` (`PngByteQRCode`).
- `UdpDiscoveryResponder.cs`: listens on UDP `8887` (`EnableBroadcast = true`, `ReuseAddress = true`), validates `"SURYACAST_DISCOVER"` probe packet, replies immediately with machine name, `videoPort`, `audioPort`, and active `ConfigInfo` fields (`width`, `height`, `fps`, `codec`, `bitrateKbps`).
- `AdbService.cs`: change `AutoDeployLoopAsync` helper `CheckAndConfigureIfUsbDebuggingPresentAsync()` so when no authorized ADB device is attached (USB Debugging off), it returns quietly without surfacing "USB Debugging disabled / Unauthorized" as an error notice to non-developer users.

- [ ] **Step 4: Run tests to verify pass**

Run: `dotnet test windows/Suryacast.slnx --filter DiscoveryAndNetworkTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add windows/src/Suryacast.Core/ windows/tests/Suryacast.Core.Tests/DiscoveryAndNetworkTests.cs
git commit -m "feat(network): filter virtual NICs, add UDP discovery responder, and QR pairing"
```

---

### Task 3: Dual-Channel Transport (`TcpReceiverServer` Video `8888` + Audio/Control `8886`) & Pooled Reads

**Files:**
- Modify: `windows/src/Suryacast.Core/Transport/TcpReceiverServer.cs`
- Test: `windows/tests/Suryacast.Core.Tests/TransportAndMetricsTests.cs`

**Interfaces:**
- Consumes: `ProtocolConstants`, `ProtocolSerializer`
- Produces:
  - `TcpReceiverServer(IPAddress ipAddress, int port = 8888, int? audioControlPort = null)` (defaults `audioControlPort` to `port - 2` when `port > 2`; accepts `0` or explicit test ports)
  - `TcpReceiverServer.AudioControlPort` (`int`)
  - `TcpReceiverServer.SendKeyframeRequest() -> bool`
  - `TcpReceiverServer.IsAudioControlConnected` (`bool`)
  - Bounds check using `ProtocolConstants.IsValidPayloadLength(header.PayloadLength)`

- [ ] **Step 1: Write failing tests in `windows/tests/Suryacast.Core.Tests/TransportAndMetricsTests.cs`**

Tests:
- `TcpReceiverServer_AcceptsSeparateAudioControlConnectionAndSendsControl`: starts server with two ephemeral ports (`videoPort`, `audioControlPort`), connects video client to `videoPort` and audio/control client to `audioControlPort`, verifies `TYPE_AUDIO_AAC` received while video connects cleanly and `SendKeyframeRequest()` writes `TYPE_KEYFRAME_REQUEST` onto the control socket first (falling back to video socket if no dedicated control socket exists).
- `TcpReceiverServer_RejectsOversizedPayloadWithoutCrashing`: sends header with `PayloadLength = 100_000_000`, asserts server disconnects client safely without throwing unhandled exception.

- [ ] **Step 2: Run tests to verify failure**

Run: `dotnet test windows/Suryacast.slnx --filter TransportAndMetricsTests`
Expected: FAIL.

- [ ] **Step 3: Implement dual-port listener, control routing, and payload bounds guard in `TcpReceiverServer.cs`**

- Accept clients on both `_listener` (video) and `_audioControlListener` (audio + control).
- Route `SendFrame(...)` (touch/config/keyframe requests) to `_audioControlStream` when connected, falling back to `_currentStream` for legacy single-socket clients.
- Use `ArrayPool<byte>.Shared` for internal socket read staging when copying exact payload buffers, and break cleanly if `!ProtocolConstants.IsValidPayloadLength(header.PayloadLength)`.
- Ensure existing `TcpReceiverServer(IPAddress, int)` behavior and `OnClientDisconnected` semantics stay intact for existing tests.

- [ ] **Step 4: Run tests to verify pass**

Run: `dotnet test windows/Suryacast.slnx --filter TransportAndMetricsTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add windows/src/Suryacast.Core/Transport/TcpReceiverServer.cs windows/tests/Suryacast.Core.Tests/TransportAndMetricsTests.cs
git commit -m "feat(transport): support dedicated audio/control channel and frame bounds guard"
```

---

### Task 4: Ordered FFmpeg Video Decoder (`VideoDecoder.cs`) with `D3D11VA` Probe & Zero Pre-Decode Packet Drops

**Files:**
- Modify: `windows/src/Suryacast.App/Rendering/VideoDecoder.cs`
- Create: `windows/src/Suryacast.App/Rendering/DecodedYuvFrame.cs`
- Test: `windows/tests/Suryacast.Core.Tests/VideoFrameSlotTests.cs` (pure C# ordering/latest-frame slot + packet queue unit test)

**Interfaces:**
- Produces:
  - `DecodedYuvFrame` struct/class holding `Width`, `Height`, `PixelFormat` (`Yuv420P` or `Nv12`), `ColorSpace` (`Bt709` or `Bt601`), `IsFullRange` (`bool`), planar pointers/pooled arrays (`YPlane`, `UPlane`, `VPlane`, `YStride`, `UVStride`)
  - `VideoDecoder.IsHardwareAccelerated` (`bool`)
  - `VideoDecoder.OnYuvFrameDecoded` (`Action<DecodedYuvFrame>`)
  - `VideoDecoder.OnKeyframeNeeded` (`Action`)
  - `VideoDecoder.FeedData(byte[] data, int length, bool isHevc)` — enqueues into an **ordered unbounded/high-watermark queue that NEVER drops compressed packets**; if `avcodec_send_packet` fails or falls behind, requests a keyframe (`OnKeyframeNeeded`) rather than corrupting inter-frame prediction.

- [ ] **Step 1: Write failing unit tests for ordered packet queue & latest-decoded-frame slot**

In `VideoFrameSlotTests.cs`, extract/test `LatestFrameSlot<T>` (thread-safe single-slot presenter that overwrites only *decoded* frames while tracking dropped presentation count, never compressed packets) and verify `Feed`/`TryTakeLatest` preserves strict latest frame with zero leaks.

- [ ] **Step 2: Run tests to verify failure**

Run: `dotnet test windows/Suryacast.slnx --filter VideoFrameSlotTests`
Expected: FAIL.

- [ ] **Step 3: Implement `DecodedYuvFrame`, `LatestFrameSlot`, and update `VideoDecoder.cs`**

- Remove the compressed packet drop loop (`while (_decodeQueue.Count >= 2) _decodeQueue.TryTake(...)`) completely! Replace with an unbounded/large `BlockingCollection<VideoPacket>` using `ArrayPool<byte>.Shared` so zero compressed H.264/HEVC packets are ever dropped pre-decode.
- In `InitializeCodec`, attempt `ffmpeg.av_hwdevice_ctx_create(&hwDeviceCtx, AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA, null, null, 0)`; on success wire `get_format` callback for `AV_PIX_FMT_D3D11`, and call `av_hwframe_transfer_data` cleanly into `NV12` system-memory staging frame if needed—or cleanly fall back to single-thread `AV_CODEC_FLAG_LOW_DELAY` software decoding when `D3D11VA` is unavailable (e.g. headless/older driver).
- Extract `AVFrame->colorspace` (`AVCOL_SPC_BT709`) and `AVFrame->color_range` (`AVCOL_RANGE_JPEG`) accurately.
- Emit `OnYuvFrameDecoded` with copied pooled Y/UV planes (while keeping `OnFrameDecoded` BGRA fallback event if `WriteableBitmap` fallback renderer is active).
- On `sendRet < 0 && sendRet != EAGAIN`, invoke `OnKeyframeNeeded?.Invoke()`.

- [ ] **Step 4: Run build & tests**

Run: `dotnet test windows/Suryacast.slnx` and `dotnet build windows/src/Suryacast.App/Suryacast.App.csproj`
Expected: PASS (`0 Warning(s), 0 Error(s)`).

- [ ] **Step 5: Commit**

```bash
git add windows/src/Suryacast.App/Rendering/ windows/tests/Suryacast.Core.Tests/VideoFrameSlotTests.cs
git commit -m "fix(decoder): enforce ordered packet decoding, D3D11VA probe, and YUV metadata extraction"
```

---

### Task 5: Lightweight Direct3D11 GPU YUV Renderer & 5-Tap Quality Enhancement Shader (`D3DImage`)

**Files:**
- Modify: `windows/src/Suryacast.App/Suryacast.App.csproj` (add `Vortice.Direct3D11`, `Vortice.Direct3D9`, `Vortice.DXGI`, `Vortice.D3DCompiler`)
- Create: `windows/src/Suryacast.App/Rendering/GpuVideoRenderer.cs`
- Create: `windows/src/Suryacast.App/Rendering/YuvShaders.cs`

**Interfaces:**
- Consumes: `DecodedYuvFrame`, `LatestFrameSlot`
- Produces:
  - `GpuVideoRenderer(Image targetImage)` implementing `IDisposable`
  - `GpuVideoRenderer.IsGpuActive` (`bool`)
  - `GpuVideoRenderer.QualityEnhanceEnabled` (`bool`)
  - `GpuVideoRenderer.SharpnessAmount` (`float`, default `0.35f`)
  - `GpuVideoRenderer.PresentFrame(DecodedYuvFrame frame)` (callable from decoder thread -> stages in `LatestFrameSlot` and invokes `DispatcherPriority.Render`/`Normal` coalesced GPU render into WPF `D3DImage`; gracefully falls back to `WriteableBitmap` if D3D9Ex shared-surface init fails on unsupported VMs)

- [ ] **Step 1: Add Vortice Direct3D NuGet references to `Suryacast.App.csproj` and restore**

Run: `dotnet restore windows/src/Suryacast.App/Suryacast.App.csproj`
Expected: Restore succeeds.

- [ ] **Step 2: Implement HLSL pixel shader in `YuvShaders.cs`**

- Vertex shader: fullscreen triangle (`SV_VertexID`) with zero vertex buffer overhead.
- Pixel shader: accepts `tY` (`R8_UNorm`), `tU` / `tUV` (`R8_UNorm` or `R8G8_UNorm`), `tV` (`R8_UNorm`), `cbuffer Constants` (`texelSize`, `isNv12`, `isBt709`, `isFullRange`, `sharpness`):
  - Samples center Y (and optional 4-neighbor `+` luma taps when `sharpness > 0.01f` for single-pass contrast-adaptive sharpening, clamped to avoid halos).
  - Samples U/V with hardware linear filtering, converts BT.709/BT.601 + Full/Limited range to `float4(rgb, 1.0)`.

- [ ] **Step 3: Implement `GpuVideoRenderer.cs`**

- Initializes D3D11 device + D3D9Ex (`Direct3DEx` + `DeviceEx`) + shared `B8G8R8A8_UNorm` render target (`ResourceOptionFlags.Shared`), attaches `IDirect3DTexture9` surface 0 to WPF `D3DImage.SetBackBuffer(D3DResourceType.IDirect3DTexture9, pSurface)`.
- Handles dynamic resize (rotation portrait <-> landscape) by recreating the shared texture and staging dynamic `Y/U/V` (`CpuAccessFlags.Write`, `ResourceUsage.Dynamic`) textures cleanly.
- Measures/guards against `D3DImage.IsFrontBufferAvailable == false` (lock screen/RDP) and falls back cleanly if D3D9Ex is unavailable.

- [ ] **Step 4: Build `Suryacast.App` and verify shader compilation unit check**

Run: `dotnet build windows/src/Suryacast.App/Suryacast.App.csproj`
Expected: PASS (`0 Error(s)`).

- [ ] **Step 5: Commit**

```bash
git add windows/src/Suryacast.App/Suryacast.App.csproj windows/src/Suryacast.App/Rendering/
git commit -m "feat(renderer): add D3D11 YUV GPU renderer with BT.709 color and luma sharpening"
```

---

### Task 6: Windows AAC-LC Audio Decoder & Smooth Adaptive Audio Player

**Files:**
- Create: `windows/src/Suryacast.App/Audio/AacAudioDecoder.cs`
- Modify: `windows/src/Suryacast.App/Audio/AudioPlayer.cs`
- Test: `windows/tests/Suryacast.Core.Tests/AudioBufferPolicyTests.cs` (testing adaptive buffer trim calculation cleanly)

**Interfaces:**
- Produces:
  - `AacAudioDecoder` (wraps `AV_CODEC_ID_AAC` + `SwrContext` using `avcodec-61.dll` / `swresample-5.dll` to decode AAC-LC packets -> 48 kHz 16-bit stereo PCM; handles ADTS or raw AudioSpecificConfig extradata cleanly)
  - `AudioPlayer.PlayPcmSamples(byte[] data, int length)` with smooth drift trimming instead of full `ClearBuffer()` wipe when buffered duration exceeds `90 ms`

- [ ] **Step 1: Write failing unit tests in `windows/tests/Suryacast.Core.Tests/AudioBufferPolicyTests.cs`**

Test adaptive buffer trim helper: when buffered audio is `35 ms` -> drop `0` bytes; when buffered audio reaches `110 ms` -> trim only oldest excess bytes to return near `45 ms` (4-byte frame-aligned), never wiping the entire buffer to `0`.

- [ ] **Step 2: Run tests to verify failure**

Run: `dotnet test windows/Suryacast.slnx --filter AudioBufferPolicyTests`
Expected: FAIL.

- [ ] **Step 3: Implement `AacAudioDecoder.cs` and adaptive `AudioPlayer.cs`**

- Ensure decoded PCM output is strictly aligned to 4-byte frames (`16-bit * 2 channels`), using `swresample-5.dll` (`swr_convert`) so FLTP (`AV_SAMPLE_FMT_FLTP`) from FFmpeg AAC decoder converts cleanly to `S16` interleaved PCM for NAudio.
- Update `AudioPlayer` to use `DesiredLatency = 35`, `BufferDuration = TimeSpan.FromMilliseconds(200)`, and drain excess oldest frames cleanly via `Read` discard instead of `ClearBuffer()`.

- [ ] **Step 4: Run build & tests**

Run: `dotnet test windows/Suryacast.slnx` and `dotnet build windows/src/Suryacast.App/Suryacast.App.csproj`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add windows/src/Suryacast.App/Audio/ windows/tests/Suryacast.Core.Tests/AudioBufferPolicyTests.cs
git commit -m "feat(audio): add FFmpeg AAC-LC decoder and click-free adaptive jitter buffer"
```

---

### Task 7: Android Companion Upgrade (UDP Discovery, High-Quality Video Encoder, AAC Audio & Dual-Socket Streaming)

**Files:**
- Modify: `android/app/src/main/java/com/suryacast/companion/ServerDiscovery.kt`
- Modify: `android/app/src/main/java/com/suryacast/companion/VideoEncoder.kt`
- Modify: `android/app/src/main/java/com/suryacast/companion/AudioCaptureEngine.kt`
- Modify: `android/app/src/main/java/com/suryacast/companion/ScreenCaptureService.kt`
- Modify: `android/app/src/main/java/com/suryacast/companion/MainActivity.kt`
- Modify: `android/app/src/main/res/layout/activity_main.xml`
- Modify: `android/app/src/main/AndroidManifest.xml`

**Interfaces:**
- Consumes: `Protocol.TYPE_AUDIO_AAC`, `Protocol.TYPE_KEYFRAME_REQUEST`, `Protocol.Config.bitrateKbps`
- Produces:
  - `ServerDiscovery.discoverServer(...)` returning `ConnectionTarget(host, videoPort, audioControlPort, type, remoteConfig)` via UDP broadcast `8887` (<150 ms), saved PC IP, or USB `127.0.0.1`
  - `AudioCaptureEngine.startAacCapture(...)` encoding 48 kHz stereo via `MediaCodec` (`audio/mp4a-latm`, 128 kbps) over the dedicated `audioControlSocket` (`8886`)
  - `MainActivity` handling `suryacast://connect?host=...` deep link + manual IP entry + synced Windows preset summary + Single App / Entire Screen prompt

- [ ] **Step 1: Upgrade `ServerDiscovery.kt` with UDP broadcast discovery (`8887`)**

- Send `"SURYACAST_DISCOVER"` to `255.255.255.255` + subnet broadcast address (derived from `getLocalDeviceIp()`) on UDP `8887` with short retries (250 ms), falling back to saved `SharedPreferences` IP and `127.0.0.1`. Parse `videoPort`, `audioPort`, and Windows active `Config` from reply.

- [ ] **Step 2: Upgrade `VideoEncoder.kt` for crisp BT.709 color & preset bitrate tiers**

- Support configurable `bitrate` from Windows (`Config.bitrateKbps * 1000`) without hard 16/25 Mbps down-clamping when higher presets are requested, remove forced `1920` max edge in `MainActivity` / `ScreenCaptureService` when `targetW > 1920`, request `KEY_COLOR_STANDARD = COLOR_STANDARD_BT709` and `KEY_COLOR_RANGE = COLOR_RANGE_FULL`, keep `KEY_MAX_B_FRAMES = 0`, `KEY_PREPEND_HEADER_TO_SYNC_FRAMES = 1` + cached SPS/PPS/VPS, and `KEY_REPEAT_PREVIOUS_FRAME_AFTER = 100_000L`.

- [ ] **Step 3: Upgrade `AudioCaptureEngine.kt` & `ScreenCaptureService.kt` for AAC-LC over dedicated socket `8886`**

- Encode `AudioRecord` (`AudioPlaybackCaptureConfiguration`) into `MediaCodec` (`audio/mp4a-latm`, `48000` Hz, 2 ch, `128_000` bps, `AACObjectLC`), prefix ADTS 7-byte header on each AAC frame (so FFmpeg decodes statelessly with zero missing extradata!), and stream via dedicated `audioControlSocket` (`port - 2`, fallback to main socket if unreachable).
- If game blocks playback capture (all-zero silence or `AudioRecord` init error), continue video seamlessly without throwing fatal error.
- In `ScreenCaptureService.kt`, handle incoming `TYPE_KEYFRAME_REQUEST` by calling `videoEncoder?.requestKeyframe()` immediately.

- [ ] **Step 4: Compile Android APK and verify build**

Run: `cmd.exe /c "cd android && gradlew.bat assembleDebug"`
Expected: `BUILD SUCCESSFUL` and `android/app/build/outputs/apk/debug/app-debug.apk` updated.

- [ ] **Step 5: Commit**

```bash
git add android/
git commit -m "feat(android): add UDP instant discovery, AAC-LC audio socket, BT.709 video, and keyframe recovery"
```

---

### Task 8: Windows GUI Wiring (`MainWindow`), Viewport Touch Mapping & Opt-In Android Accessibility Service

**Files:**
- Create: `windows/src/Suryacast.Core/Input/ViewportTouchMapper.cs`
- Modify: `windows/src/Suryacast.App/MainWindow.xaml`
- Modify: `windows/src/Suryacast.App/MainWindow.xaml.cs`
- Create: `android/app/src/main/java/com/suryacast/companion/SuryacastAccessibilityService.kt`
- Create: `android/app/src/main/res/xml/accessibility_service_config.xml`
- Modify: `android/app/src/main/java/com/suryacast/companion/ScreenCaptureService.kt` (wire `TYPE_CONTROL_TOUCH` -> `SuryacastAccessibilityService.dispatchTouch`)
- Modify: `android/app/src/main/AndroidManifest.xml`
- Test: `windows/tests/Suryacast.Core.Tests/ViewportTouchMapperTests.cs`

**Interfaces:**
- Consumes: `UdpDiscoveryResponder`, `GpuVideoRenderer`, `AacAudioDecoder`, `PresetCatalog`, `ApkHttpServer.BuildQrPngBytes`
- Produces:
  - `ViewportTouchMapper.TryMapToVideo(double mouseX, double mouseY, double viewportW, double viewportH, int videoW, int videoH, out float normX, out float normY) -> bool`
  - Updated `MainWindow` displaying QR image, real LAN URL, "Quality Enhance (Crisp Text)" toggle, and non-intrusive ADB behavior.

- [ ] **Step 1: Write failing unit tests in `windows/tests/Suryacast.Core.Tests/ViewportTouchMapperTests.cs`**

Test:
- `MapPortraitVideoInWidescreenViewport_IgnoresLeftRightBlackBars_MapsCenterTo05`: `viewport = 1600x900`, `video = 1080x2400` -> rendered video width is `405`, centered at `x = 597.5..1002.5`; clicking `(200, 450)` returns `false`; clicking `(800, 450)` returns `true` with `normX ≈ 0.5f, normY ≈ 0.5f`.

- [ ] **Step 2: Run tests to verify failure**

Run: `dotnet test windows/Suryacast.slnx --filter ViewportTouchMapperTests`
Expected: FAIL.

- [ ] **Step 3: Implement `ViewportTouchMapper`, wire `MainWindow.xaml[.cs]` & Android Accessibility touch injection**

- Update `MainWindow.xaml`:
  - Add `<Image x:Name="ImgQrCode" .../>` in the Wi-Fi Pairing card alongside `TxtWifiUrl`.
  - Add `<CheckBox x:Name="ChkQualityEnhance" Content="Quality Enhance (GPU Crispness)" IsChecked="True" .../>`.
  - Update preset names (`1080p @ 60 FPS (Crisp Low-End Safe)`, `Native / 1440p+ @ 60 FPS`, `4K UHD @ 60 FPS`, `4K UHD @ 120 FPS`).
- Update `MainWindow.xaml.cs`:
  - Start `UdpDiscoveryResponder` alongside `TcpReceiverServer` and `ApkHttpServer`, and render QR PNG into `ImgQrCode.Source`.
  - Wire `_videoDecoder.OnYuvFrameDecoded` -> `_gpuRenderer.PresentFrame`, `_videoDecoder.OnKeyframeNeeded` -> `_server?.SendKeyframeRequest()`, and `TYPE_AUDIO_AAC` -> `_aacDecoder.Decode(...)` -> `_audioPlayer.PlayPcmSamples(...)`.
  - Use `ViewportTouchMapper.TryMapToVideo(...)` inside `ForwardTouch`.
  - Make `AutoDeployLoopAsync` quiet when no ADB device is connected ("Ready for Wi-Fi / QR / USB Tethering connection").
- Implement `SuryacastAccessibilityService.kt` (`dispatchGesture` mapping normalized `(x, y)` to screen pixels using `DisplayMetrics` for `ACTION_DOWN` / `ACTION_MOVE` / `ACTION_UP`) and prompt Accessibility Settings *only* when user taps optional "Enable PC Mouse Control" in Android companion.

- [ ] **Step 4: Run full Windows tests + Android APK build + Release Publish**

Run:
- `dotnet test windows/Suryacast.slnx`
- `dotnet publish windows/src/Suryacast.App/Suryacast.App.csproj -c Release -r win-x64 --self-contained true -o release`
- `cmd.exe /c "cd android && gradlew.bat assembleDebug && copy /y app\build\outputs\apk\debug\app-debug.apk ..\release\app-debug.apk"`
Expected: All unit tests pass, Windows `release/Suryacast.exe` and `release/app-debug.apk` built cleanly.

- [ ] **Step 5: Commit**

```bash
git add windows/ android/
git commit -m "feat: integrate D3D11 GPU renderer, QR pairing UI, viewport touch map, and Accessibility touch"
```
