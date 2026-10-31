using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;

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

        public string? FindAdbPath()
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

        public async Task<(int ExitCode, string Output, string Error)> RunAdbCommandAsync(string arguments)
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

        public async Task<bool> DeployOrUpdateCompanionAsync(IProgress<string>? progress = null)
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
                progress?.Report("No Android device detected in USB debugging mode.");
                return false;
            }

            string serial = readyDevice.Serial;
            progress?.Report($"Device detected: {serial}");

            string? apkPath = FindApkPath();
            if (string.IsNullOrEmpty(apkPath) || !File.Exists(apkPath))
            {
                progress?.Report("Companion APK not found. Please build the Android app first.");
                return false;
            }

            // Check if installed on device
            var (_, pmOutput, _) = await RunAdbCommandAsync($"-s {serial} shell pm list packages {PACKAGE_NAME}");
            bool isInstalled = AdbParser.IsPackageInstalled(pmOutput, PACKAGE_NAME);

            string currentHash = ComputeFileSha256(apkPath);
            string hashMarkerPath = Path.Combine(Path.GetDirectoryName(apkPath)!, $".installed_hash_{serial}.txt");
            string lastInstalledHash = File.Exists(hashMarkerPath) ? (await File.ReadAllTextAsync(hashMarkerPath)).Trim() : string.Empty;

            bool shouldInstall = AdbParser.ShouldInstall(isInstalled, currentHash, lastInstalledHash);

            if (shouldInstall)
            {
                string action = isInstalled ? "Updating existing companion app" : "Installing companion app";
                progress?.Report($"{action} (without uninstalling)...");

                // -r: reinstall existing keeping data, -d: allow version downgrade if needed, -g: grant all runtime permissions
                var (installCode, installOut, installErr) = await RunAdbCommandAsync($"-s {serial} install -r -d -g \"{apkPath}\"");
                if (installCode == 0 && (installOut.Contains("Success") || !installErr.Contains("Failure")))
                {
                    progress?.Report("Companion app installed successfully!");
                    try { await File.WriteAllTextAsync(hashMarkerPath, currentHash); } catch {}
                }
                else
                {
                    progress?.Report($"Install notice: {installOut} {installErr}");
                }
            }
            else
            {
                progress?.Report("Companion app is already up to date. Skipping re-installation!");
            }

            // Setup high speed tunnels
            progress?.Report("Configuring 0ms USB tunnel (port 8888)...");
            await RunAdbCommandAsync($"-s {serial} forward tcp:8888 tcp:8888");
            await RunAdbCommandAsync($"-s {serial} reverse tcp:8888 tcp:8888");

            // Grant screen capture / notification permissions
            await RunAdbCommandAsync($"-s {serial} shell appops set {PACKAGE_NAME} PROJECT_MEDIA allow");
            await RunAdbCommandAsync($"-s {serial} shell pm grant {PACKAGE_NAME} android.permission.RECORD_AUDIO");
            await RunAdbCommandAsync($"-s {serial} shell pm grant {PACKAGE_NAME} android.permission.POST_NOTIFICATIONS");

            // Launch the app
            progress?.Report("Launching Suryacast Companion on phone...");
            await RunAdbCommandAsync($"-s {serial} shell am start -n {ACTIVITY_NAME}");
            progress?.Report("Ready! Suryacast Companion is running on your phone.");

            return true;
        }
    }
}
