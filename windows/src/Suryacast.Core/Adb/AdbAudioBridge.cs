using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Suryacast.Core.Protocol;

namespace Suryacast.Core.Adb
{
    /// <summary>
    /// Manages the ADB-launched `AdbAudioServer` (`app_process`, uid=2000) process on Android
    /// so playback audio is redirected away from the phone speaker directly to PC over USB.
    /// </summary>
    public class AdbAudioBridge : IDisposable
    {
        private readonly AdbService _adbService;
        private readonly SemaphoreSlim _lifecycleLock = new SemaphoreSlim(1, 1);
        private Process? _process;
        private string? _activeSerial;
        private int _stopRequested;
        private bool _disposed;

        public bool IsRunning => _process is { HasExited: false };

        public event Action<string>? OnStopped;

        public AdbAudioBridge(AdbService adbService)
        {
            _adbService = adbService ?? throw new ArgumentNullException(nameof(adbService));
        }

        public static string BuildShellCommand(string apkPath, int port)
        {
            if (string.IsNullOrWhiteSpace(apkPath))
                throw new ArgumentException("APK path must not be empty.", nameof(apkPath));

            return $"CLASSPATH={apkPath.Trim()} app_process / com.suryacast.companion.AdbAudioServer 127.0.0.1 {port}";
        }

        public async Task<bool> StartAsync(
            int adbAudioPort = ProtocolConstants.USB_AUDIO_PORT,
            IProgress<string>? status = null,
            CancellationToken cancellationToken = default)
        {
            await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_disposed)
                    return false;

                await StopLockedAsync().ConfigureAwait(false);
                Interlocked.Exchange(ref _stopRequested, 0);

                string adb = _adbService.FindAdbPath() ?? "adb";
                string? serial = await ResolveReadyDeviceSerialAsync(status).ConfigureAwait(false);
                if (string.IsNullOrEmpty(serial))
                    return false;

                string? apkPath = await EnsureCompanionApkPathAsync(serial, status).ConfigureAwait(false);
                if (string.IsNullOrEmpty(apkPath))
                    return false;

                var (started, needsUpgrade, errorDetail) =
                    await TryLaunchProcessLockedAsync(adb, serial, apkPath, adbAudioPort, cancellationToken)
                        .ConfigureAwait(false);

                if (!started && needsUpgrade)
                {
                    status?.Report("Updating companion APK for ADB audio...");
                    bool updated = await _adbService.DeployOrUpdateCompanionAsync(status, force: true).ConfigureAwait(false);
                    if (updated)
                    {
                        apkPath = await QueryPmPathAsync(serial).ConfigureAwait(false);
                        if (!string.IsNullOrEmpty(apkPath))
                        {
                            (started, _, errorDetail) =
                                await TryLaunchProcessLockedAsync(adb, serial, apkPath, adbAudioPort, cancellationToken)
                                    .ConfigureAwait(false);
                        }
                    }
                }

                if (!started)
                {
                    status?.Report(string.IsNullOrWhiteSpace(errorDetail)
                        ? "ADB audio failed to start on phone."
                        : $"ADB audio unavailable: {errorDetail}");
                    return false;
                }

                status?.Report("ADB silent-phone audio active (phone speaker muted).");
                return true;
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        public async Task StopAsync()
        {
            await _lifecycleLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await StopLockedAsync().ConfigureAwait(false);
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        private async Task<string?> ResolveReadyDeviceSerialAsync(IProgress<string>? status)
        {
            try
            {
                var (code, devicesOutput, _) = await _adbService.RunAdbCommandAsync("devices").ConfigureAwait(false);
                if (code != 0)
                {
                    status?.Report("ADB not found or failed to query devices.");
                    return null;
                }

                var devices = AdbParser.ParseDeviceList(devicesOutput);
                var readyDevice = devices.Find(d => d.IsReady);
                if (readyDevice != null)
                    return readyDevice.Serial;

                var unauthorized = devices.Find(d => string.Equals(d.State, "unauthorized", StringComparison.OrdinalIgnoreCase));
                if (unauthorized != null)
                {
                    status?.Report($"ADB Audio: Phone ({unauthorized.Serial}) unauthorized. Tap 'Allow USB debugging'.");
                    return null;
                }

                string? pnpDiag = AdbService.DiagnoseWindowsUsbState();
                status?.Report(!string.IsNullOrEmpty(pnpDiag)
                    ? pnpDiag
                    : "ADB Audio requires an authorized USB/ADB device.");
                return null;
            }
            catch (Exception ex)
            {
                status?.Report($"ADB Audio check failed: {ex.Message}");
                return null;
            }
        }

        private const string RemoteTempApkPath = "/data/local/tmp/suryacast-audio.apk";

        private async Task<string?> EnsureCompanionApkPathAsync(string serial, IProgress<string>? status)
        {
            // Pushing local APK to /data/local/tmp works like scrcpy-server even when OEMs restrict `adb install`
            string? localApkPath = _adbService.FindApkPath();
            if (!string.IsNullOrEmpty(localApkPath) && File.Exists(localApkPath))
            {
                status?.Report("Syncing ADB audio helper to phone...");
                var (pushCode, _, _) = await _adbService
                    .RunAdbCommandAsync($"-s {serial} push \"{localApkPath}\" {RemoteTempApkPath}")
                    .ConfigureAwait(false);
                if (pushCode == 0)
                {
                    return RemoteTempApkPath;
                }
            }

            string? apkPath = await QueryPmPathAsync(serial).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(apkPath))
                return apkPath;

            status?.Report("Companion app not on phone yet; installing via ADB...");
            await _adbService.DeployOrUpdateCompanionAsync(status, force: false).ConfigureAwait(false);
            apkPath = await QueryPmPathAsync(serial).ConfigureAwait(false);
            if (string.IsNullOrEmpty(apkPath))
            {
                status?.Report("ADB Audio: Companion app/APK could not be staged on the phone.");
            }
            return apkPath;
        }

