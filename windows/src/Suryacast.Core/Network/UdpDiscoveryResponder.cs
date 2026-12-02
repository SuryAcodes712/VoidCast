using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Suryacast.Core.Protocol;

namespace Suryacast.Core.Network
{
    /// <summary>
    /// Listens for UDP broadcast discovery probes ("SURYACAST_DISCOVER") and replies
    /// with the PC host name, LAN IP, streaming ports, and active video preset configuration.
    /// </summary>
    public sealed class UdpDiscoveryResponder : IDisposable
    {
        public const string DISCOVERY_PROBE = "SURYACAST_DISCOVER";
        private const int SIO_UDP_CONNRESET = -1744830452;

        private readonly Func<ConfigInfo> _activeConfigProvider;
        private readonly int _videoPort;
        private readonly int _audioControlPort;
        private readonly int _configuredDiscoveryPort;
        private readonly object _lifecycleLock = new();

        private UdpClient? _udpClient;
        private CancellationTokenSource? _cts;
        private Task? _listenTask;

        public bool IsRunning { get; private set; }
        public int DiscoveryPort { get; private set; }

        public UdpDiscoveryResponder(
            Func<ConfigInfo> activeConfigProvider,
            int videoPort = ProtocolConstants.DEFAULT_PORT,
            int audioControlPort = ProtocolConstants.DEFAULT_AUDIO_CONTROL_PORT,
            int discoveryPort = ProtocolConstants.DEFAULT_DISCOVERY_PORT)
        {
            _activeConfigProvider = activeConfigProvider ?? throw new ArgumentNullException(nameof(activeConfigProvider));
            _videoPort = videoPort;
            _audioControlPort = audioControlPort;
            _configuredDiscoveryPort = discoveryPort;
            DiscoveryPort = discoveryPort;
        }

        public void Start()
        {
            lock (_lifecycleLock)
            {
                if (IsRunning)
                    return;

                var client = new UdpClient(AddressFamily.InterNetwork);
                client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                client.EnableBroadcast = true;

                if (OperatingSystem.IsWindows())
                {
                    try
                    {
                        client.Client.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
                    }
                    catch
                    {
                        // Ignore on platforms/sockets that disallow SIO_UDP_CONNRESET
                    }
                }

                client.Client.Bind(new IPEndPoint(IPAddress.Any, _configuredDiscoveryPort));
                DiscoveryPort = ((IPEndPoint)client.Client.LocalEndPoint!).Port;

                _udpClient = client;
                _cts = new CancellationTokenSource();
                IsRunning = true;
                _listenTask = Task.Run(() => ListenLoopAsync(client, _cts.Token));
            }
        }

        private async Task ListenLoopAsync(UdpClient client, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    UdpReceiveResult received = await client.ReceiveAsync(ct).ConfigureAwait(false);
                    string probe = Encoding.UTF8.GetString(received.Buffer).Trim('\0', '\r', '\n', ' ', '\t');

                    if (!string.Equals(probe, DISCOVERY_PROBE, StringComparison.Ordinal))
                        continue;

                    ConfigInfo config = _activeConfigProvider() ?? new ConfigInfo();
                    string hostIp = LanIpResolver.GetBestLanIpAddress();
                    string replyText = FormatReply(Environment.MachineName, hostIp, _videoPort, _audioControlPort, config);
                    byte[] replyBytes = Encoding.UTF8.GetBytes(replyText);

                    await client.SendAsync(replyBytes, replyBytes.Length, received.RemoteEndPoint).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    if (ct.IsCancellationRequested)
                        break;
                }
                catch
                {
                    if (ct.IsCancellationRequested)
                        break;
                }
            }
        }

        public static string FormatReply(
            string machineName,
            string hostIp,
            int videoPort,
            int audioControlPort,
            ConfigInfo config)
        {
            string safeName = SanitizeTokenValue(string.IsNullOrWhiteSpace(machineName) ? "Suryacast-PC" : machineName);
            string safeIp = SanitizeTokenValue(string.IsNullOrWhiteSpace(hostIp) ? "127.0.0.1" : hostIp);
            string codecName = config.Codec == ProtocolConstants.CODEC_HEVC ? "HEVC" : "H264";

            return $"SURYACAST_HOST={safeName};ip={safeIp};videoPort={videoPort};audioPort={audioControlPort};width={config.Width};height={config.Height};fps={config.Fps};codec={codecName};bitrateKbps={config.BitrateKbps}";
        }

        private static string SanitizeTokenValue(string value)
        {
            return value.Replace(';', '_').Replace('=', '_').Replace('\r', '_').Replace('\n', '_').Trim();
        }

        public void Stop()
        {
            lock (_lifecycleLock)
            {
                if (!IsRunning && _udpClient == null)
                    return;

                IsRunning = false;
                try { _cts?.Cancel(); } catch { }
                try { _udpClient?.Close(); } catch { }
                try { _udpClient?.Dispose(); } catch { }
                _udpClient = null;
                DiscoveryPort = _configuredDiscoveryPort;
            }
        }

        public void Dispose()
        {
            Stop();
            _cts?.Dispose();
            _cts = null;
        }
    }
}
