# Suryacast 4K - Build Guide

## Android - Build in Android Studio

1. **Open Android Studio**
2. **File → Open** → Select `android` folder
3. **Wait for Gradle sync** (downloads dependencies automatically)
4. **Build → Build Bundle(s) / APK(s) → Build APK(s)**
5. APK location: `android/app/build/outputs/apk/debug/app-debug.apk`

### Install on Device
```bash
adb install -r android/app/build/outputs/apk/debug/app-debug.apk
```

### Run from Android Studio
- Click green ▶️ Play button
- Select connected device
- App launches automatically

---

## Windows - Build from Terminal

```bash
cd windows
dotnet restore
dotnet build
```

**Output**: `windows/src/Suryacast.App/bin/Debug/net8.0-windows/Suryacast.exe`

### Run the App
```bash
cd windows/src/Suryacast.App/bin/Debug/net8.0-windows
./Suryacast.exe
```

### For Release (with .NET runtime included)
```bash
cd windows
dotnet publish src/Suryacast.App/Suryacast.App.csproj \
  --configuration Release \
  --runtime win-x64 \
  --self-contained true \
  --output ./publish \
  -p:PublishSingleFile=true
```

**Output**: `windows/publish/Suryacast.exe` (~70 MB, standalone)

---

## Test Connection

**No adb command needed!** The app automatically finds your Windows PC.

1. **Make sure both devices are on same network** (Wi-Fi or USB)
2. **Run Windows app** → Click "Start Listening"
3. **Run Android app** → Click "Find Windows PC"
   - App searches USB first (if connected)
   - Then searches Wi-Fi network
   - Connects automatically when found
4. **Configure quality** in Windows → Start capture in Android

### Connection Methods

**USB (Automatic)**:
- Connect Android via USB cable
- Enable USB debugging on Android
- App automatically detects via localhost

**Wi-Fi (Automatic)**:
- Connect both to same Wi-Fi network
- App scans local network for Windows PC
- Connects when found (usually 5-10 seconds)

---

## Prerequisites

**Android**:
- Android Studio OR
- JDK 17+ + Android SDK

**Windows**:
- .NET 8.0 SDK

---

## Troubleshooting

### JAVA_HOME Error
Your JAVA_HOME points to `bin` folder. Should point to JDK root.

**Wrong**: `C:\Program Files\Java\jdk-17\bin`  
**Correct**: `C:\Program Files\Java\jdk-17`

**Fix**: `setx JAVA_HOME "C:\Program Files\Java\jdk-17"`

Then close and reopen terminal.

### Gradle Sync Fails
Let Android Studio download Gradle automatically on first open.

### .NET Not Found
Install .NET 8.0 SDK: https://dotnet.microsoft.com/download/dotnet/8.0

---

That's it! Build in Android Studio, build Windows from terminal.
