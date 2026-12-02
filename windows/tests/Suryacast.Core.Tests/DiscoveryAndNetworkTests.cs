using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Suryacast.Core.Adb;
using Suryacast.Core.Network;
using Suryacast.Core.Protocol;
using Xunit;

namespace Suryacast.Core.Tests
{
    public class DiscoveryAndNetworkTests
    {
        [Fact]
        public void SelectBestLanIp_PrefersRealWifiOverVirtualBoxHostOnly()
        {
            var candidates = new[]
            {
                new NicCandidate("VirtualBox Host-Only Ethernet Adapter", NetworkInterfaceType.Ethernet, "192.168.56.1"),
                new NicCandidate("Wi-Fi", NetworkInterfaceType.Wireless80211, "192.168.1.42")
            };

            string selected = LanIpResolver.SelectBestLanIp(candidates);

            Assert.Equal("192.168.1.42", selected);
        }

        [Fact]
        public void SelectBestLanIp_FiltersHyperVAndVmwareAndWsl()
        {
            var candidates = new[]
            {
                new NicCandidate("vEthernet (WSL)", NetworkInterfaceType.Ethernet, "172.25.16.1"),
                new NicCandidate("VMware Network Adapter VMnet8", NetworkInterfaceType.Ethernet, "192.168.199.1"),
                new NicCandidate("vEthernet (Default Switch)", NetworkInterfaceType.Ethernet, "172.20.0.1"),
                new NicCandidate("Docker Desktop", NetworkInterfaceType.Ethernet, "10.0.75.1"),
                new NicCandidate("Tailscale", NetworkInterfaceType.Tunnel, "100.64.0.1"),
                new NicCandidate("Ethernet", NetworkInterfaceType.Ethernet, "192.168.0.105")
            };

            string selected = LanIpResolver.SelectBestLanIp(candidates);

            Assert.Equal("192.168.0.105", selected);
        }

        [Fact]
        public void SelectBestLanIp_FiltersByDescriptionAndFallsBackToLoopback()
        {
            var onlyVirtual = new[]
            {
                new NicCandidate("Ethernet 2", NetworkInterfaceType.Ethernet, "192.168.56.1", "VirtualBox Host-Only Ethernet Adapter"),
                new NicCandidate("Local Area Connection", NetworkInterfaceType.Tunnel, "10.8.0.2", "WireGuard Tunnel")
            };

            Assert.Equal("127.0.0.1", LanIpResolver.SelectBestLanIp(onlyVirtual));
            Assert.NotNull(LanIpResolver.GetLocalLanIpAddresses());
        }

        [Fact]
        public async Task UdpDiscoveryResponder_RepliesWithPortsAndPresetConfig()
        {
            var activeConfig = PresetCatalog.GetPreset(2, isUsbTransport: false); // 3840x2160 @ 60fps HEVC 35000 kbps
            using var responder = new UdpDiscoveryResponder(
                () => activeConfig,
                videoPort: ProtocolConstants.DEFAULT_PORT,
                audioControlPort: ProtocolConstants.DEFAULT_AUDIO_CONTROL_PORT,
                discoveryPort: 0);

            responder.Start();
            Assert.True(responder.IsRunning);
            Assert.True(responder.DiscoveryPort > 0);

            using var client = new UdpClient(AddressFamily.InterNetwork);
            byte[] probe = Encoding.UTF8.GetBytes("SURYACAST_DISCOVER");
            await client.SendAsync(probe, probe.Length, new IPEndPoint(IPAddress.Loopback, responder.DiscoveryPort));

            var receiveTask = client.ReceiveAsync();
            var completed = await Task.WhenAny(receiveTask, Task.Delay(3000));
            Assert.Same(receiveTask, completed);

            UdpReceiveResult result = await receiveTask;
            string reply = Encoding.UTF8.GetString(result.Buffer);

            Assert.Contains("SURYACAST_HOST", reply);
            Assert.Contains("videoPort=8888", reply);
            Assert.Contains("audioPort=8886", reply);
            Assert.Contains("width=3840", reply);
            Assert.Contains("height=2160", reply);
            Assert.Contains("fps=60", reply);
            Assert.Contains("codec=HEVC", reply);
            Assert.Contains("bitrateKbps=35000", reply);

            responder.Stop();
            Assert.False(responder.IsRunning);
        }

        [Fact]
        public async Task UdpDiscoveryResponder_IgnoresInvalidProbePackets()
        {
            var activeConfig = PresetCatalog.GetPreset(0, isUsbTransport: false);
            using var responder = new UdpDiscoveryResponder(() => activeConfig, discoveryPort: 0);
            responder.Start();

            using var client = new UdpClient(AddressFamily.InterNetwork);
            byte[] noise = Encoding.UTF8.GetBytes("NOT_A_SURYACAST_PROBE");
            await client.SendAsync(noise, noise.Length, new IPEndPoint(IPAddress.Loopback, responder.DiscoveryPort));

            using var cts = new System.Threading.CancellationTokenSource(250);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await client.ReceiveAsync(cts.Token));

