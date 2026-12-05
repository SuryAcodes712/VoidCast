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

        [Fact]
        public void SingleInstanceCoordinator_SecondInstanceFailsLockAndSignalsPrimary()
        {
            string key = $"SuryacastTest_{Guid.NewGuid():N}";
            using var primary = new Suryacast.Core.App.SingleInstanceCoordinator(key);
            Assert.True(primary.IsPrimaryInstance);

            using var activated = new System.Threading.ManualResetEventSlim(false);
            primary.StartActivationListener(() => activated.Set());

            // Dedicated OS thread guarantees non-reentrant lock acquisition attempt.
            bool secondaryIsPrimary = true;
            bool signaled = false;
            var secondaryThread = new System.Threading.Thread(() =>
            {
                using var secondary = new Suryacast.Core.App.SingleInstanceCoordinator(key);
                secondaryIsPrimary = secondary.IsPrimaryInstance;
                signaled = secondary.SignalExistingInstance(2000);
            });
            secondaryThread.Start();
            secondaryThread.Join();

            Assert.False(secondaryIsPrimary);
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
        public void SingleInstanceCoordinator_RecoversAbandonedMutexCleanly()
        {
            string key = $"SuryacastTest_{Guid.NewGuid():N}";
            string mutexName = $@"Local\{key}_Mutex";
            System.Threading.Mutex? leaked = null;

            // Dedicated OS thread terminates without releasing Mutex -> Windows marks it abandoned.
            var ownerThread = new System.Threading.Thread(() =>
            {
                leaked = new System.Threading.Mutex(true, mutexName, out bool created);
                Assert.True(created);
            });
            ownerThread.Start();
            ownerThread.Join();

            using var recovered = new Suryacast.Core.App.SingleInstanceCoordinator(key);
            Assert.True(recovered.IsPrimaryInstance);
            GC.KeepAlive(leaked);
            leaked?.Dispose();
        }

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

        [Fact]
        public void QrInstallWindow_UsesAutoHeightToAvoidClippingQrCode()
        {
            string root = FindRepoRoot();
            string qrXaml = File.ReadAllText(Path.Combine(root, "windows", "src", "Suryacast.App", "QrInstallWindow.xaml"));
            Assert.Contains("SizeToContent=\"Height\"", qrXaml);
            Assert.DoesNotContain("Height=\"560\"", qrXaml);
        }

        [Fact]
        public void SingleInstanceCoordinator_ScopesPipePerSessionAndSurvivesPipeContentionCleanly()
        {
            string key = $"SuryacastTest_{Guid.NewGuid():N}";
            using var coordinator = new Suryacast.Core.App.SingleInstanceCoordinator(key);
            int sessionId = System.Diagnostics.Process.GetCurrentProcess().SessionId;
            Assert.Contains($"_S{sessionId}_", coordinator.PipeName);

            using var occupyingServer = new System.IO.Pipes.NamedPipeServerStream(
                coordinator.PipeName,
                System.IO.Pipes.PipeDirection.In,
                1,
                System.IO.Pipes.PipeTransmissionMode.Byte,
                System.IO.Pipes.PipeOptions.Asynchronous);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            coordinator.StartActivationListener(() => { });
            System.Threading.Thread.Sleep(120);
            coordinator.Dispose();
            sw.Stop();

            Assert.True(sw.ElapsedMilliseconds < 2000, "Disposing under pipe contention should return promptly without deadlock.");
        }

        [Fact]
        public void MainWindow_DeployPhoneAwaitsEnsureServerStartedWithoutReadingStatusText()
        {
            string root = FindRepoRoot();
            string cs = File.ReadAllText(Path.Combine(root, "windows", "src", "Suryacast.App", "MainWindow.xaml.cs"));
            Assert.Contains("EnsureServerStartedAsync()", cs);

            int startIdx = cs.IndexOf("BtnDeployPhone_Click", StringComparison.Ordinal);
            int endIdx = cs.IndexOf("private async void BtnToggleServer_Click", startIdx, StringComparison.Ordinal);
            string deployMethod = cs.Substring(startIdx, endIdx - startIdx);

            Assert.Contains("await EnsureServerStartedAsync()", deployMethod);
            Assert.DoesNotContain("BtnToggleServer_Click(", deployMethod);
            Assert.DoesNotContain("string adbHint = TxtStatus.Text", deployMethod);
        }
    }
}
