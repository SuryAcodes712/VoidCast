using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using Xunit;

namespace Suryacast.Core.Tests
{
    public class VoidCastInstallerTests
    {
        private sealed class FakeInstallEnvironment : Suryacast.Core.Install.IInstallEnvironment
        {
            public string DesktopDir { get; }
            public string StartMenuProgramsDir { get; }
            public string LocalAppDataDir { get; }
            public List<(string LinkPath, string TargetPath, string WorkingDir, string IconLocation, string Description)> CreatedShortcuts { get; } = new();
            public List<string> DeletedShortcuts { get; } = new();
            public List<string> StoppedProcesses { get; } = new();
            public string? RegisteredKeyName { get; private set; }
            public string? RegisteredDisplayName { get; private set; }
            public string? RegisteredVersion { get; private set; }
            public string? RegisteredUninstallCommand { get; private set; }
            public string? RegisteredInstallLocation { get; private set; }
            public int RegisteredEstimatedSizeKb { get; private set; }
            public bool UninstallKeyRemoved { get; private set; }

            public FakeInstallEnvironment(string root)
            {
                DesktopDir = Path.Combine(root, "Desktop");
                StartMenuProgramsDir = Path.Combine(root, "StartMenuPrograms");
                LocalAppDataDir = Path.Combine(root, "LocalAppData");
            }

            public void StopRunningProcess(string processName) => StoppedProcesses.Add(processName);

            public void CreateShortcut(string shortcutPath, string targetPath, string workingDirectory, string iconLocation, string description)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(shortcutPath)!);
                File.WriteAllText(shortcutPath, targetPath);
                CreatedShortcuts.Add((shortcutPath, targetPath, workingDirectory, iconLocation, description));
            }

            public void DeleteShortcutIfExists(string shortcutPath)
            {
                if (File.Exists(shortcutPath))
                {
                    File.Delete(shortcutPath);
                    DeletedShortcuts.Add(shortcutPath);
                }
            }

            public void RegisterUninstallEntry(
                string registryKeyName,
                string displayName,
                string version,
                string publisher,
                string displayIcon,
                string installLocation,
                string uninstallCommand,
                int estimatedSizeKb)
            {
                RegisteredKeyName = registryKeyName;
                RegisteredDisplayName = displayName;
                RegisteredVersion = version;
                RegisteredInstallLocation = installLocation;
                RegisteredUninstallCommand = uninstallCommand;
                RegisteredEstimatedSizeKb = estimatedSizeKb;
            }

