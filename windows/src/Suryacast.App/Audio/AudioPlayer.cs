using System;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;
using Suryacast.Core.Audio;

namespace Suryacast.App.Audio
{
    public class AudioPlayer : IDisposable
    {
        private IWavePlayer? _waveOut;
        private BufferedWaveProvider? _waveProvider;
        private MMDeviceEnumerator? _deviceEnumerator;
        private DeviceNotificationClient? _notificationClient;
        private MMDevice? _currentDevice;
        private volatile string? _currentDeviceId;
        private int _switchScheduled;
        private bool _disposed;
        private readonly object _lock = new object();
        private readonly byte[] _trimDiscardBuffer = new byte[4096];

        public bool IsEnabled { get; set; } = true;

        public AudioPlayer()
        {
            var waveFormat = new WaveFormat(
                AudioBufferPolicy.SampleRate,
                AudioBufferPolicy.BitsPerSample,
                AudioBufferPolicy.Channels);

            _waveProvider = new BufferedWaveProvider(waveFormat)
            {
                BufferDuration = TimeSpan.FromMilliseconds(AudioBufferPolicy.BufferDurationMs),
                DiscardOnBufferOverflow = true
            };

            try
            {
                _deviceEnumerator = new MMDeviceEnumerator();
                _notificationClient = new DeviceNotificationClient(this);
                _deviceEnumerator.RegisterEndpointNotificationCallback(_notificationClient);
            }
            catch
            {
                _deviceEnumerator = null;
                _notificationClient = null;
            }

            lock (_lock)
            {
                InitializeOutputLocked(forceReinit: true);
            }
        }

