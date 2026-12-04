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

        [Fact]
        public async Task TcpReceiverServer_AcceptsSeparateAudioControlConnectionAndSendsControl()
        {
            var vListener = new TcpListener(IPAddress.Loopback, 0);
            var aListener = new TcpListener(IPAddress.Loopback, 0);
            vListener.Start();
            aListener.Start();
            int videoPort = ((IPEndPoint)vListener.LocalEndpoint).Port;
            int audioControlPort = ((IPEndPoint)aListener.LocalEndpoint).Port;
            vListener.Stop();
            aListener.Stop();

            var server = new TcpReceiverServer(IPAddress.Loopback, videoPort, audioControlPort);
            Assert.Equal(audioControlPort, server.AudioControlPort);

            var videoConnectedSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var videoDisconnected = false;
            var audioFrameReceivedSource = new TaskCompletionSource<(FrameHeader Header, byte[] Payload)>(TaskCreationOptions.RunContinuationsAsynchronously);

            server.OnClientConnected += _ => videoConnectedSource.TrySetResult(true);
            server.OnClientDisconnected += () => videoDisconnected = true;
            server.OnFrameReceived += (header, payload) =>
            {
                if (header.Type == ProtocolConstants.TYPE_AUDIO_AAC)
                {
                    audioFrameReceivedSource.TrySetResult((header, payload));
                }
            };

            await server.StartAsync();

            try
            {
                using var videoClient = new TcpClient();
                await videoClient.ConnectAsync(IPAddress.Loopback, videoPort);
                var connectedTask = await Task.WhenAny(videoConnectedSource.Task, Task.Delay(3000));
                Assert.Same(videoConnectedSource.Task, connectedTask);
                Assert.True(server.IsClientConnected);

                using (var audioClient = new TcpClient())
                {
                    await audioClient.ConnectAsync(IPAddress.Loopback, audioControlPort);
                    var deadline = DateTime.UtcNow.AddSeconds(3);
                    while (!server.IsAudioControlConnected && DateTime.UtcNow < deadline)
                    {
                        await Task.Delay(10);
                    }
                    Assert.True(server.IsAudioControlConnected);

                    var audioStream = audioClient.GetStream();
                    byte[] aacPayload = new byte[] { 0x11, 0x22, 0x33, 0x44 };
                    var aacHeader = new FrameHeader
                    {
                        Magic = ProtocolConstants.MAGIC,
                        Type = ProtocolConstants.TYPE_AUDIO_AAC,
                        PayloadLength = aacPayload.Length,
                        PtsTimestamp = 4242
                    };

                    byte[] headerBuf = new byte[ProtocolConstants.HEADER_SIZE];
                    ProtocolSerializer.WriteHeader(headerBuf, aacHeader);
                    await audioStream.WriteAsync(headerBuf, 0, headerBuf.Length);
                    await audioStream.WriteAsync(aacPayload, 0, aacPayload.Length);
                    await audioStream.FlushAsync();

                    var audioCompleted = await Task.WhenAny(audioFrameReceivedSource.Task, Task.Delay(3000));
                    Assert.Same(audioFrameReceivedSource.Task, audioCompleted);
                    var (receivedHeader, receivedPayload) = await audioFrameReceivedSource.Task;
                    Assert.Equal(ProtocolConstants.TYPE_AUDIO_AAC, receivedHeader.Type);
                    Assert.Equal(aacPayload.Length, receivedHeader.PayloadLength);
                    Assert.Equal(aacPayload, receivedPayload);

                    // Control frames must route to the dedicated audio/control socket first
                    Assert.True(server.SendKeyframeRequest());

                    var readControlTask = Task.Run(() =>
                    {
                        bool ok = ProtocolSerializer.ReadHeader(audioStream, out var ctrlHeader);
                        return (ok, ctrlHeader);
                    });
                    var ctrlCompleted = await Task.WhenAny(readControlTask, Task.Delay(3000));
                    Assert.Same(readControlTask, ctrlCompleted);
                    var (ctrlOk, ctrlHeader) = await readControlTask;
                    Assert.True(ctrlOk);
                    Assert.Equal(ProtocolConstants.TYPE_KEYFRAME_REQUEST, ctrlHeader.Type);
                    Assert.Equal(0, ctrlHeader.PayloadLength);
                    Assert.False(videoClient.GetStream().DataAvailable);
                }

                // Wait for server to notice audio/control socket disconnect
                var disconnectDeadline = DateTime.UtcNow.AddSeconds(3);
                while (server.IsAudioControlConnected && DateTime.UtcNow < disconnectDeadline)
                {
                    await Task.Delay(10);
                }
                Assert.False(server.IsAudioControlConnected);
                Assert.True(server.IsClientConnected);
                Assert.False(videoDisconnected);

                // Fallback: when no dedicated control socket is connected, SendKeyframeRequest writes to video socket
                Assert.True(server.SendKeyframeRequest());
                var videoStream = videoClient.GetStream();
                var readFallbackTask = Task.Run(() =>
                {
                    bool ok = ProtocolSerializer.ReadHeader(videoStream, out var fbHeader);
                    return (ok, fbHeader);
                });
                var fbCompleted = await Task.WhenAny(readFallbackTask, Task.Delay(3000));
                Assert.Same(readFallbackTask, fbCompleted);
                var (fbOk, fbHeader) = await readFallbackTask;
                Assert.True(fbOk);
                Assert.Equal(ProtocolConstants.TYPE_KEYFRAME_REQUEST, fbHeader.Type);
                Assert.Equal(0, fbHeader.PayloadLength);
            }
            finally
            {
                server.Stop();
            }
        }

        [Fact]
        public async Task TcpReceiverServer_RejectsOversizedPayloadWithoutCrashing()
        {
            var vListener = new TcpListener(IPAddress.Loopback, 0);
            var aListener = new TcpListener(IPAddress.Loopback, 0);
            vListener.Start();
            aListener.Start();
            int videoPort = ((IPEndPoint)vListener.LocalEndpoint).Port;
            int audioControlPort = ((IPEndPoint)aListener.LocalEndpoint).Port;
            vListener.Stop();
            aListener.Stop();

            var server = new TcpReceiverServer(IPAddress.Loopback, videoPort, audioControlPort);
            var disconnectedSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Exception? serverError = null;

            server.OnClientDisconnected += () => disconnectedSource.TrySetResult(true);
            server.OnError += ex => serverError = ex;

            await server.StartAsync();

            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, videoPort);
                using var stream = client.GetStream();

                var oversizedHeader = new FrameHeader
                {
                    Magic = ProtocolConstants.MAGIC,
                    Type = ProtocolConstants.TYPE_VIDEO_HEVC,
                    PayloadLength = 100_000_000,
                    PtsTimestamp = 12345
                };

                byte[] headerBuf = new byte[ProtocolConstants.HEADER_SIZE];
                ProtocolSerializer.WriteHeader(headerBuf, oversizedHeader);
                await stream.WriteAsync(headerBuf, 0, headerBuf.Length);
                await stream.FlushAsync();

                var completed = await Task.WhenAny(disconnectedSource.Task, Task.Delay(3000));
                Assert.Same(disconnectedSource.Task, completed);
                Assert.Null(serverError);
                Assert.False(server.IsClientConnected);
            }
            finally
            {
                server.Stop();
            }
        }

        [Fact]
        public async Task TcpReceiverServer_DefaultsAudioControlPortAndSupportsEphemeralZero()
        {
            var defaultServer = new TcpReceiverServer(IPAddress.Loopback);
            Assert.Equal(ProtocolConstants.DEFAULT_AUDIO_CONTROL_PORT, defaultServer.AudioControlPort);

            var customPortServer = new TcpReceiverServer(IPAddress.Loopback, 9000);
            Assert.Equal(8998, customPortServer.AudioControlPort);

            var zeroServer = new TcpReceiverServer(IPAddress.Loopback, 0, 0);
            Assert.Equal(0, zeroServer.AudioControlPort);
            await zeroServer.StartAsync();
            try
            {
                Assert.True(zeroServer.AudioControlPort > 0);
            }
            finally
            {
                zeroServer.Stop();
            }
        }

        private sealed class TrackingSyncContext : SynchronizationContext
        {
            public int PostCount;

            public override void Post(SendOrPostCallback d, object? state)
            {
                Interlocked.Increment(ref PostCount);
                ThreadPool.QueueUserWorkItem(_ => d(state));
            }
        }

        [Fact]
        public async Task TcpReceiverServer_NeverCapturesCallerSynchronizationContext()
        {
            var vListener = new TcpListener(IPAddress.Loopback, 0);
            var aListener = new TcpListener(IPAddress.Loopback, 0);
            vListener.Start();
            aListener.Start();
            int videoPort = ((IPEndPoint)vListener.LocalEndpoint).Port;
            int audioControlPort = ((IPEndPoint)aListener.LocalEndpoint).Port;
            vListener.Stop();
            aListener.Stop();

            var syncCtx = new TrackingSyncContext();
            var prevCtx = SynchronizationContext.Current;
            var server = new TcpReceiverServer(IPAddress.Loopback, videoPort, audioControlPort);
            var frameReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.OnFrameReceived += (_, _) => frameReceived.TrySetResult(true);

            try
            {
                SynchronizationContext.SetSynchronizationContext(syncCtx);
                await server.StartAsync();
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prevCtx);
            }

            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, videoPort);
                using var stream = client.GetStream();

                byte[] payload = new byte[] { 1, 2, 3, 4 };
                var header = new FrameHeader
                {
                    Magic = ProtocolConstants.MAGIC,
                    Type = ProtocolConstants.TYPE_VIDEO_H264,
                    PayloadLength = payload.Length,
                    PtsTimestamp = 100
                };
                byte[] hdr = new byte[ProtocolConstants.HEADER_SIZE];
                ProtocolSerializer.WriteHeader(hdr, header);
                await stream.WriteAsync(hdr, 0, hdr.Length);
                await stream.WriteAsync(payload, 0, payload.Length);
                await stream.FlushAsync();

                var completed = await Task.WhenAny(frameReceived.Task, Task.Delay(3000));
                Assert.Same(frameReceived.Task, completed);
                Assert.Equal(0, Volatile.Read(ref syncCtx.PostCount));
            }
            finally
            {
                server.Stop();
            }
        }

        [Fact]
        public async Task TcpReceiverServer_DedicatedAdbAudioChannelSuppressesDuplicateCompanionAudioAndPreservesControl()
        {
            var server = new TcpReceiverServer(IPAddress.Loopback, 0, 0, adbAudioPort: 0);
            var adbConnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var receivedTypes = new System.Collections.Concurrent.ConcurrentQueue<(byte Type, byte[] Payload)>();
            var controlCommandReceived = new TaskCompletionSource<byte>(TaskCreationOptions.RunContinuationsAsynchronously);

            server.OnAdbAudioStateChanged += connected =>
            {
                if (connected) adbConnected.TrySetResult(true);
            };
            server.OnFrameReceived += (header, payload) =>
            {
                receivedTypes.Enqueue((header.Type, payload));
            };

            await server.StartAsync();
            try
            {
                int adbPort = server.AdbAudioPort;
                int audioCtrlPort = server.AudioControlPort;
                Assert.True(adbPort > 0);

                // Connect companion audio/control socket and listen for SendAudioMode control frame
                using var companionControlClient = new TcpClient();
                await companionControlClient.ConnectAsync(IPAddress.Loopback, audioCtrlPort);
                using var companionStream = companionControlClient.GetStream();

                var ctrlDeadline = DateTime.UtcNow.AddSeconds(3);
                while (!server.IsAudioControlConnected && DateTime.UtcNow < ctrlDeadline)
                {
                    await Task.Delay(10);
                }
                Assert.True(server.IsAudioControlConnected);

                // Connect dedicated ADB audio client
                using var adbClient = new TcpClient();
                await adbClient.ConnectAsync(IPAddress.Loopback, adbPort);
                using var adbStream = adbClient.GetStream();

                var connectedDone = await Task.WhenAny(adbConnected.Task, Task.Delay(3000));
                Assert.Same(adbConnected.Task, connectedDone);
                Assert.True(server.IsAdbAudioConnected);

                // Send companion AAC frame (payload 0xAA) - must be suppressed while ADB audio is connected
                byte[] companionAudio = new byte[] { 0xAA };
                byte[] companionHdr = new byte[ProtocolConstants.HEADER_SIZE];
                ProtocolSerializer.WriteHeader(companionHdr, new FrameHeader
                {
                    Magic = ProtocolConstants.MAGIC,
                    Type = ProtocolConstants.TYPE_AUDIO_AAC,
                    PayloadLength = companionAudio.Length,
                    PtsTimestamp = 10
                });
                await companionStream.WriteAsync(companionHdr, 0, companionHdr.Length);
                await companionStream.WriteAsync(companionAudio, 0, companionAudio.Length);
                await companionStream.FlushAsync();

                // Send ADB AAC frame (payload 0xBB) - must be dispatched
                byte[] adbAudio = new byte[] { 0xBB };
                byte[] adbHdr = new byte[ProtocolConstants.HEADER_SIZE];
                ProtocolSerializer.WriteHeader(adbHdr, new FrameHeader
                {
                    Magic = ProtocolConstants.MAGIC,
                    Type = ProtocolConstants.TYPE_AUDIO_AAC,
                    PayloadLength = adbAudio.Length,
                    PtsTimestamp = 20
                });
                await adbStream.WriteAsync(adbHdr, 0, adbHdr.Length);
                await adbStream.WriteAsync(adbAudio, 0, adbAudio.Length);
                await adbStream.FlushAsync();

                // Control command (SendAudioMode) must still route to companion audioControl channel, not ADB audio socket
                Assert.True(server.SendAudioMode(true));

                var readCtrlTask = Task.Run(() =>
                {
                    bool ok = ProtocolSerializer.ReadHeader(companionStream, out var ctrlHdr);
                    int modeByte = companionStream.ReadByte();
                    return (ok, ctrlHdr, modeByte);
                });
                var ctrlReadCompleted = await Task.WhenAny(readCtrlTask, Task.Delay(3000));
                Assert.Same(readCtrlTask, ctrlReadCompleted);
                var (ok, ctrlHdr, modeByte) = await readCtrlTask;
                Assert.True(ok);
                Assert.Equal(ProtocolConstants.TYPE_AUDIO_MODE, ctrlHdr.Type);
                Assert.Equal(1, ctrlHdr.PayloadLength);
                Assert.Equal(1, modeByte);
                controlCommandReceived.TrySetResult(ctrlHdr.Type);

                // Allow async receive loop to deliver the ADB frame
                var frameDeadline = DateTime.UtcNow.AddSeconds(3);
                while (receivedTypes.IsEmpty && DateTime.UtcNow < frameDeadline)
                {
                    await Task.Delay(10);
                }
                var items = receivedTypes.ToArray();
                Assert.Contains(items, x => x.Type == ProtocolConstants.TYPE_AUDIO_AAC && x.Payload.Length == 1 && x.Payload[0] == 0xBB);
                Assert.DoesNotContain(items, x => x.Type == ProtocolConstants.TYPE_AUDIO_AAC && x.Payload.Length == 1 && x.Payload[0] == 0xAA);
            }
            finally
            {
                server.Stop();
            }
        }
    }
}
