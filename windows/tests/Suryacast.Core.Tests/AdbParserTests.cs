using System;
using System.Collections.Generic;
using Suryacast.Core.Adb;
using Xunit;

namespace Suryacast.Core.Tests
{
    public class AdbParserTests
    {
        [Fact]
        public void ParseDevices_ShouldExtractConnectedSerials()
        {
            string output = "List of devices attached\r\n" +
                            "98234892348234\tdevice\r\n" +
                            "192.168.1.105:5555\tdevice\r\n" +
                            "emulator-5554\toffline\r\n";

            List<AdbDeviceInfo> devices = AdbParser.ParseDeviceList(output);

            Assert.Equal(3, devices.Count);
            Assert.Equal("98234892348234", devices[0].Serial);
            Assert.Equal("device", devices[0].State);
            Assert.True(devices[0].IsReady);

            Assert.Equal("192.168.1.105:5555", devices[1].Serial);
            Assert.True(devices[1].IsReady);

            Assert.Equal("emulator-5554", devices[2].Serial);
            Assert.False(devices[2].IsReady);
        }

        [Fact]
        public void IsPackageInstalled_ShouldDetectTargetPackage()
        {
            string pmListOutput = "package:com.android.chrome\r\n" +
                                  "package:com.suryacast.companion\r\n" +
                                  "package:com.google.android.youtube\r\n";

            bool installed = AdbParser.IsPackageInstalled(pmListOutput, "com.suryacast.companion");
            Assert.True(installed);

            bool missing = AdbParser.IsPackageInstalled(pmListOutput, "com.nonexistent.app");
            Assert.False(missing);
        }

        [Fact]
        public void ShouldInstall_ReturnsTrue_WhenNotInstalled()
        {
            bool needsInstall = AdbParser.ShouldInstall(
                isPackageInstalled: false,
                currentApkHash: "abc123hash",
                lastInstalledHash: "abc123hash"
            );

            Assert.True(needsInstall);
        }

        [Fact]
        public void ShouldInstall_ReturnsFalse_WhenInstalledAndApkUnchanged()
        {
            bool needsInstall = AdbParser.ShouldInstall(
                isPackageInstalled: true,
                currentApkHash: "abc123hash",
                lastInstalledHash: "abc123hash"
            );

            Assert.False(needsInstall);
        }

        [Fact]
        public void ShouldInstall_ReturnsTrue_WhenInstalledButApkChanged()
        {
            bool needsInstall = AdbParser.ShouldInstall(
                isPackageInstalled: true,
                currentApkHash: "NEW_HASH_XYZ",
                lastInstalledHash: "OLD_HASH_123"
            );

            Assert.True(needsInstall);
        }
    }
}
