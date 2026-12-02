using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Suryacast.Core.Metrics;
using Suryacast.Core.Protocol;

namespace Suryacast.Core.Transport
{
    public class TcpReceiverServer
    {
        private readonly IPAddress _ipAddress;
        private readonly int _port;
        private TcpListener? _listener;
        private CancellationTokenSource? _cts;
        private TcpClient? _currentClient;
        private NetworkStream? _currentStream;
        private readonly object _sendLock = new object();

        public StreamMetrics Metrics { get; } = new StreamMetrics();
        public bool IsRunning { get; private set; }
        public bool IsClientConnected => _currentClient?.Connected == true;

        public event Action<TcpClient>? OnClientConnected;
        public event Action? OnClientDisconnected;
        public event Action<FrameHeader, byte[]>? OnFrameReceived;
        public event Action<Exception>? OnError;

        public TcpReceiverServer(IPAddress ipAddress, int port = ProtocolConstants.DEFAULT_PORT)
        {
            _ipAddress = ipAddress;
            _port = port;
        }

        public async Task StartAsync()
        {
            if (IsRunning) return;

            _cts = new CancellationTokenSource();
            _listener = new TcpListener(_ipAddress, _port);
            try
            {
                _listener.Server.SetSocketOption(System.Net.Sockets.SocketOptionLevel.Socket, System.Net.Sockets.SocketOptionName.ReuseAddress, true);
                _listener.ExclusiveAddressUse = false;
            }
            catch {}

            _listener.Start();
            IsRunning = true;

            _ = AcceptLoopAsync(_cts.Token);
            await Task.CompletedTask;
        }

        public void Stop()
        {
            if (!IsRunning) return;

            IsRunning = false;
            _cts?.Cancel();

            try
            {
                _currentStream?.Close();
                _currentClient?.Close();
            }
            catch {}

            _currentClient = null;
            _currentStream = null;

            try
            {
                _listener?.Stop();
            }
            catch {}

            Metrics.Reset();
        }

        private async Task AcceptLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested && _listener != null)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync(token);
                    client.NoDelay = true; // Disable Nagle's algorithm for sub-10ms latency
                    client.ReceiveBufferSize = 512 * 1024; // 512KB low-latency socket buffer (prevents bufferbloat delay accumulation)

                    _currentClient = client;
                    _currentStream = client.GetStream();
                    OnClientConnected?.Invoke(client);

                    _ = ProcessClientStreamAsync(client, _currentStream, token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (IsRunning)
                    {
                        OnError?.Invoke(ex);
                    }
                }
            }
        }

        private async Task ProcessClientStreamAsync(TcpClient client, NetworkStream stream, CancellationToken token)
        {
            byte[] payloadBuffer = new byte[1024 * 1024]; // 1MB initial buffer, expands dynamically

            try
            {
                while (!token.IsCancellationRequested && client.Connected)
                {
                    if (!ProtocolSerializer.ReadHeader(stream, out var header))
                    {
                        break;
                    }

                    if (header.PayloadLength > payloadBuffer.Length)
                    {
                        payloadBuffer = new byte[Math.Max(header.PayloadLength, payloadBuffer.Length * 2)];
                    }

                    int totalRead = 0;
                    while (totalRead < header.PayloadLength)
                    {
                        int read = await stream.ReadAsync(payloadBuffer.AsMemory(totalRead, header.PayloadLength - totalRead), token);
                        if (read <= 0) break;
                        totalRead += read;
                    }

                    if (totalRead < header.PayloadLength)
                    {
                        break;
                    }

                    byte[] framePayload = new byte[header.PayloadLength + 64];
                    Buffer.BlockCopy(payloadBuffer, 0, framePayload, 0, header.PayloadLength);

                    Metrics.RecordFrame(header.Type, header.PayloadLength, header.PtsTimestamp);
                    OnFrameReceived?.Invoke(header, framePayload);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                OnError?.Invoke(ex);
            }
            finally
            {
                try
                {
                    stream.Close();
                    client.Close();
                }
                catch {}

                if (_currentClient == client)
                {
                    _currentClient = null;
                    _currentStream = null;
                    if (IsRunning)
                    {
                        OnClientDisconnected?.Invoke();
                    }
                }
            }
        }

        public bool SendFrame(byte type, byte[] payload)
        {
            if (_currentStream == null || !IsClientConnected) return false;

            try
            {
                lock (_sendLock)
                {
                    var header = new FrameHeader
                    {
                        Magic = ProtocolConstants.MAGIC,
                        Type = type,
                        PayloadLength = payload?.Length ?? 0,
                        PtsTimestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                    };

                    Span<byte> headerBuffer = stackalloc byte[ProtocolConstants.HEADER_SIZE];
                    ProtocolSerializer.WriteHeader(headerBuffer, header);

                    _currentStream.Write(headerBuffer);
                    if (payload != null && payload.Length > 0)
                    {
                        _currentStream.Write(payload, 0, payload.Length);
                    }
                    _currentStream.Flush();
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        public bool SendConfigRequest(int width, int height, int fps, byte codec)
        {
            var config = new ConfigInfo(width, height, 320, 0, codec, fps);
            byte[] payload = ProtocolSerializer.SerializeConfigInfo(config);
            return SendFrame(ProtocolConstants.TYPE_CONFIG_REQUEST, payload);
        }

        public bool SendTouchEvent(TouchEvent touch)
        {
            byte[] payload = ProtocolSerializer.SerializeTouchEvent(touch);
            return SendFrame(ProtocolConstants.TYPE_CONTROL_TOUCH, payload);
        }
    }
}