        private async Task<string?> QueryPmPathAsync(string serial)
        {
            var (_, pmOut, _) = await _adbService
                .RunAdbCommandAsync($"-s {serial} shell pm path {AdbService.PACKAGE_NAME}")
                .ConfigureAwait(false);
            return AdbParser.ParsePmPath(pmOut);
        }

        private async Task<(bool Started, bool NeedsApkUpgrade, string ErrorDetail)> TryLaunchProcessLockedAsync(
            string adb,
            string serial,
            string apkPath,
            int adbAudioPort,
            CancellationToken cancellationToken)
        {
            await _adbService.RunAdbCommandAsync($"-s {serial} shell pkill -f com.suryacast.companion.AdbAudioServer").ConfigureAwait(false);
            await _adbService.RunAdbCommandAsync($"-s {serial} reverse tcp:{adbAudioPort} tcp:{adbAudioPort}").ConfigureAwait(false);

            string shellCmd = BuildShellCommand(apkPath, adbAudioPort);
            var psi = new ProcessStartInfo
            {
                FileName = adb,
                Arguments = $"-s {serial} shell \"{shellCmd}\"",
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            var process = new Process
            {
                StartInfo = psi,
                EnableRaisingEvents = true
            };

            var readyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            string? lastError = null;
            bool classMissing = false;

            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                if (e.Data.StartsWith("READY:", StringComparison.OrdinalIgnoreCase))
                {
                    readyTcs.TrySetResult(true);
                }
            };

            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                if (e.Data.Contains("ClassNotFoundException", StringComparison.OrdinalIgnoreCase))
                {
                    classMissing = true;
                }
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    lastError = e.Data.Trim();
                }
            };

            process.Exited += (_, _) =>
            {
                readyTcs.TrySetResult(false);
                if (Interlocked.CompareExchange(ref _stopRequested, 0, 0) == 0 && _process == process)
                {
                    string reason = !string.IsNullOrWhiteSpace(lastError)
                        ? lastError
                        : "ADB audio connection closed";
                    OnStopped?.Invoke(reason);
                }
            };

            Interlocked.Exchange(ref _stopRequested, 0);
            if (!process.Start())
            {
                process.Dispose();
                return (false, false, "Could not launch adb process.");
            }

            _process = process;
            _activeSerial = serial;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(3500));

            bool isReady = false;
            try
            {
                isReady = await readyTcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                isReady = !process.HasExited;
            }

            if (!isReady || process.HasExited)
            {
                await StopLockedAsync().ConfigureAwait(false);
                string detail = classMissing
                    ? "Phone companion APK needs update for ADB Audio."
                    : (lastError ?? "REMOTE_SUBMIX could not start on this device.");
                return (false, classMissing, detail);
            }

            return (true, false, string.Empty);
        }

        private async Task StopLockedAsync()
        {
            Interlocked.Exchange(ref _stopRequested, 1);

            var proc = _process;
            string? serial = _activeSerial;
            _process = null;
            _activeSerial = null;

            if (proc != null)
            {
                try { proc.StandardInput.Close(); } catch { }
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                        await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromMilliseconds(800)).ConfigureAwait(false);
                    }
                }
                catch { }
                try { proc.Dispose(); } catch { }
            }

            if (!string.IsNullOrEmpty(serial))
            {
                try
                {
                    await _adbService
                        .RunAdbCommandAsync($"-s {serial} shell pkill -f com.suryacast.companion.AdbAudioServer")
                        .ConfigureAwait(false);
                }
                catch { }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                StopAsync().GetAwaiter().GetResult();
            }
            catch { }
            _lifecycleLock.Dispose();
        }
    }
}
