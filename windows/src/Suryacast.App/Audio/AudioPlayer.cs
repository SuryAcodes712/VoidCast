using System;
using NAudio.Wave;
using Suryacast.Core.Audio;

namespace Suryacast.App.Audio
{
    public class AudioPlayer : IDisposable
    {
        private WaveOutEvent? _waveOut;
        private BufferedWaveProvider? _waveProvider;
        private readonly object _lock = new object();
        private readonly byte[] _trimDiscardBuffer = new byte[4096];

        public bool IsEnabled { get; set; } = true;

        public AudioPlayer()
        {
            try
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

                _waveOut = new WaveOutEvent
                {
                    DesiredLatency = AudioBufferPolicy.DesiredLatencyMs,
                    NumberOfBuffers = 3
                };
                _waveOut.Init(_waveProvider);
                _waveOut.Play();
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

                    // Smooth adaptive drift trimming: when backlog exceeds 90 ms, drain oldest
                    // 4-byte-aligned frames down toward ~45 ms instead of wiping the buffer.
                    int bytesToTrim = AudioBufferPolicy.CalculateBytesToTrim(_waveProvider.BufferedBytes);
                    while (bytesToTrim > 0)
                    {
                        int chunk = Math.Min(bytesToTrim, _trimDiscardBuffer.Length);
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

                        bytesToTrim -= read;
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
