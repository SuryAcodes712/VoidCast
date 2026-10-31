using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Suryacast.Core.Metrics;
using Suryacast.Core.Protocol;
using Suryacast.Core.Transport;
using Xunit;

namespace Suryacast.Core.Tests
{
    public class TransportAndMetricsTests
    {
        [Fact]
        public void StreamMetrics_CalculatesBitrateAndFps()
        {
            var metrics = new StreamMetrics();

            // Simulate 60 frames over 1 second, each frame 50,000 bytes (~24 Mbps)
            long basePts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            for (int i = 0; i < 60; i++)
            {
                metrics.RecordFrame(ProtocolConstants.TYPE_VIDEO_HEVC, 50000, basePts + (i * 16));
            }

            // Force recalculate window
            metrics.ComputeSnapshot();

            Assert.True(metrics.TotalFramesReceived >= 60);
            Assert.True(metrics.CurrentFps > 0);
            Assert.True(metrics.BitrateMbps > 0);
        }

        [Fact]
        public async Task TcpReceiverServer_AcceptsClientAndDispatchesFrames()
        {
            // Pick a free local port
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();

            var server = new TcpReceiverServer(IPAddress.Loopback, port);
            var frameReceivedSource = new TaskCompletionSource<(byte Type, byte[] Payload)>();

            server.OnFrameReceived += (header, payload) =>
            {
                if (header.Type == ProtocolConstants.TYPE_CONFIG_INFO)
                {
                    frameReceivedSource.TrySetResult((header.Type, payload));
                }
            };

            await server.StartAsync();

            // Connect client and send a Frame
            using (var client = new TcpClient())
            {
                await client.ConnectAsync(IPAddress.Loopback, port);
                using (var stream = client.GetStream())
                {
                    var config = new ConfigInfo(3840, 2160, 440, 0, ProtocolConstants.CODEC_HEVC, 120);
                    byte[] payload = ProtocolSerializer.SerializeConfigInfo(config);

                    var header = new FrameHeader
                    {
                        Magic = ProtocolConstants.MAGIC,
                        Type = ProtocolConstants.TYPE_CONFIG_INFO,
                        PayloadLength = payload.Length,
                        PtsTimestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                    };

                    byte[] headerBuf = new byte[ProtocolConstants.HEADER_SIZE];
                    ProtocolSerializer.WriteHeader(headerBuf, header);

                    await stream.WriteAsync(headerBuf, 0, headerBuf.Length);
                    await stream.WriteAsync(payload, 0, payload.Length);
                    await stream.FlushAsync();

                    var completed = await Task.WhenAny(frameReceivedSource.Task, Task.Delay(3000));
                    Assert.Same(frameReceivedSource.Task, completed);

                    var (type, receivedPayload) = await frameReceivedSource.Task;
                    Assert.Equal(ProtocolConstants.TYPE_CONFIG_INFO, type);
                    bool parsedOk = ProtocolSerializer.ParseConfigInfo(receivedPayload, out var parsedConfig);
                    Assert.True(parsedOk);
                    Assert.Equal(3840, parsedConfig.Width);
                    Assert.Equal(2160, parsedConfig.Height);
                }
            }

            server.Stop();
        }
    }
}
