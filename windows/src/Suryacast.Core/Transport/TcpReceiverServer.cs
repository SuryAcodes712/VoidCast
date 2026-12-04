using System;
using System.Buffers;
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
        private enum StreamChannel
        {
            Video,
            AudioControl,
            AdbAudio
        }

        private readonly IPAddress _ipAddress;
        private readonly int _port;
        private TcpListener? _listener;
        private TcpListener? _audioControlListener;
        private TcpListener? _adbAudioListener;
        private CancellationTokenSource? _cts;
        private volatile TcpClient? _currentClient;
        private volatile NetworkStream? _currentStream;
        private volatile TcpClient? _audioControlClient;
        private volatile NetworkStream? _audioControlStream;
        private volatile TcpClient? _adbAudioClient;
        private readonly object _sendLock = new object();

        public int AudioControlPort { get; private set; }
        public int AdbAudioPort { get; private set; }
        public StreamMetrics Metrics { get; } = new StreamMetrics();
        public bool IsRunning { get; private set; }
        public bool IsClientConnected => _currentClient?.Connected == true;
        public bool IsAudioControlConnected => _audioControlClient?.Connected == true;
        public bool IsAdbAudioConnected => _adbAudioClient?.Connected == true;

        public event Action<TcpClient>? OnClientConnected;
        public event Action? OnClientDisconnected;
        public event Action<bool>? OnAdbAudioStateChanged;
        public event Action<FrameHeader, byte[]>? OnFrameReceived;
        public event Action<Exception>? OnError;

        public TcpReceiverServer(
            IPAddress ipAddress,
            int port = ProtocolConstants.DEFAULT_PORT,
            int? audioControlPort = null,
            int? adbAudioPort = null)
        {
            _ipAddress = ipAddress;
            _port = port;
            AudioControlPort = audioControlPort ?? (port > 2 ? port - 2 : 0);
            AdbAudioPort = adbAudioPort ?? -1;
        }

        public async Task StartAsync()
        {
            if (IsRunning) return;

            _cts = new CancellationTokenSource();
            _listener = StartListener(_ipAddress, _port);
            try
            {
                _audioControlListener = StartListener(_ipAddress, AudioControlPort);
                AudioControlPort = ((IPEndPoint)_audioControlListener.LocalEndpoint).Port;

                if (AdbAudioPort >= 0)
                {
                    _adbAudioListener = StartListener(_ipAddress, AdbAudioPort);
                    AdbAudioPort = ((IPEndPoint)_adbAudioListener.LocalEndpoint).Port;
                }
            }
            catch
            {
                try { _audioControlListener?.Stop(); } catch {}
                _audioControlListener = null;
                try { _listener.Stop(); } catch {}
                _listener = null;
                _cts.Dispose();
                _cts = null;
                throw;
            }

            IsRunning = true;

            CancellationToken token = _cts.Token;
            _ = Task.Run(() => AcceptLoopAsync(_listener, StreamChannel.Video, token), token);
            _ = Task.Run(() => AcceptLoopAsync(_audioControlListener, StreamChannel.AudioControl, token), token);
            if (_adbAudioListener != null)
            {
                _ = Task.Run(() => AcceptLoopAsync(_adbAudioListener, StreamChannel.AdbAudio, token), token);
            }
            await Task.CompletedTask;
        }

        private static TcpListener StartListener(IPAddress ipAddress, int port)
        {
            var listener = new TcpListener(ipAddress, port);
            try
            {
                listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                listener.ExclusiveAddressUse = false;
            }
            catch {}

            listener.Start();
            return listener;
        }

        private static void CloseClientQuietly(NetworkStream? stream, TcpClient? client)
        {
            try
            {
                stream?.Close();
                client?.Close();
            }
            catch {}
        }

        public void Stop()
        {
            if (!IsRunning) return;

            IsRunning = false;
            _cts?.Cancel();

            CloseClientQuietly(_currentStream, _currentClient);
            _currentClient = null;
            _currentStream = null;

            CloseClientQuietly(_audioControlStream, _audioControlClient);
            _audioControlClient = null;
            _audioControlStream = null;

            CloseClientQuietly(stream: null, _adbAudioClient);
            _adbAudioClient = null;

            try { _listener?.Stop(); } catch {}
            try { _audioControlListener?.Stop(); } catch {}
            try { _adbAudioListener?.Stop(); } catch {}
            _listener = null;
            _audioControlListener = null;
            _adbAudioListener = null;

            _cts?.Dispose();
            _cts = null;

            Metrics.Reset();
        }

        private async Task AcceptLoopAsync(TcpListener listener, StreamChannel channel, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                    client.NoDelay = true; // Disable Nagle's algorithm for sub-10ms latency
                    client.ReceiveBufferSize = 128 * 1024; // 128KB low-latency socket buffer (prevents bufferbloat delay accumulation)

                    var stream = client.GetStream();
                    switch (channel)
                    {
                        case StreamChannel.AudioControl:
                        {
                            var previousClient = _audioControlClient;
                            var previousStream = _audioControlStream;
                            _audioControlClient = client;
                            _audioControlStream = stream;
                            CloseClientQuietly(previousStream, previousClient);
                            break;
                        }
                        case StreamChannel.AdbAudio:
                        {
                            var previousClient = _adbAudioClient;
                            _adbAudioClient = client;
                            CloseClientQuietly(stream: null, previousClient);
                            OnAdbAudioStateChanged?.Invoke(true);
                            break;
                        }
                        default:
                        {
                            var previousClient = _currentClient;
                            var previousStream = _currentStream;
                            _currentClient = client;
                            _currentStream = stream;
                            CloseClientQuietly(previousStream, previousClient);
                            OnClientConnected?.Invoke(client);
                            break;
                        }
                    }

                    _ = Task.Run(() => ProcessClientStreamAsync(client, stream, channel, token), token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (IsRunning && !token.IsCancellationRequested)
                    {
                        OnError?.Invoke(ex);
                    }
                }
            }
        }

        private async Task ProcessClientStreamAsync(TcpClient client, NetworkStream stream, StreamChannel channel, CancellationToken token)
        {
            byte[] headerBuffer = new byte[ProtocolConstants.HEADER_SIZE];
            byte[]? stagingBuffer = ArrayPool<byte>.Shared.Rent(64 * 1024);

            try
            {
                while (!token.IsCancellationRequested && client.Connected)
                {
                    FrameHeader? maybeHeader = await ProtocolSerializer.ReadHeaderAsync(stream, headerBuffer, token).ConfigureAwait(false);
                    if (maybeHeader is not { } header)
                    {
                        break;
                    }

                    if (!ProtocolConstants.IsValidPayloadLength(header.PayloadLength))
                    {
                        break;
                    }

                    byte[] framePayload;
                    if (header.PayloadLength == 0)
                    {
                        framePayload = Array.Empty<byte>();
                    }
                    else
                    {
                        if (stagingBuffer.Length < header.PayloadLength)
                        {
                            var oldBuffer = stagingBuffer;
                            stagingBuffer = null;
                            ArrayPool<byte>.Shared.Return(oldBuffer);
                            stagingBuffer = ArrayPool<byte>.Shared.Rent(header.PayloadLength);
                        }

                        int totalRead = 0;
                        while (totalRead < header.PayloadLength)
                        {
                            int read = await stream.ReadAsync(stagingBuffer.AsMemory(totalRead, header.PayloadLength - totalRead), token).ConfigureAwait(false);
                            if (read <= 0) break;
                            totalRead += read;
                        }

                        if (totalRead < header.PayloadLength)
                        {
                            break;
                        }

                        bool isAudioFrame = header.Type == ProtocolConstants.TYPE_AUDIO_AAC ||
                                            header.Type == ProtocolConstants.TYPE_AUDIO_DATA;
                        if (isAudioFrame && channel != StreamChannel.AdbAudio && IsAdbAudioConnected)
                        {
                            continue;
                        }

                        framePayload = new byte[header.PayloadLength];
                        Buffer.BlockCopy(stagingBuffer, 0, framePayload, 0, header.PayloadLength);
                    }

                    Metrics.RecordFrame(header.Type, header.PayloadLength, header.PtsTimestamp);
                    OnFrameReceived?.Invoke(header, framePayload);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (IsRunning && !token.IsCancellationRequested)
                {
                    OnError?.Invoke(ex);
                }
            }
            finally
            {
                if (stagingBuffer != null)
                {
                    ArrayPool<byte>.Shared.Return(stagingBuffer);
                }

                CloseClientQuietly(stream, client);

                switch (channel)
                {
                    case StreamChannel.AudioControl:
                        if (_audioControlClient == client)
                        {
                            _audioControlClient = null;
                            _audioControlStream = null;
                        }
                        break;
                    case StreamChannel.AdbAudio:
                        if (_adbAudioClient == client)
                        {
                            _adbAudioClient = null;
                            if (IsRunning)
                            {
                                OnAdbAudioStateChanged?.Invoke(false);
                            }
                        }
                        break;
                    default:
                        if (_currentClient == client)
                        {
                            _currentClient = null;
                            _currentStream = null;
                            if (IsRunning)
                            {
                                OnClientDisconnected?.Invoke();
                            }
                        }
                        break;
                }
            }
        }

        public bool SendFrame(byte type, byte[]? payload)
        {
            try
            {
                lock (_sendLock)
                {
                    NetworkStream? targetStream = null;
                    if (IsAudioControlConnected && _audioControlStream != null)
                    {
                        targetStream = _audioControlStream;
                    }
                    else if (IsClientConnected && _currentStream != null)
                    {
                        targetStream = _currentStream;
                    }

                    if (targetStream == null) return false;

                    var header = new FrameHeader
                    {
                        Magic = ProtocolConstants.MAGIC,
                        Type = type,
                        PayloadLength = payload?.Length ?? 0,
                        PtsTimestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                    };

                    Span<byte> headerBuffer = stackalloc byte[ProtocolConstants.HEADER_SIZE];
                    ProtocolSerializer.WriteHeader(headerBuffer, header);

                    targetStream.Write(headerBuffer);
                    if (payload != null && payload.Length > 0)
                    {
                        targetStream.Write(payload, 0, payload.Length);
                    }
                    targetStream.Flush();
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

        public bool SendKeyframeRequest()
        {
            return SendFrame(ProtocolConstants.TYPE_KEYFRAME_REQUEST, Array.Empty<byte>());
        }

        public bool SendAudioMode(bool useAdbAudio)
        {
            return SendFrame(ProtocolConstants.TYPE_AUDIO_MODE, new[] { useAdbAudio ? (byte)1 : (byte)0 });
        }
    }
}
