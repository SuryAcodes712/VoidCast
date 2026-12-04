using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.Win32;
using Suryacast.Core.Protocol;

namespace Suryacast.Core.Adb
{
    public class AdbService
    {
        public const string PACKAGE_NAME = "com.suryacast.companion";
        public const string ACTIVITY_NAME = "com.suryacast.companion/.MainActivity";

        private readonly string? _customAdbPath;
        private readonly string? _customApkPath;

        public AdbService(string? customAdbPath = null, string? customApkPath = null)
        {
            _customAdbPath = customAdbPath;
            _customApkPath = customApkPath;
        }

        public virtual string? FindAdbPath()
        {
            if (!string.IsNullOrEmpty(_customAdbPath) && File.Exists(_customAdbPath))
                return _customAdbPath;

            string baseDir = AppDomain.CurrentDomain.BaseDirectory;

            string[] candidates = new[]
            {
                Path.Combine(baseDir, "adb.exe"),
                Path.Combine(baseDir, "release", "adb.exe"),
                Path.Combine(baseDir, "..", "release", "adb.exe"),
                Path.Combine(baseDir, "..", "..", "release", "adb.exe"),
                Path.Combine(baseDir, "..", "..", "..", "..", "release", "adb.exe"),
                @"X:\Downloads\Suryacast\release\adb.exe",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Android\Sdk\platform-tools\adb.exe")
            };

            foreach (var path in candidates)
            {
                try
                {
                    string fullPath = Path.GetFullPath(path);
                    if (File.Exists(fullPath)) return fullPath;
                }
                catch {}
            }

            return "adb"; // Fallback to PATH
        }

        public string? FindApkPath()
        {
            if (!string.IsNullOrEmpty(_customApkPath) && File.Exists(_customApkPath))
                return _customApkPath;

            string baseDir = AppDomain.CurrentDomain.BaseDirectory;

            string[] candidates = new[]
            {
                Path.Combine(baseDir, "app-debug.apk"),
                Path.Combine(baseDir, "release", "app-debug.apk"),
                Path.Combine(baseDir, "..", "release", "app-debug.apk"),
                Path.Combine(baseDir, "..", "..", "release", "app-debug.apk"),
                Path.Combine(baseDir, "..", "..", "..", "..", "android", "app", "build", "outputs", "apk", "debug", "app-debug.apk"),
                Path.Combine(baseDir, "..", "..", "..", "..", "..", "android", "app", "build", "outputs", "apk", "debug", "app-debug.apk"),
                @"X:\Downloads\Suryacast4K_Documentation_and_Antigravity_Prompts\android\app\build\outputs\apk\debug\app-debug.apk",
                @"X:\Downloads\Suryacast\release\app-debug.apk"
            };

            foreach (var path in candidates)
            {
                try
                {
                    string fullPath = Path.GetFullPath(path);
                    if (File.Exists(fullPath)) return fullPath;
                }
                catch {}
            }

            return null;
        }

        public virtual async Task<(int ExitCode, string Output, string Error)> RunAdbCommandAsync(string arguments)
        {
            string adb = FindAdbPath() ?? "adb";
            var psi = new ProcessStartInfo
            {
                FileName = adb,
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var process = new Process { StartInfo = psi };
            process.Start();

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            await process.WaitForExitAsync();
            string output = await stdoutTask;
            string error = await stderrTask;

            return (process.ExitCode, output, error);
        }

        public static string ComputeFileSha256(string filePath)
        {
            if (!File.Exists(filePath)) return string.Empty;
            using var sha = SHA256.Create();
            using var stream = File.OpenRead(filePath);
            byte[] hash = sha.ComputeHash(stream);
            return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
        }

        private static string GetHashFilePath(string serial)
        {
            string safeSerial = string.Concat(serial.Split(Path.GetInvalidFileNameChars()));
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            return Path.Combine(baseDir, $".installed_hash_{safeSerial}.txt");
        }

        private static string? ReadCachedHash(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    return File.ReadAllText(path).Trim();
                }
            }
            catch { }
            return null;
        }

        private static void WriteCachedHash(string path, string hash)
        {
            try
            {
                if (!string.IsNullOrEmpty(hash))
                {
                    File.WriteAllText(path, hash);
                }
            }
            catch { }
        }

        /// <summary>
        /// Inspects Windows PnP registry to diagnose if an Android device is plugged in but in 'Charging only' mode.
        /// </summary>
        public static string? DiagnoseWindowsUsbState()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return null;

