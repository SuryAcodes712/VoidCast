# Single-Logo Windows App Launch Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Make **Suryacast 4K** launch directly from a single **Suryacast 4K** logo on the Windows Desktop and Start Menu (and `release/Suryacast.exe`) with instant startup, single-instance window focus, and in-app QR phone setup fallback.

**Architecture:** Embed a custom multi-resolution `Suryacast.ico` logo into `Suryacast.App`, move pure single-instance mutex + named-pipe activation logic into `Suryacast.Core` so it is unit-tested on `net8.0`, add a dark-themed `QrInstallWindow` fallback inside `Suryacast.App` powered by `ApkHttpServer`, then publish unpacked to `release/` and create Windows `.lnk` logo shortcuts on the Desktop and Start Menu.

**Tech Stack:** .NET 8 WPF (`Suryacast.App`), .NET 8 Class Library (`Suryacast.Core`), xUnit (`Suryacast.Core.Tests`), Windows Shell COM (`WScript.Shell`) for `.lnk` shortcuts.

**Spec:** [2026-12-05-single-logo-windows-app-design.md](file:///x:/Downloads/Suryacast4K_Documentation_and_Antigravity_Prompts/docs/superpowers/specs/2026-12-05-single-logo-windows-app-design.md)

## Global Constraints
- Target framework remains `net8.0-windows` (`Suryacast.App`) and `net8.0` (`Suryacast.Core`, `Suryacast.Core.Tests`), offline `--no-restore` compatible.
- Preserve unpacked layout in `release/` (`Suryacast.exe`, native FFmpeg DLLs, `adb.exe`, `app-debug.apk`) for zero extraction delay and existing `AdbService` (`AppDomain.CurrentDomain.BaseDirectory`) compatibility.
- Preserve `audiomobile/` snapshot completely untouched.
- No `.exe` installer wizard, no Windows Settings uninstaller registration, and no console/CMD window flashing on logo click.
- No modifications to `android/` APK sources.

## Review Focus
1. **Shortcut WorkingDirectory != `release\`:** Launching `release\Suryacast.exe` when CWD is `System32` or `Desktop` must resolve native FFmpeg DLLs, `adb.exe`, and `app-debug.apk` from `AppDomain.CurrentDomain.BaseDirectory` and shortcut `WorkingDirectory` must be set to `release\`.
2. **Double-clicking the logo while already running:** Clicking the Desktop/Start Menu **Suryacast 4K** icon a second time must bring the running window to front and exit cleanly without throwing a TCP port `7777` bind error.
3. **Abandoned mutex after hard crash:** If a previous `Suryacast.exe` terminated abnormally leaving an abandoned mutex, `SingleInstanceCoordinator` must catch `AbandonedMutexException` and treat the new process as primary cleanly.
4. **Clicking "Install Phone App" with no ADB device or busy port `8889`:** If `DeployOrUpdateCompanionAsync` returns `false`, `ApkHttpServer` must bind `8889` (or fall back cleanly to an ephemeral port on `SocketException`), show `QrInstallWindow`, and stop cleanly when closed.
5. **Invalid `.ico` or missing WPF `pack://` resource:** Embedding a malformed icon triggers XAML `IOException` at launch; tests verify `ICONDIR` header, >=4 multi-res PNG frames (`16/32/48/256`), `.csproj` `<ApplicationIcon>` + `<Resource>`, and `MainWindow.xaml` `Icon`.

---

### Task 1: Custom Multi-Resolution App Logo (`Suryacast.ico`) & Icon Wiring

**Files:**
- Create: `windows/src/Suryacast.App/Assets/Suryacast.ico`
- Modify: `windows/src/Suryacast.App/Suryacast.App.csproj:3-34`
- Modify: `windows/src/Suryacast.App/MainWindow.xaml:1-11`
- Test: `windows/tests/Suryacast.Core.Tests/AppPackagingAndActivationTests.cs`

**Interfaces:**
- Produces: `windows/src/Suryacast.App/Assets/Suryacast.ico` embedded as `<ApplicationIcon>` and `<Resource>` (`pack://application:,,,/Assets/Suryacast.ico`) for Task 3 (`QrInstallWindow`) and Task 4 (`release\Suryacast.exe` icon).

- [ ] **Step 1: Write the failing tests for `.ico` integrity and icon wiring**

Create `windows/tests/Suryacast.Core.Tests/AppPackagingAndActivationTests.cs` with `SuryacastIcon_ExistsAndHasMultiResolutionPngFrames` and `AppProjectAndMainWindow_WireSuryacastIcon`:
```csharp
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace Suryacast.Core.Tests
{
    public class AppPackagingAndActivationTests
    {
        private static string FindRepoRoot()
        {
            string? dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                if (File.Exists(Path.Combine(dir, "windows", "src", "Suryacast.App", "Suryacast.App.csproj")))
                    return dir;
                dir = Directory.GetParent(dir)?.FullName;
            }
            throw new DirectoryNotFoundException("Could not locate repository root.");
        }

        [Fact]
        public void SuryacastIcon_ExistsAndHasMultiResolutionPngFrames()
        {
            string icoPath = Path.Combine(FindRepoRoot(), "windows", "src", "Suryacast.App", "Assets", "Suryacast.ico");
            Assert.True(File.Exists(icoPath), $"Expected icon file at {icoPath}");

            byte[] bytes = File.ReadAllBytes(icoPath);
            Assert.True(bytes.Length > 64);
            Assert.Equal(0, BitConverter.ToUInt16(bytes, 0)); // Reserved == 0
            Assert.Equal(1, BitConverter.ToUInt16(bytes, 2)); // Type == 1 (ICO)
            ushort count = BitConverter.ToUInt16(bytes, 4);
            Assert.True(count >= 4, $"Expected at least 4 icon sizes, got {count}");

            var sizes = new HashSet<int>();
            byte[] pngSig = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
            for (int i = 0; i < count; i++)
            {
                int entryOffset = 6 + i * 16;
                int width = bytes[entryOffset] == 0 ? 256 : bytes[entryOffset];
                int height = bytes[entryOffset + 1] == 0 ? 256 : bytes[entryOffset + 1];
                Assert.Equal(width, height);
                sizes.Add(width);

                uint imgSize = BitConverter.ToUInt32(bytes, entryOffset + 8);
                uint imgOffset = BitConverter.ToUInt32(bytes, entryOffset + 12);
                Assert.True(imgOffset + imgSize <= bytes.Length);
                Assert.Equal(pngSig, bytes.Skip((int)imgOffset).Take(8).ToArray());
            }

            Assert.Contains(16, sizes);
            Assert.Contains(32, sizes);
            Assert.Contains(48, sizes);
            Assert.Contains(256, sizes);
        }

        [Fact]
        public void AppProjectAndMainWindow_WireSuryacastIcon()
        {
            string root = FindRepoRoot();
            string csproj = File.ReadAllText(Path.Combine(root, "windows", "src", "Suryacast.App", "Suryacast.App.csproj"));
            string xaml = File.ReadAllText(Path.Combine(root, "windows", "src", "Suryacast.App", "MainWindow.xaml"));

            Assert.Contains("<ApplicationIcon>Assets\\Suryacast.ico</ApplicationIcon>", csproj);
            Assert.Contains("Assets\\Suryacast.ico", csproj);
            Assert.Contains("pack://application:,,,/Assets/Suryacast.ico", xaml);
        }
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test windows/tests/Suryacast.Core.Tests/Suryacast.Core.Tests.csproj --no-restore --filter AppPackagingAndActivationTests`  
Expected: FAIL (`Expected icon file at ...` and `<ApplicationIcon>` not found).

- [ ] **Step 3: Generate crisp multi-resolution `windows/src/Suryacast.App/Assets/Suryacast.ico`**

Generate PNG frames at `16`, `32`, `48`, and `256` px (dark `#0F1117` rounded square tile with `#1E293B` border, `#38BDF8` sky-blue outer broadcast arc + crisp lightning bolt mark matching `⚡ SURYACAST 4K`) using `System.Drawing` in a one-shot PowerShell script (run directly via `run_command` without leaving any generator script in the repo) and pack them into `windows/src/Suryacast.App/Assets/Suryacast.ico` as a valid PNG-compressed Windows `.ico` container.

- [ ] **Step 4: Wire icon in `Suryacast.App.csproj` and `MainWindow.xaml`**

Add `<ApplicationIcon>Assets\Suryacast.ico</ApplicationIcon>` inside the primary `<PropertyGroup>` and `<Resource Include="Assets\Suryacast.ico" />` in an `<ItemGroup>` in `windows/src/Suryacast.App/Suryacast.App.csproj`. Add `Icon="pack://application:,,,/Assets/Suryacast.ico"` on the `<Window>` element in `windows/src/Suryacast.App/MainWindow.xaml`.

- [ ] **Step 5: Run tests and WPF compile check to verify pass**

Run:
- `dotnet test windows/tests/Suryacast.Core.Tests/Suryacast.Core.Tests.csproj --no-restore --filter AppPackagingAndActivationTests`
- `dotnet build windows/src/Suryacast.App/Suryacast.App.csproj -c Release --no-restore`  
Expected: PASS (`2` new tests pass, WPF build exits `0` with `Assets/Suryacast.ico` embedded).

- [ ] **Step 6: Commit**

```bash
git add windows/src/Suryacast.App/Assets/Suryacast.ico windows/src/Suryacast.App/Suryacast.App.csproj windows/src/Suryacast.App/MainWindow.xaml windows/tests/Suryacast.Core.Tests/AppPackagingAndActivationTests.cs
git commit -m "feat: add custom Suryacast 4K app logo and icon wiring"
```

---

### Task 2: Single-Instance Launch Coordinator & Existing-Window Focus

**Files:**
- Create: `windows/src/Suryacast.Core/App/SingleInstanceCoordinator.cs`
- Modify: `windows/src/Suryacast.App/App.xaml.cs:1-57`
- Test: `windows/tests/Suryacast.Core.Tests/AppPackagingAndActivationTests.cs`

**Interfaces:**
- Produces:
  - `Suryacast.Core.App.SingleInstanceCoordinator(string instanceKey = "Suryacast4K_SingleInstance")`
  - `bool IsPrimaryInstance { get; }`
  - `void StartActivationListener(Action onActivate)`
  - `bool SignalExistingInstance(int timeoutMs = 1500)`

- [ ] **Step 1: Write the failing unit tests for single-instance coordination**

Add these tests to `windows/tests/Suryacast.Core.Tests/AppPackagingAndActivationTests.cs`:
```csharp
        [Fact]
        public void SingleInstanceCoordinator_SecondInstanceFailsLockAndSignalsPrimary()
        {
            string key = $"SuryacastTest_{Guid.NewGuid():N}";
            using var primary = new Suryacast.Core.App.SingleInstanceCoordinator(key);
            Assert.True(primary.IsPrimaryInstance);

            using var activated = new System.Threading.ManualResetEventSlim(false);
            primary.StartActivationListener(() => activated.Set());

            using var secondary = new Suryacast.Core.App.SingleInstanceCoordinator(key);
            Assert.False(secondary.IsPrimaryInstance);

            bool signaled = secondary.SignalExistingInstance(2000);
            Assert.True(signaled);
            Assert.True(activated.Wait(2000), "Primary instance activation callback was not invoked.");
        }

        [Fact]
        public void SingleInstanceCoordinator_ReleasesLockOnDisposeAndHandlesNoListenerGracefully()
        {
            string key = $"SuryacastTest_{Guid.NewGuid():N}";
            var first = new Suryacast.Core.App.SingleInstanceCoordinator(key);
            Assert.True(first.IsPrimaryInstance);
            Assert.False(first.SignalExistingInstance(150)); // No pipe server started
            first.Dispose();

            using var replacement = new Suryacast.Core.App.SingleInstanceCoordinator(key);
            Assert.True(replacement.IsPrimaryInstance);
        }

        [Fact]
        public async System.Threading.Tasks.Task SingleInstanceCoordinator_RecoversAbandonedMutexCleanly()
        {
            string key = $"SuryacastTest_{Guid.NewGuid():N}";
            string mutexName = $@"Local\{key}_Mutex";
            System.Threading.Mutex? leaked = null;

            await System.Threading.Tasks.Task.Run(() =>
            {
                leaked = new System.Threading.Mutex(true, mutexName, out bool created);
                Assert.True(created);
                // Deliberately exit thread without calling ReleaseMutex()
            });

            using var recovered = new Suryacast.Core.App.SingleInstanceCoordinator(key);
            Assert.True(recovered.IsPrimaryInstance);
            GC.KeepAlive(leaked);
            leaked?.Dispose();
        }
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test windows/tests/Suryacast.Core.Tests/Suryacast.Core.Tests.csproj --no-restore --filter AppPackagingAndActivationTests`  
Expected: FAIL (`SingleInstanceCoordinator` does not exist).

- [ ] **Step 3: Implement `SingleInstanceCoordinator` in `windows/src/Suryacast.Core/App/SingleInstanceCoordinator.cs`**

Implement `public sealed class SingleInstanceCoordinator : IDisposable`:
- In constructor: create `new Mutex(initiallyOwned: true, $@"Local\{instanceKey}_Mutex", out bool createdNew)`. If `createdNew` is `true`, set `_ownsMutex = true` and `IsPrimaryInstance = true`. Otherwise call `_mutex.WaitOne(0, false)` inside `try { _ownsMutex = acquired; } catch (AbandonedMutexException) { _ownsMutex = true; }` so abandoned mutexes from crashed processes are reclaimed while live concurrent instances yield `IsPrimaryInstance = false`. In `Dispose()`, cancel `_cts`, release `_mutex` only when `_ownsMutex` is `true`, and dispose `_mutex`.
- `StartActivationListener(Action onActivate)`: background loop using `NamedPipeServerStream($@"{_instanceKey}_Pipe", PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous)` calling `WaitForConnectionAsync(_cts.Token)`, reading `"ACTIVATE"` line via `StreamReader`, invoking `onActivate?.Invoke()`, disconnecting cleanly until `_cts` cancelled.
- `SignalExistingInstance(int timeoutMs = 1500)`: connects `NamedPipeClientStream(".", $@"{_instanceKey}_Pipe", PipeDirection.Out)`, calls `Connect(timeoutMs)`, writes `"ACTIVATE\n"`, flushes, returns `true`; catches `TimeoutException` / `IOException` / `OperationCanceledException` and returns `false`.

- [ ] **Step 4: Wire `SingleInstanceCoordinator` into `windows/src/Suryacast.App/App.xaml.cs`**

In `App.OnStartup`:
- Construct `_singleInstance = new SingleInstanceCoordinator();`.
- If `!_singleInstance.IsPrimaryInstance`: call `_singleInstance.SignalExistingInstance()`, `_singleInstance.Dispose()`, `_singleInstance = null`, `Shutdown(0)`, and `return` before loading FFmpeg or creating `MainWindow`.
- After showing `mainWindow`, call `_singleInstance.StartActivationListener(() => Dispatcher.BeginInvoke(() => ActivateExistingWindow()));`.
- `ActivateExistingWindow()`: if `MainWindow is Window win`, restore `WindowState = WindowState.Normal` when `WindowState == WindowState.Minimized`, call `win.Show()`, toggle momentary `Topmost` (saving/restoring original `win.Topmost`) so Windows brings it reliably above other apps, call `win.Activate()` and `win.Focus()`.
- Override `OnExit(ExitEventArgs e)` to dispose `_singleInstance`.

- [ ] **Step 5: Run unit tests & WPF build to verify pass**

Run:
- `dotnet test windows/tests/Suryacast.Core.Tests/Suryacast.Core.Tests.csproj --no-restore --filter AppPackagingAndActivationTests`
- `dotnet build windows/src/Suryacast.App/Suryacast.App.csproj -c Release --no-restore`  
Expected: PASS (`4` tests pass, WPF app compiles cleanly).

- [ ] **Step 6: Commit**

```bash
git add windows/src/Suryacast.Core/App/SingleInstanceCoordinator.cs windows/src/Suryacast.App/App.xaml.cs windows/tests/Suryacast.Core.Tests/AppPackagingAndActivationTests.cs
git commit -m "feat: add single-instance guard and window focus activation"
```

---

### Task 3: In-App QR / Browser APK Fallback & `ApkHttpServer` Port Fallback

**Files:**
- Modify: `windows/src/Suryacast.Core/Adb/ApkHttpServer.cs:58-79`
- Create: `windows/src/Suryacast.App/QrInstallWindow.xaml`
- Create: `windows/src/Suryacast.App/QrInstallWindow.xaml.cs`
- Modify: `windows/src/Suryacast.App/MainWindow.xaml.cs:286-313,758-774`
- Test: `windows/tests/Suryacast.Core.Tests/AppPackagingAndActivationTests.cs`

**Interfaces:**
- Consumes: `ApkHttpServer.BuildQrPngBytes(string url)`, `ApkHttpServer.GetDownloadUrl()`, `ApkHttpServer.GetConnectDeepLinkUrl()`, `Assets/Suryacast.ico`.
- Produces: `QrInstallWindow(byte[] qrPngBytes, string downloadUrl, string? adbHint)` modal dialog shown automatically from `MainWindow.BtnDeployPhone_Click` when ADB USB deployment returns `false`.

- [ ] **Step 1: Write the failing test for `ApkHttpServer` port-collision fallback & QR PNG bytes**

Add to `windows/tests/Suryacast.Core.Tests/AppPackagingAndActivationTests.cs`:
```csharp
        [Fact]
        public void ApkHttpServer_BusyPortFallsBackToEphemeralPortAndGeneratesValidQrPng()
        {
            using var blocker = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Any, 0);
            blocker.Start();
            int busyPort = ((System.Net.IPEndPoint)blocker.LocalEndpoint).Port;

            using var server = new Suryacast.Core.Adb.ApkHttpServer(port: busyPort);
            server.Start();

            Assert.True(server.IsRunning, "ApkHttpServer should fall back to an ephemeral port if configured port is busy.");
            Assert.NotEqual(busyPort, server.Port);
            Assert.True(server.Port > 0);

            byte[] png = Suryacast.Core.Adb.ApkHttpServer.BuildQrPngBytes(server.GetDownloadUrl());
            Assert.True(png.Length > 32);
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, png[..4]);
        }
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test windows/tests/Suryacast.Core.Tests/Suryacast.Core.Tests.csproj --no-restore --filter AppPackagingAndActivationTests`  
Expected: FAIL (`ApkHttpServer` currently catches `SocketException` and leaves `IsRunning == false`).

- [ ] **Step 3: Add ephemeral port fallback in `ApkHttpServer.Start()` (`windows/src/Suryacast.Core/Adb/ApkHttpServer.cs`)**

In `ApkHttpServer.Start()`: try binding `_configuredPort`; if `SocketException` occurs and `_configuredPort != 0`, bind `new TcpListener(IPAddress.Any, 0)` instead, start it, update `Port = ((IPEndPoint)_listener.LocalEndpoint).Port`, and set `IsRunning = true`. Note: also reuse `ExclusiveAddressUse = false` / standard `TcpListener` cleanly (only fallback on `SocketException` when `_configuredPort != 0`).

- [ ] **Step 4: Create `QrInstallWindow.xaml` and `QrInstallWindow.xaml.cs`**

Create dark-themed modal window (`Background="#0F1117"`, `Icon="pack://application:,,,/Assets/Suryacast.ico"`, `WindowStartupLocation="CenterOwner"`, `ResizeMode="NoResize"`, ~`430x540`) containing:
- Title `"Install Suryacast Companion on Phone"`
- Optional ADB hint banner (e.g., if USB Debugging isn't enabled yet, explain why Wi-Fi install opened)
- Centered crisp white-framed QR code `Image` (`BitmapImage` decoded cleanly from `MemoryStream(qrPngBytes)` with `BitmapCacheOption.OnLoad`)
- Monospace URL box showing `downloadUrl` + `"Copy URL"` button (`Clipboard.SetText`) + `"Close"` button.

- [ ] **Step 5: Wire QR fallback into `BtnDeployPhone_Click` in `windows/src/Suryacast.App/MainWindow.xaml.cs`**

In `BtnDeployPhone_Click`:
- Keep `_adbService.DeployOrUpdateCompanionAsync(progress, force: true)` first.
- If `success` is `true`, auto-start receiver if stopped (existing behavior).
- If `success` is `false`:
  - Check `string? apkPath = _adbService.FindApkPath();` — if null/missing, update `TxtStatus.Text = "Phone app APK not found next to Suryacast.exe."` and return.
  - Otherwise ensure receiver server is started (`BtnToggleServer_Click` if `_server == null || !_server.IsRunning`) so the phone can immediately connect after installing.
  - Start `using var apkHttp = new ApkHttpServer(port: 8889, customApkPath: apkPath, videoPort: ProtocolConstants.DEFAULT_PORT, audioControlPort: ProtocolConstants.DEFAULT_AUDIO_CONTROL_PORT); apkHttp.Start();`.
  - If `apkHttp.IsRunning`, generate `qrBytes = ApkHttpServer.BuildQrPngBytes(apkHttp.GetDownloadUrl())`, show `new QrInstallWindow(qrBytes, apkHttp.GetDownloadUrl(), TxtStatus.Text) { Owner = this }.ShowDialog();`, and update `TxtStatus.Text = "Ready — open Suryacast on your phone or plug in USB."`.

- [ ] **Step 6: Run tests and WPF build to verify pass**

Run:
- `dotnet test windows/tests/Suryacast.Core.Tests/Suryacast.Core.Tests.csproj --no-restore`
- `dotnet build windows/src/Suryacast.App/Suryacast.App.csproj -c Release --no-restore`  
Expected: PASS (`all` existing + 5 new tests pass, WPF compiles cleanly).

- [ ] **Step 7: Commit**

```bash
git add windows/src/Suryacast.Core/Adb/ApkHttpServer.cs windows/src/Suryacast.App/QrInstallWindow.xaml windows/src/Suryacast.App/QrInstallWindow.xaml.cs windows/src/Suryacast.App/MainWindow.xaml.cs windows/tests/Suryacast.Core.Tests/AppPackagingAndActivationTests.cs
git commit -m "feat: add in-app QR APK install fallback and port resilience"
```

---

### Task 4: Publish `release/`, Create Windows Desktop & Start Menu Logo Shortcuts, and Verify One-Click Launch

**Files:**
- Publish output: `release/` (`Suryacast.exe`, `Suryacast.Core.dll`, `Suryacast.dll`, native FFmpeg DLLs, `adb.exe`, `app-debug.apk`)
- Create shortcuts (outside repo, in user Windows shell locations):
  - `%USERPROFILE%\Desktop\Suryacast 4K.lnk` (or actual Windows `Desktop` folder via `[Environment]::GetFolderPath('Desktop')`)
  - `%APPDATA%\Microsoft\Windows\Start Menu\Programs\Suryacast 4K.lnk`

**Interfaces:**
- Consumes: Task 1 icon (`Suryacast.exe` resource 0), Task 2 single-instance activation, Task 3 `QrInstallWindow`.
- Produces: Ready-to-click **Suryacast 4K** logo on Desktop & Start Menu and up-to-date `release/` build.

- [ ] **Step 1: Publish `Suryacast.App` cleanly into `release/`**

Run: `dotnet publish windows/src/Suryacast.App/Suryacast.App.csproj -c Release -r win-x64 --no-restore -o release`  
Verify `release/Suryacast.exe`, `release/app-debug.apk`, `release/adb.exe`, and FFmpeg DLLs are present, and remove any `.pdb` files in `release/`.

- [ ] **Step 2: Create Desktop and Start Menu `.lnk` shortcuts pointing to `release\Suryacast.exe`**

Use `WScript.Shell` in PowerShell to create:
- `$([Environment]::GetFolderPath('Desktop'))\Suryacast 4K.lnk`
- `$([Environment]::GetFolderPath('Programs'))\Suryacast 4K.lnk`
Both with:
- `TargetPath = "X:\Downloads\Suryacast4K_Documentation_and_Antigravity_Prompts\release\Suryacast.exe"`
- `WorkingDirectory = "X:\Downloads\Suryacast4K_Documentation_and_Antigravity_Prompts\release"`
- `IconLocation = "X:\Downloads\Suryacast4K_Documentation_and_Antigravity_Prompts\release\Suryacast.exe,0"`
- `Description = "Suryacast 4K - Low-Latency Screen Mirroring & OBS Capture"`
- `WindowStyle = 1` (Normal, zero console window)

- [ ] **Step 3: Clean up `.pdb` / any stray build outputs and run full test + live launch verification**

1. Run full test suite: `dotnet test windows/tests/Suryacast.Core.Tests/Suryacast.Core.Tests.csproj --no-restore` (`0` failed, `0` skipped).
2. Remove any `release\*.pdb` and check `suryacast_crash.log` does not exist.
3. Launch `release\Suryacast.exe` from outside the `release/` working directory (e.g., `WorkingDirectory = $env:TEMP`) simulating a Desktop shortcut click, wait 3 seconds, confirm `Get-Process Suryacast` shows 1 active process with a valid `MainWindowHandle != 0` and `"Suryacast 4K"` window title, invoke a second launch and confirm `Get-Process Suryacast` still has only 1 process (single-instance guard activated existing window without error), then stop the test process cleanly (`CloseMainWindow()`).
4. Verify no `suryacast_crash.log` was created in `release/` and `audiomobile/` timestamp/file count remained untouched.

- [ ] **Step 4: Commit tracked source/spec/plan changes cleanly**

```bash
git add docs/superpowers/specs/2026-12-05-single-logo-windows-app-design.md docs/superpowers/plans/2026-12-05-single-logo-windows-app.md
git commit -m "docs: add design spec and plan for single-logo Windows app launch"
```
