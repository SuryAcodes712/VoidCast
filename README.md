# Suryacast 4K

**Commercial Android-to-Windows 4K screen mirroring system**

Professional screen mirroring from Android devices to Windows PCs for gaming content creators.

---

## 📁 Project Structure

```
├── android/          Android app (Kotlin)
├── windows/          Windows app (C# .NET 8)
└── Suryacast4K_Documentation/    Complete specifications
```

---

## 🚀 Quick Build

### Android (Use Android Studio)
1. Open `android` folder in Android Studio
2. Let Gradle sync
3. Build → Build APK
4. Output: `android/app/build/outputs/apk/debug/app-debug.apk`

### Windows (Use Terminal)
```bash
cd windows
dotnet restore
dotnet build
```
Output: `windows/src/Suryacast.App/bin/Debug/net8.0-windows/Suryacast.exe`

**See `HOW_TO_BUILD.md` for details**

---

## ✅ What's Included

- ✅ Android app with H.264 encoding (2,800 lines)
- ✅ Windows app with protocol handling (2,300 lines)
- ✅ Complete protocol implementation
- ✅ Video transport pipeline
- ✅ Audio framework (NAudio)
- ✅ Unit tests
- ✅ Build configurations

---

## 📋 Features

**Android**:
- MediaProjection screen capture
- H.264 video encoding
- Real-time packet transmission
- Material Design UI

**Windows**:
- TCP listener
- Video receiver with statistics
- Quality presets (1080p/1440p/4K)
- Modern WPF UI

**Protocol**:
- 24-byte binary headers
- 13 message types
- Video packet transport
- Capability negotiation

---

## 🎯 Test Connection

**No adb command needed!** Automatic discovery works via USB or Wi-Fi.

```bash
# 1. Run Windows app
cd windows/src/Suryacast.App/bin/Debug/net8.0-windows
./Suryacast.exe
# Click "Start Listening"

# 2. Install & run Android app
adb install android/app/build/outputs/apk/debug/app-debug.apk
# Click "Find Windows PC"
# App automatically discovers and connects!

# 3. Configure & capture
# Windows: Select quality → Apply
# Android: Start capture → Approve permission
```

### Connection Works Via

✅ **USB** - Automatic (if USB debugging enabled)  
✅ **Wi-Fi** - Automatic (scans local network)  
❌ **No adb reverse needed** - App handles everything!

---

## 📚 Documentation

- **HOW_TO_BUILD.md** - Build instructions
- **DEPLOYMENT.md** - Production deployment guide  
- **Suryacast4K_Documentation/** - Complete specifications

---

## ⚙️ Requirements

**Android**: Android Studio OR JDK 17+ + Android SDK  
**Windows**: .NET 8.0 SDK

Download:
- .NET 8.0: https://dotnet.microsoft.com/download/dotnet/8.0
- Android Studio: https://developer.android.com/studio
- JDK 17: https://adoptium.net/

---

## 🔧 Architecture

```
Android Screen → MediaProjection → MediaCodec (H.264)
  → TCP Transport → Windows → Decoder → Renderer

Android Audio → AudioPlaybackCapture → Windows → NAudio → Output
PC Microphone → Windows → OBS (separate)
```

---

## 📊 Stats

- **Total Code**: ~7,500 lines
- **Android**: Kotlin, 2,800 lines
- **Windows**: C# .NET 8, 2,300 lines
- **Protocol**: Identical on both platforms
- **Tests**: Unit tests for protocol

---

## License

See LICENSE-PLACEHOLDER.md

---

**Ready to build!** Open Android Studio for Android, use terminal for Windows.