            try
            {
                using var usbKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB");
                if (usbKey == null) return null;

                foreach (string subName in usbKey.GetSubKeyNames())
                {
                    // Check known Android vendor IDs: 2717 = Xiaomi/POCO, 04E8 = Samsung, 18D1 = Google, 2A70 = OnePlus, etc.
                    if (subName.StartsWith("VID_2717", StringComparison.OrdinalIgnoreCase))
                    {
                        if (subName.Contains("PID_FF08", StringComparison.OrdinalIgnoreCase))
                        {
                            return "POCO / Xiaomi phone connected, but in 'Charging only' mode! On phone: Swipe down notification bar, tap 'Charging this device' and select 'File Transfer'.";
                        }
                    }
                    else if (subName.StartsWith("VID_04E8", StringComparison.OrdinalIgnoreCase) ||
                             subName.StartsWith("VID_18D1", StringComparison.OrdinalIgnoreCase) ||
                             subName.StartsWith("VID_2A70", StringComparison.OrdinalIgnoreCase))
                    {
                        // Check if device has no composite ADB interface
                        if (subName.Contains("PID_6860", StringComparison.OrdinalIgnoreCase) || subName.Contains("PID_4EE1", StringComparison.OrdinalIgnoreCase))
                        {
                            return "Android phone connected via USB. Ensure 'File Transfer' is selected and 'USB Debugging' is enabled.";
                        }
                    }
                }
            }
            catch
            {
                // Registry read failure fallback
            }