            byte[] probe = Encoding.UTF8.GetBytes("SURYACAST_DISCOVER");
            await client.SendAsync(probe, probe.Length, new IPEndPoint(IPAddress.Loopback, responder.DiscoveryPort));

            var receiveTask = client.ReceiveAsync();
            var completed = await Task.WhenAny(receiveTask, Task.Delay(3000));
            Assert.Same(receiveTask, completed);

            string reply = Encoding.UTF8.GetString((await receiveTask).Buffer);
            Assert.Contains("SURYACAST_HOST", reply);
            Assert.Contains("width=1920", reply);
            Assert.Contains("bitrateKbps=16000", reply);
        }

        [Fact]
        public void ApkHttpServer_BuildQrPngBytes_ReturnsValidPngAndDiffersPerUrl()
        {
            byte[] png1 = ApkHttpServer.BuildQrPngBytes("http://192.168.1.42:8889/");
            byte[] png2 = ApkHttpServer.BuildQrPngBytes("suryacast://connect?host=192.168.1.42&port=8888&audioPort=8886");

            Assert.NotNull(png1);
            Assert.NotNull(png2);
            Assert.True(png1.Length > 64);
            Assert.True(png2.Length > 64);

            // PNG 8-byte signature: 89 50 4E 47 0D 0A 1A 0A
            Assert.Equal(0x89, png1[0]);
            Assert.Equal(0x50, png1[1]);
            Assert.Equal(0x4E, png1[2]);
            Assert.Equal(0x47, png1[3]);
            Assert.Equal(0x0D, png1[4]);
            Assert.Equal(0x0A, png1[5]);
            Assert.Equal(0x1A, png1[6]);
            Assert.Equal(0x0A, png1[7]);

            // First chunk must be IHDR and image must be square
            Assert.Equal("IHDR", Encoding.ASCII.GetString(png1, 12, 4));
            int width = (png1[16] << 24) | (png1[17] << 16) | (png1[18] << 8) | png1[19];
            int height = (png1[20] << 24) | (png1[21] << 16) | (png1[22] << 8) | png1[23];
            Assert.True(width > 0);
            Assert.Equal(width, height);

            // Distinct payloads produce distinct QR PNGs
            Assert.NotEqual(png1, png2);

            // Long payload exercises Version >= 7 (alignment patterns + version info + multi-block RS interleaving)
            string longUrl = "suryacast://connect?host=192.168.100.200&port=8888&audioPort=8886&preset=4k120&codec=hevc&token=abcdef0123456789abcdef0123456789abcdef0123456789";
            byte[] pngLong = ApkHttpServer.BuildQrPngBytes(longUrl);
            Assert.Equal("IHDR", Encoding.ASCII.GetString(pngLong, 12, 4));
            int longWidth = (pngLong[16] << 24) | (pngLong[17] << 16) | (pngLong[18] << 8) | pngLong[19];
            Assert.True(longWidth > width);
        }

        [Fact]
        public async Task ApkHttpServer_LandingPageIncludesConnectDeepLink()
        {
            using var server = new ApkHttpServer(port: 0);
            server.Start();
            Assert.True(server.IsRunning);
            Assert.True(server.Port > 0);

            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, server.Port);
            using var stream = client.GetStream();

            byte[] req = Encoding.UTF8.GetBytes("GET / HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(req, 0, req.Length);

            using var reader = new System.IO.StreamReader(stream, Encoding.UTF8);
            string response = await reader.ReadToEndAsync();

            Assert.Contains("200 OK", response);
            Assert.Contains("suryacast://connect?host=", response);
            Assert.Contains("port=8888", response);
            Assert.Contains("audioPort=8886", response);
        }

        private sealed class FakeAdbService : AdbService
        {
            private readonly string _devicesOutput;

            public FakeAdbService(string devicesOutput)
            {
                _devicesOutput = devicesOutput;
            }

            public override string? FindAdbPath() => "adb";

            public override Task<(int ExitCode, string Output, string Error)> RunAdbCommandAsync(string arguments)
            {
                if (arguments == "devices")
                {
                    return Task.FromResult((0, _devicesOutput, string.Empty));
                }

                return Task.FromResult((0, string.Empty, string.Empty));
            }
        }

        [Fact]
        public async Task AdbService_CheckAndConfigureIfUsbDebuggingPresent_IsQuietWhenNoAuthorizedDevice()
        {
            var reported = new List<string>();
            var progress = new SyncProgress(reported.Add);

            var unauthorizedService = new FakeAdbService("List of devices attached\r\n98234892348234\tunauthorized\r\n");
            bool resultUnauthorized = await unauthorizedService.CheckAndConfigureIfUsbDebuggingPresentAsync(progress);
            Assert.False(resultUnauthorized);
            Assert.Empty(reported);

            var emptyService = new FakeAdbService("List of devices attached\r\n\r\n");
            bool resultEmpty = await emptyService.CheckAndConfigureIfUsbDebuggingPresentAsync(progress);
            Assert.False(resultEmpty);
            Assert.Empty(reported);
        }

        private sealed class SyncProgress : IProgress<string>
        {
            private readonly Action<string> _handler;
            public SyncProgress(Action<string> handler) => _handler = handler;
            public void Report(string value) => _handler(value);
        }
    }
}
