using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace Suryacast.Core.Install
{
    /// <summary>
    /// Windows implementation of <see cref="IInstallEnvironment"/> using ShellLink COM
    /// and per-user HKCU Uninstall registry entries (no elevation required).
    /// </summary>
    public sealed class WindowsInstallEnvironment : IInstallEnvironment
    {
        public string DesktopDir => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        public string StartMenuProgramsDir => Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        public string LocalAppDataDir => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        public void StopRunningProcess(string processName)
        {
            foreach (Process proc in Process.GetProcessesByName(processName))
            {
                try
                {
                    using (proc)
                    {
                        if (proc.HasExited) continue;
                        try
                        {
                            if (proc.CloseMainWindow())
                                proc.WaitForExit(1500);
                        }
                        catch { }

                        if (!proc.HasExited)
                        {
                            proc.Kill(entireProcessTree: true);
                            proc.WaitForExit(2000);
                        }
                    }
                }
                catch { }
            }
            Thread.Sleep(250);
        }

        public void CreateShortcut(
            string shortcutPath,
            string targetPath,
            string workingDirectory,
            string iconLocation,
            string description)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                throw new PlatformNotSupportedException("Shortcuts are only supported on Windows.");

            string? dir = Path.GetDirectoryName(shortcutPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var link = (IShellLinkW)new ShellLinkCoClass();
            try
            {
                link.SetPath(targetPath);
                link.SetWorkingDirectory(workingDirectory);
                link.SetDescription(description);
                ParseIconLocation(iconLocation, out string iconPath, out int iconIndex);
                link.SetIconLocation(iconPath, iconIndex);
                link.SetShowCmd(1); // SW_SHOWNORMAL

                var persist = (IPersistFile)link;
                persist.Save(shortcutPath, fRemember: true);
            }
            finally
            {
                if (Marshal.IsComObject(link))
                    Marshal.ReleaseComObject(link);
            }
        }

        public void DeleteShortcutIfExists(string shortcutPath)
        {
            try
            {
                if (File.Exists(shortcutPath))
                    File.Delete(shortcutPath);
            }
            catch { }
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
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            using var key = Registry.CurrentUser.CreateSubKey(
                $@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{registryKeyName}");
            if (key == null) return;

            key.SetValue("DisplayName", displayName, RegistryValueKind.String);
            key.SetValue("DisplayVersion", version, RegistryValueKind.String);
            key.SetValue("Publisher", publisher, RegistryValueKind.String);
            key.SetValue("DisplayIcon", displayIcon, RegistryValueKind.String);
            key.SetValue("InstallLocation", installLocation, RegistryValueKind.String);
            key.SetValue("UninstallString", uninstallCommand, RegistryValueKind.String);
            key.SetValue("EstimatedSize", estimatedSizeKb, RegistryValueKind.DWord);
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }

        public void RemoveUninstallEntry(string registryKeyName)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            try
            {
                Registry.CurrentUser.DeleteSubKeyTree(
                    $@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{registryKeyName}",
                    throwOnMissingSubKey: false);
            }
            catch { }
        }

        private static void ParseIconLocation(string iconLocation, out string iconPath, out int iconIndex)
        {
            int comma = iconLocation.LastIndexOf(',');
            if (comma > 0 && int.TryParse(iconLocation[(comma + 1)..], out int parsedIndex))
            {
                iconPath = iconLocation[..comma];
                iconIndex = parsedIndex;
                return;
            }
            iconPath = iconLocation;
            iconIndex = 0;
        }

        [ComImport]
        [Guid("00021401-0000-0000-C000-000000000046")]
        private class ShellLinkCoClass
        {
        }

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("000214F9-0000-0000-C000-000000000046")]
        private interface IShellLinkW
        {
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, int fFlags);
            void GetIDList(out IntPtr ppidl);
            void SetIDList(IntPtr pidl);
            void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
            void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
            void GetHotkey(out short pwHotkey);
            void SetHotkey(short wHotkey);
            void GetShowCmd(out int piShowCmd);
            void SetShowCmd(int iShowCmd);
            void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, int dwReserved);
            void Resolve(IntPtr hwnd, int fFlags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
        }
    }
}
