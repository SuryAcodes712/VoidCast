using System;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Suryacast.Core.Audio;

namespace Suryacast.App.Audio
{
    public class AudioPlayer : IDisposable
    {
        private IWavePlayer? _waveOut;
        private BufferedWaveProvider? _waveProvider;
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

            // Prefer native event-driven WASAPI shared mode for jitter-free, low-latency game audio;
            // fall back cleanly to WaveOutEvent if WASAPI fails on virtual/RDP endpoints.
            try
            {
                var wasapi = new WasapiOut(
                    AudioClientShareMode.Shared,
                    useEventSync: true,
                    latency: AudioBufferPolicy.DesiredLatencyMs);
                wasapi.Init(_waveProvider);
                wasapi.Play();
                _waveOut = wasapi;
                return;
            }
            catch
            {
                _waveOut = null;
            }

            try
            {
                var waveOut = new WaveOutEvent
                {
                    DesiredLatency = AudioBufferPolicy.DesiredLatencyMs,
                    NumberOfBuffers = 3
                };
                waveOut.Init(_waveProvider);
                waveOut.Play();
                _waveOut = waveOut;
            }
            catch { }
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
                    _waveOut?.Stop();
                    _waveOut?.Dispose();
                    _waveOut = null;
                    _waveProvider = null;
                }
            }
            catch { }
        }
    }
}