            return null;
        }

        private string? _lastConfiguredSerial = null;

        /// <summary>
        /// Silently checks for an authorized USB-debugging ADB device and configures it when present.
        /// Returns false quietly (without emitting error notices) when USB Debugging is off or unauthorized.
        /// </summary>
        public async Task<bool> CheckAndConfigureIfUsbDebuggingPresentAsync(IProgress<string>? progress = null, bool force = false)
        {
            string? adb = FindAdbPath();
            if (string.IsNullOrEmpty(adb))
                return false;

            string devicesOutput;
            try
            {
                var (code, output, _) = await RunAdbCommandAsync("devices");
                if (code != 0)
                    return false;
                devicesOutput = output;
            }
            catch
            {
                return false;
            }

            var devices = AdbParser.ParseDeviceList(devicesOutput);
            AdbDeviceInfo? readyDevice = devices.Find(d => d.IsReady);
            if (readyDevice == null)
            {
                _lastConfiguredSerial = null;
                return false;
            }

            if (!force && string.Equals(readyDevice.Serial, _lastConfiguredSerial, StringComparison.Ordinal))
            {
                return true;
            }

            return await ConfigureReadyDeviceAsync(readyDevice.Serial, progress, force);
        }

        public async Task<bool> DeployOrUpdateCompanionAsync(IProgress<string>? progress = null, bool force = false)
        {
            string? adb = FindAdbPath();
            if (string.IsNullOrEmpty(adb))
            {
                progress?.Report("ADB executable not found. Please install Android Platform Tools.");
                return false;
            }

            progress?.Report("Scanning for connected Android devices...");
            var (code, devicesOutput, _) = await RunAdbCommandAsync("devices");
            var devices = AdbParser.ParseDeviceList(devicesOutput);

            AdbDeviceInfo? readyDevice = devices.Find(d => d.IsReady);
            if (readyDevice == null)
            {
                _lastConfiguredSerial = null;

                // Check if any device is unauthorized
                var unauthorized = devices.Find(d => string.Equals(d.State, "unauthorized", StringComparison.OrdinalIgnoreCase));
                if (unauthorized != null)
                {
                    progress?.Report($"Phone detected ({unauthorized.Serial}), but Unauthorized. Please unlock phone and tap 'Allow USB debugging'.");
                    return false;
                }

                // Check Windows USB PnP state for 'Charging only' mode
                string? pnpDiag = DiagnoseWindowsUsbState();
                if (!string.IsNullOrEmpty(pnpDiag))
                {
                    progress?.Report(pnpDiag);
                    return false;
                }

                progress?.Report("No Android phone detected. Plug in USB cable & enable 'USB debugging'.");
                return false;
            }

            return await ConfigureReadyDeviceAsync(readyDevice.Serial, progress, force);
        }

        private async Task<bool> ConfigureReadyDeviceAsync(string serial, IProgress<string>? progress, bool force)
        {
            progress?.Report($"Device detected: {serial}");

            string? apkPath = FindApkPath();
            if (string.IsNullOrEmpty(apkPath) || !File.Exists(apkPath))
            {
                progress?.Report("Companion APK not found. Please build the Android app first.");
                return false;
            }

            // Check if installed on device and whether APK SHA-256 changed since last deploy
            var (_, pmOutput, _) = await RunAdbCommandAsync($"-s {serial} shell pm list packages {PACKAGE_NAME}");
            bool isInstalled = AdbParser.IsPackageInstalled(pmOutput, PACKAGE_NAME);

            string currentHash = ComputeFileSha256(apkPath);
            string hashFilePath = GetHashFilePath(serial);
            string? lastHash = ReadCachedHash(hashFilePath);
            bool shouldInstall = force || AdbParser.ShouldInstall(isInstalled, currentHash, lastHash);

            if (shouldInstall)
            {
                string action = isInstalled ? "Updating companion app" : "Installing companion app";
                progress?.Report($"{action}...");

                // -r: reinstall existing keeping data, -d: allow version downgrade if needed
                var (installCode, installOut, installErr) = await RunAdbCommandAsync($"-s {serial} install -r -d \"{apkPath}\"");
                if (installCode == 0 && (installOut.Contains("Success") || !installErr.Contains("Failure")))
                {
                    WriteCachedHash(hashFilePath, currentHash);
                    progress?.Report("Companion app installed successfully!");
                }
                else
                {
                    progress?.Report($"Install notice: {installOut} {installErr}");
                }
            }
            else
            {
                progress?.Report("Companion app is up to date on phone. Preparing connection...");
            }

            // Setup high speed tunnel (Phone -> PC)
            progress?.Report($"Configuring 0ms USB tunnel (ports {ProtocolConstants.DEFAULT_PORT}/{ProtocolConstants.DEFAULT_AUDIO_CONTROL_PORT})...");
            await RunAdbCommandAsync($"-s {serial} forward --remove-all");
            await RunAdbCommandAsync($"-s {serial} reverse --remove-all");
            await RunAdbCommandAsync($"-s {serial} reverse tcp:{ProtocolConstants.DEFAULT_PORT} tcp:{ProtocolConstants.DEFAULT_PORT}");
            await RunAdbCommandAsync($"-s {serial} reverse tcp:{ProtocolConstants.DEFAULT_AUDIO_CONTROL_PORT} tcp:{ProtocolConstants.DEFAULT_AUDIO_CONTROL_PORT}");

            // Grant permissions & wake phone display
            await RunAdbCommandAsync($"-s {serial} shell appops set {PACKAGE_NAME} PROJECT_MEDIA default");
            await RunAdbCommandAsync($"-s {serial} shell pm grant {PACKAGE_NAME} android.permission.RECORD_AUDIO");
            await RunAdbCommandAsync($"-s {serial} shell pm grant {PACKAGE_NAME} android.permission.POST_NOTIFICATIONS");
            await RunAdbCommandAsync($"-s {serial} shell input keyevent KEYCODE_WAKEUP");

            // Launch the app
            progress?.Report("Opening Suryacast Companion on phone...");
            await RunAdbCommandAsync($"-s {serial} shell am start -n {ACTIVITY_NAME} --ez extra_auto_prompt true");
            progress?.Report("Ready! Suryacast Companion is running on your phone.");

            _lastConfiguredSerial = serial;
            return true;
        }

        public async Task<bool> PromptPhoneToStartCaptureAsync()
        {
            string? adb = FindAdbPath();
            if (string.IsNullOrEmpty(adb)) return false;

            var (code, devicesOutput, _) = await RunAdbCommandAsync("devices");
            var devices = AdbParser.ParseDeviceList(devicesOutput);
            var readyDevice = devices.Find(d => d.IsReady);
            if (readyDevice == null) return false;

            string serial = readyDevice.Serial;

            // Ensure reverse tunnels are configured
            await RunAdbCommandAsync($"-s {serial} reverse tcp:{ProtocolConstants.DEFAULT_PORT} tcp:{ProtocolConstants.DEFAULT_PORT}");
            await RunAdbCommandAsync($"-s {serial} reverse tcp:{ProtocolConstants.DEFAULT_AUDIO_CONTROL_PORT} tcp:{ProtocolConstants.DEFAULT_AUDIO_CONTROL_PORT}");

            // Wake up phone screen if display is off
            await RunAdbCommandAsync($"-s {serial} shell input keyevent KEYCODE_WAKEUP");

            // Launch companion app with auto-prompt extra so it immediately asks the user to start screen cast
            await RunAdbCommandAsync($"-s {serial} shell am start -n {ACTIVITY_NAME} --ez extra_auto_prompt true");

            return true;
        }
    }
}
