using System;
using System.IO;
using System.IO.Compression;

namespace Suryacast.Core.Install
{
    public interface IInstallEnvironment
    {
        string DesktopDir { get; }
        string StartMenuProgramsDir { get; }
        string LocalAppDataDir { get; }

        void StopRunningProcess(string processName);

        void CreateShortcut(
            string shortcutPath,
            string targetPath,
            string workingDirectory,
            string iconLocation,
            string description);

        void DeleteShortcutIfExists(string shortcutPath);

        void RegisterUninstallEntry(
            string registryKeyName,
            string displayName,
            string version,
            string publisher,
            string displayIcon,
            string installLocation,
            string uninstallCommand,
            int estimatedSizeKb);

        void RemoveUninstallEntry(string registryKeyName);
    }

    public sealed record InstallOptions(
        string InstallDirectory,
        string Version,
        string? CurrentSetupExecutablePath);

    /// <summary>
    /// Handles installation, Desktop/Start Menu shortcut creation, Windows Uninstall
    /// registration, and clean removal for VoidCast (Suryacast 4K).
    /// </summary>
    public sealed class VoidCastInstaller
    {
        public const string RegistryKeyName = "VoidCast";
        public const string DisplayName = "VoidCast (Suryacast 4K)";
        public const string Publisher = "SuryAcodes712";
        public const string ShortcutFileName = "Suryacast 4K.lnk";
        public const string AppProcessName = "Suryacast";
        public const string AppExecutableName = "Suryacast.exe";
        public const string UninstallerExecutableName = "VoidCast-Uninstall.exe";

        private readonly IInstallEnvironment _env;

        public VoidCastInstaller(IInstallEnvironment env)
        {
            _env = env ?? throw new ArgumentNullException(nameof(env));
        }

        public string GetDefaultInstallDirectory()
            => Path.Combine(_env.LocalAppDataDir, "Programs", "VoidCast");

        public void Install(Stream payloadZipStream, InstallOptions options, IProgress<string>? progress = null)
        {
            if (payloadZipStream == null) throw new ArgumentNullException(nameof(payloadZipStream));
            if (options == null) throw new ArgumentNullException(nameof(options));

            string installDir = Path.GetFullPath(options.InstallDirectory);
            string installRootWithSep = installDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;

            progress?.Report("Closing running VoidCast instances...");
            _env.StopRunningProcess(AppProcessName);

            Directory.CreateDirectory(installDir);

            progress?.Report("Extracting application files...");
            long totalBytes = 0;
            using (var archive = new ZipArchive(payloadZipStream, ZipArchiveMode.Read, leaveOpen: true))
            {
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.FullName))
                        continue;

                    string relativePath = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                    string destinationPath = Path.GetFullPath(Path.Combine(installDir, relativePath));

                    if (!destinationPath.StartsWith(installRootWithSep, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"Archive entry '{entry.FullName}' resolves outside install directory.");

                    if (entry.FullName.EndsWith("/", StringComparison.Ordinal) ||
                        entry.FullName.EndsWith("\\", StringComparison.Ordinal))
                    {
                        Directory.CreateDirectory(destinationPath);
                        continue;
                    }

                    string? parentDir = Path.GetDirectoryName(destinationPath);
                    if (!string.IsNullOrEmpty(parentDir))
                        Directory.CreateDirectory(parentDir);

                    entry.ExtractToFile(destinationPath, overwrite: true);
                    totalBytes += entry.Length;
                }
            }

            string uninstallerPath = Path.Combine(installDir, UninstallerExecutableName);
            if (!string.IsNullOrWhiteSpace(options.CurrentSetupExecutablePath) &&
                File.Exists(options.CurrentSetupExecutablePath))
            {
                string srcFull = Path.GetFullPath(options.CurrentSetupExecutablePath);
                if (!string.Equals(srcFull, uninstallerPath, StringComparison.OrdinalIgnoreCase))
                {
                    File.Copy(srcFull, uninstallerPath, overwrite: true);
                    totalBytes += new FileInfo(uninstallerPath).Length;
                }
            }

            string targetExe = Path.Combine(installDir, AppExecutableName);
            string iconLoc = $"{targetExe},0";
            const string desc = "Suryacast 4K - Low-Latency Screen Mirroring & OBS Capture";

            progress?.Report("Creating Desktop and Start Menu shortcuts...");
            _env.CreateShortcut(Path.Combine(_env.DesktopDir, ShortcutFileName), targetExe, installDir, iconLoc, desc);
            _env.CreateShortcut(Path.Combine(_env.StartMenuProgramsDir, ShortcutFileName), targetExe, installDir, iconLoc, desc);

            progress?.Report("Registering Windows uninstaller...");
            int estimatedKb = (int)Math.Max(1, totalBytes / 1024);
            _env.RegisterUninstallEntry(
                registryKeyName: RegistryKeyName,
                displayName: DisplayName,
                version: options.Version,
                publisher: Publisher,
                displayIcon: iconLoc,
                installLocation: installDir,
                uninstallCommand: $"\"{uninstallerPath}\" --uninstall",
                estimatedSizeKb: estimatedKb);

            progress?.Report("Installation complete.");
        }

        public void Uninstall(string installDirectory, string? currentExecutablePath = null, IProgress<string>? progress = null)
        {
            string installDir = Path.GetFullPath(installDirectory);
            string? selfExe = string.IsNullOrWhiteSpace(currentExecutablePath)
                ? null
                : Path.GetFullPath(currentExecutablePath);

            progress?.Report("Stopping VoidCast...");
            _env.StopRunningProcess(AppProcessName);

            progress?.Report("Removing shortcuts...");
            _env.DeleteShortcutIfExists(Path.Combine(_env.DesktopDir, ShortcutFileName));
            _env.DeleteShortcutIfExists(Path.Combine(_env.StartMenuProgramsDir, ShortcutFileName));

            progress?.Report("Removing uninstall entry...");
            _env.RemoveUninstallEntry(RegistryKeyName);

            progress?.Report("Deleting application files...");
            if (Directory.Exists(installDir))
            {
                foreach (string file in Directory.GetFiles(installDir, "*", SearchOption.AllDirectories))
                {
                    if (selfExe != null && string.Equals(Path.GetFullPath(file), selfExe, StringComparison.OrdinalIgnoreCase))
                        continue;

                    try
                    {
                        File.SetAttributes(file, FileAttributes.Normal);
                        File.Delete(file);
                    }
                    catch { }
                }

                foreach (string dir in Directory.GetDirectories(installDir, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        if (Directory.GetFileSystemEntries(dir).Length == 0)
                            Directory.Delete(dir, recursive: false);
                    }
                    catch { }
                }

                try
                {
                    if (Directory.GetFileSystemEntries(installDir).Length == 0)
                        Directory.Delete(installDir, recursive: false);
                }
                catch { }
            }

            progress?.Report("Uninstalled.");
        }
    }
}
