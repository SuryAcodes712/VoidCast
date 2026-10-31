using System;
using System.Collections.Generic;

namespace Suryacast.Core.Adb
{
    public static class AdbParser
    {
        public static List<AdbDeviceInfo> ParseDeviceList(string output)
        {
            var list = new List<AdbDeviceInfo>();
            if (string.IsNullOrWhiteSpace(output)) return list;

            string[] lines = output.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string line in lines)
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase)) continue;
                if (trimmed.StartsWith("*", StringComparison.Ordinal)) continue; // Daemon logs

                string[] tokens = trimmed.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length >= 2)
                {
                    list.Add(new AdbDeviceInfo(tokens[0], tokens[1]));
                }
            }

            return list;
        }

        public static bool IsPackageInstalled(string pmListOutput, string packageName)
        {
            if (string.IsNullOrWhiteSpace(pmListOutput) || string.IsNullOrWhiteSpace(packageName)) return false;

            string target = $"package:{packageName.Trim()}";
            string[] lines = pmListOutput.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string line in lines)
            {
                if (string.Equals(line.Trim(), target, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        public static bool ShouldInstall(bool isPackageInstalled, string? currentApkHash, string? lastInstalledHash)
        {
            if (!isPackageInstalled) return true;
            if (string.IsNullOrWhiteSpace(currentApkHash)) return false;
            return !string.Equals(currentApkHash, lastInstalledHash, StringComparison.OrdinalIgnoreCase);
        }
    }
}