        private void ScheduleDeviceSwitch()
        {
            if (_disposed)
            {
                return;
            }

            if (Interlocked.Exchange(ref _switchScheduled, 1) == 0)
            {
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        Interlocked.Exchange(ref _switchScheduled, 0);
                        lock (_lock)
                        {
                            if (!_disposed)
                            {
                                InitializeOutputLocked(forceReinit: false);
                            }
                        }
                    }
                    catch { }
                });
            }
        }

        private MMDevice? ResolveDefaultRenderDevice()
        {
            if (_deviceEnumerator == null)
            {
                return null;
            }

            try
            {
                return _deviceEnumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            }
            catch
            {
                try
                {
                    return _deviceEnumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console);
                }
                catch
                {
                    return null;
                }
            }
        }

        private void InitializeOutputLocked(bool forceReinit)
        {
            if (_disposed || _waveProvider == null)
            {
                return;
            }

            MMDevice? defaultDevice = ResolveDefaultRenderDevice();
            string? targetDeviceId = defaultDevice?.ID;

            if (!forceReinit &&
                _waveOut != null &&
                targetDeviceId != null &&
                string.Equals(_currentDeviceId, targetDeviceId, StringComparison.Ordinal))
            {
                defaultDevice?.Dispose();
                return;
            }

            DisposeWaveOutLocked();
            _waveProvider.ClearBuffer();
            _currentDeviceId = null;

            // Prefer native event-driven WASAPI shared mode on the current default Windows render endpoint
            // so headphones/3.5mm jacks plugged in before or during streaming receive audio cleanly.
            if (defaultDevice != null)
            {
                try
                {
                    var wasapi = new WasapiOut(
                        defaultDevice,
                        AudioClientShareMode.Shared,
                        useEventSync: true,
                        latency: AudioBufferPolicy.DesiredLatencyMs);
                    wasapi.PlaybackStopped += WaveOut_PlaybackStopped;
                    wasapi.Init(_waveProvider);
                    wasapi.Play();
                    _waveOut = wasapi;
                    _currentDevice = defaultDevice;
                    _currentDeviceId = targetDeviceId;
                    return;
                }
                catch
                {
                    defaultDevice.Dispose();
                    DisposeWaveOutLocked();
                }
            }

            try
            {
                var waveOut = new WaveOutEvent
                {
                    DesiredLatency = AudioBufferPolicy.DesiredLatencyMs,
                    NumberOfBuffers = 3
                };
                waveOut.PlaybackStopped += WaveOut_PlaybackStopped;
                waveOut.Init(_waveProvider);
                waveOut.Play();
                _waveOut = waveOut;
            }
            catch { }
        }

        private void WaveOut_PlaybackStopped(object? sender, StoppedEventArgs e)
        {
            if (!_disposed && e.Exception != null)
            {
                ScheduleDeviceSwitch();
            }
        }

        private void DisposeWaveOutLocked()
        {
            if (_waveOut != null)
            {
                try { _waveOut.PlaybackStopped -= WaveOut_PlaybackStopped; } catch { }
                try { _waveOut.Stop(); } catch { }
                try { _waveOut.Dispose(); } catch { }
                _waveOut = null;
            }

            if (_currentDevice != null)
            {
                try { _currentDevice.Dispose(); } catch { }
                _currentDevice = null;
            }
        }

        public void PlayPcmSamples(byte[] data, int length)
        {
            if (!IsEnabled || _waveProvider == null || data == null || length <= 0 || length > data.Length)
            {
                return;
            }

            int alignedLength = AudioBufferPolicy.AlignToFrame(length);
            if (alignedLength <= 0)
            {
                return;
            }

            try
            {
                lock (_lock)
                {
                    if (_waveProvider == null)
                    {
                        return;
                    }

                    // Smooth adaptive drift trimming: only drain if backlog exceeds 140 ms,
                    // clamping against live BufferedBytes and applying a 4 ms soft fade-in to prevent clicks.
                    int bytesToTrim = AudioBufferPolicy.CalculateBytesToTrim(_waveProvider.BufferedBytes);
                    bool didTrim = false;
                    while (bytesToTrim > 0)
                    {
                        int available = AudioBufferPolicy.AlignToFrame(_waveProvider.BufferedBytes);
                        if (available <= 0)
                        {
                            break;
                        }

                        int chunk = Math.Min(bytesToTrim, Math.Min(_trimDiscardBuffer.Length, available));
                        chunk = AudioBufferPolicy.AlignToFrame(chunk);
                        if (chunk <= 0)
                        {
                            break;
                        }

                        int read = _waveProvider.Read(_trimDiscardBuffer, 0, chunk);
                        if (read <= 0)
                        {
                            break;
                        }

                        didTrim = true;
                        bytesToTrim -= read;
                    }

                    if (didTrim)
                    {
                        AudioBufferPolicy.ApplySoftFadeIn(data, alignedLength);
                    }

                    _waveProvider.AddSamples(data, 0, alignedLength);
                }
            }
            catch { }
        }

        public void PlaySamples(byte[] data, int length)
        {
            PlayPcmSamples(data, length);
        }

        public void PlaySamples(byte[] data)
        {
            if (data != null)
            {
                PlayPcmSamples(data, data.Length);
            }
        }

        public void Clear()
        {
            try
            {
                lock (_lock)
                {
                    _waveProvider?.ClearBuffer();
                }
            }
            catch { }
        }

        public void Dispose()
        {
            try
            {
                lock (_lock)
                {
                    _disposed = true;
                    DisposeWaveOutLocked();
                    _waveProvider = null;
                    _currentDeviceId = null;
                }

                if (_deviceEnumerator != null)
                {
                    if (_notificationClient != null)
                    {
                        try { _deviceEnumerator.UnregisterEndpointNotificationCallback(_notificationClient); } catch { }
                    }
                    try { _deviceEnumerator.Dispose(); } catch { }
                    _deviceEnumerator = null;
                    _notificationClient = null;
                }
            }
            catch { }
        }

        private sealed class DeviceNotificationClient : IMMNotificationClient
        {
            private readonly AudioPlayer _owner;

            public DeviceNotificationClient(AudioPlayer owner)
            {
                _owner = owner;
            }

            public void OnDeviceStateChanged(string deviceId, DeviceState newState)
            {
                if (newState != DeviceState.Active &&
                    string.Equals(deviceId, _owner._currentDeviceId, StringComparison.Ordinal))
                {
                    _owner.ScheduleDeviceSwitch();
                }
            }

            public void OnDeviceAdded(string pwstrDeviceId) { }

            public void OnDeviceRemoved(string deviceId)
            {
                if (string.Equals(deviceId, _owner._currentDeviceId, StringComparison.Ordinal))
                {
                    _owner.ScheduleDeviceSwitch();
                }
            }

            public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
            {
                if (flow == DataFlow.Render && (role == Role.Multimedia || role == Role.Console))
                {
                    _owner.ScheduleDeviceSwitch();
                }
            }

            public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
        }
    }
}