            public void RemoveUninstallEntry(string registryKeyName)
            {
                if (RegisteredKeyName == registryKeyName)
                    UninstallKeyRemoved = true;
            }
        }

        private static MemoryStream BuildTestPayloadZip(params (string EntryName, string Content)[] entries)
        {
            var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var (name, content) in entries)
                {
                    var entry = zip.CreateEntry(name);
                    using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
                    writer.Write(content);
                }
            }
            ms.Position = 0;
            return ms;
        }

        [Fact]
        public void Install_ExtractsPayloadCreatesShortcutsRegistersUninstallAndCopiesUninstaller()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), $"vc_inst_{Guid.NewGuid():N}");
            try
            {
                var env = new FakeInstallEnvironment(tempRoot);
                var installer = new Suryacast.Core.Install.VoidCastInstaller(env);

                string fakeSetupExe = Path.Combine(tempRoot, "VoidCast-Setup-v1.0.1.exe");
                Directory.CreateDirectory(tempRoot);
                File.WriteAllText(fakeSetupExe, "SETUP_BINARY");

                string installDir = Path.Combine(env.LocalAppDataDir, "Programs", "VoidCast");
                using var payload = BuildTestPayloadZip(
                    ("Suryacast.exe", "EXE_BYTES"),
                    ("app-debug.apk", "APK_BYTES"),
                    ("sub/helper.txt", "SUB_BYTES"));

                var options = new Suryacast.Core.Install.InstallOptions(
                    InstallDirectory: installDir,
                    Version: "1.0.1",
                    CurrentSetupExecutablePath: fakeSetupExe);

                installer.Install(payload, options);

                Assert.Contains("Suryacast", env.StoppedProcesses);
                Assert.True(File.Exists(Path.Combine(installDir, "Suryacast.exe")));
                Assert.True(File.Exists(Path.Combine(installDir, "app-debug.apk")));
                Assert.True(File.Exists(Path.Combine(installDir, "sub", "helper.txt")));
                Assert.True(File.Exists(Path.Combine(installDir, "VoidCast-Uninstall.exe")));

                Assert.Equal(2, env.CreatedShortcuts.Count);
                string expectedExe = Path.Combine(installDir, "Suryacast.exe");
                Assert.Contains(env.CreatedShortcuts, s => s.LinkPath == Path.Combine(env.DesktopDir, "Suryacast 4K.lnk") && s.TargetPath == expectedExe && s.WorkingDir == installDir);
                Assert.Contains(env.CreatedShortcuts, s => s.LinkPath == Path.Combine(env.StartMenuProgramsDir, "Suryacast 4K.lnk") && s.TargetPath == expectedExe);

                Assert.Equal("VoidCast", env.RegisteredKeyName);
                Assert.Equal("VoidCast (Suryacast 4K)", env.RegisteredDisplayName);
                Assert.Equal("1.0.1", env.RegisteredVersion);
                Assert.Equal(installDir, env.RegisteredInstallLocation);
                Assert.Contains("VoidCast-Uninstall.exe", env.RegisteredUninstallCommand);
                Assert.Contains("--uninstall", env.RegisteredUninstallCommand);
                Assert.True(env.RegisteredEstimatedSizeKb >= 1);
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
        }

        [Fact]
        public void Install_RejectsZipSlipPathTraversal()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), $"vc_zipslip_{Guid.NewGuid():N}");
            try
            {
                var env = new FakeInstallEnvironment(tempRoot);
                var installer = new Suryacast.Core.Install.VoidCastInstaller(env);
                string installDir = Path.Combine(tempRoot, "install");
                using var maliciousPayload = BuildTestPayloadZip(("../outside.txt", "EVIL"));

                var options = new Suryacast.Core.Install.InstallOptions(installDir, "1.0.1", null);
                Assert.Throws<InvalidDataException>(() => installer.Install(maliciousPayload, options));
                Assert.False(File.Exists(Path.Combine(tempRoot, "outside.txt")));
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
        }

        [Fact]
        public void Uninstall_StopsAppDeletesShortcutsRemovesRegistrationAndCleansFiles()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), $"vc_uninst_{Guid.NewGuid():N}");
            try
            {
                var env = new FakeInstallEnvironment(tempRoot);
                var installer = new Suryacast.Core.Install.VoidCastInstaller(env);
                string installDir = Path.Combine(env.LocalAppDataDir, "Programs", "VoidCast");

                using var payload = BuildTestPayloadZip(("Suryacast.exe", "EXE_BYTES"));
                installer.Install(payload, new Suryacast.Core.Install.InstallOptions(installDir, "1.0.1", null));

                string runningExe = Path.Combine(installDir, "VoidCast-Uninstall.exe");
                File.WriteAllText(runningExe, "LOCKED_SELF");

                installer.Uninstall(installDir, currentExecutablePath: runningExe);

                Assert.True(env.UninstallKeyRemoved);
                Assert.False(File.Exists(Path.Combine(env.DesktopDir, "Suryacast 4K.lnk")));
                Assert.False(File.Exists(Path.Combine(env.StartMenuProgramsDir, "Suryacast 4K.lnk")));
                Assert.False(File.Exists(Path.Combine(installDir, "Suryacast.exe")));
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
        }

        [Fact]
        public void WindowsInstallEnvironment_CreatesRealShellShortcutFile()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), $"vc_lnk_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempRoot);
                string target = Path.Combine(tempRoot, "Suryacast.exe");
                File.WriteAllText(target, "DUMMY");
                string lnkPath = Path.Combine(tempRoot, "Suryacast 4K.lnk");

                var winEnv = new Suryacast.Core.Install.WindowsInstallEnvironment();
                winEnv.CreateShortcut(lnkPath, target, tempRoot, $"{target},0", "VoidCast Test");

                Assert.True(File.Exists(lnkPath));
                byte[] header = File.ReadAllBytes(lnkPath);
                // Windows Shell Link binary starts with HeaderSize = 0x0000004C ('L', 0, 0, 0)
                Assert.True(header.Length > 76);
                Assert.Equal(0x4C, header[0]);
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
        }
    }
}
