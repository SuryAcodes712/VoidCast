using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using Suryacast.Core.Install;

namespace Suryacast.Installer
{
    public sealed record InstallerCliOptions(
        bool Uninstall,
        bool Silent,
        bool NoLaunch,
        string? InstallDir);

    public partial class App : Application
    {
        public const string PayloadResourceName = "VoidCast.Payload.zip";

        public static InstallerCliOptions ParseArgs(string[] args)
        {
            bool uninstall = false;
            bool silent = false;
            bool noLaunch = false;
            string? installDir = null;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (string.Equals(a, "--uninstall", StringComparison.OrdinalIgnoreCase))
                    uninstall = true;
                else if (string.Equals(a, "--silent", StringComparison.OrdinalIgnoreCase))
                    silent = true;
                else if (string.Equals(a, "--no-launch", StringComparison.OrdinalIgnoreCase))
                    noLaunch = true;
                else if (a.StartsWith("--install-dir=", StringComparison.OrdinalIgnoreCase))
                    installDir = a["--install-dir=".Length..].Trim('"');
                else if (string.Equals(a, "--install-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    installDir = args[++i].Trim('"');
            }

            return new InstallerCliOptions(uninstall, silent, noLaunch, installDir);
        }

        public static string GetAppVersionString()
        {
            var ver = typeof(App).Assembly.GetName().Version;
            return ver == null ? "1.0.1" : $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}";
        }

        public static void RunInstall(VoidCastInstaller installer, InstallerCliOptions opts, IProgress<string>? progress = null)
        {
            using Stream? payloadStream = typeof(App).Assembly.GetManifestResourceStream(PayloadResourceName);
            if (payloadStream == null)
                throw new InvalidOperationException("Embedded VoidCast payload was not found inside this setup executable.");

            string targetDir = string.IsNullOrWhiteSpace(opts.InstallDir)
                ? installer.GetDefaultInstallDirectory()
                : Path.GetFullPath(opts.InstallDir);

            var options = new InstallOptions(
                InstallDirectory: targetDir,
                Version: GetAppVersionString(),
                CurrentSetupExecutablePath: Environment.ProcessPath);

            installer.Install(payloadStream, options, progress);

            if (!opts.NoLaunch)
            {
                string exePath = Path.Combine(targetDir, VoidCastInstaller.AppExecutableName);
                if (File.Exists(exePath))
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = exePath,
                        WorkingDirectory = targetDir,
                        UseShellExecute = true
                    });
                }
            }
        }

        public static void RunUninstall(VoidCastInstaller installer, InstallerCliOptions opts, IProgress<string>? progress = null)
        {
            string targetDir = string.IsNullOrWhiteSpace(opts.InstallDir)
                ? installer.GetDefaultInstallDirectory()
                : Path.GetFullPath(opts.InstallDir);

            string? selfExe = Environment.ProcessPath;
            installer.Uninstall(targetDir, selfExe, progress);

            if (!string.IsNullOrWhiteSpace(selfExe) &&
                selfExe.StartsWith(targetDir, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(selfExe))
            {
                ScheduleSelfFolderCleanup(targetDir);
            }
        }

        private static void ScheduleSelfFolderCleanup(string folderPath)
        {
            try
            {
                string escaped = folderPath.Replace("\"", "\\\"");
                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c ping 127.0.0.1 -n 3 >nul & rmdir /s /q \"{escaped}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
            }
            catch { }
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            InstallerCliOptions opts = ParseArgs(e.Args);

            if (opts.Silent)
            {
                try
                {
                    var installer = new VoidCastInstaller(new WindowsInstallEnvironment());
                    if (opts.Uninstall)
                        RunUninstall(installer, opts);
                    else
                        RunInstall(installer, opts);
                    Shutdown(0);
                }
                catch
                {
                    Shutdown(1);
                }
                return;
            }

            if (opts.Uninstall)
            {
                MessageBoxResult confirm = MessageBox.Show(
                    "Uninstall VoidCast (Suryacast 4K) and remove Desktop/Start Menu shortcuts?",
                    "Uninstall VoidCast",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (confirm != MessageBoxResult.Yes)
                {
                    Shutdown(0);
                    return;
                }
            }

            var window = new InstallerWindow(opts);
            MainWindow = window;
            window.Show();
        }
    }
}
