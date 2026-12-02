using System;
using NAudio.Wave;

namespace Suryacast.App.Audio
{
    public class AudioPlayer : IDisposable
    {
        private WaveOutEvent? _waveOut;
        private BufferedWaveProvider? _waveProvider;
        private readonly object _lock = new object();
        public bool IsEnabled { get; set; } = true;

        public AudioPlayer()
        {
            try
            {
                var waveFormat = new WaveFormat(48000, 16, 2);
                _waveProvider = new BufferedWaveProvider(waveFormat)
                {
                    BufferDuration = TimeSpan.FromMilliseconds(250),
                    DiscardOnBufferOverflow = true
                };

                _waveOut = new WaveOutEvent
                {
                    DesiredLatency = 50,
                    NumberOfBuffers = 3
                };
                _waveOut.Init(_waveProvider);
                _waveOut.Play();
            }
            catch {}
        }

        public void PlaySamples(byte[] data, int length)
        {
            if (!IsEnabled || _waveProvider == null || data == null || length <= 0) return;

            try
            {
                lock (_lock)
                {
                    // Smooth low-latency audio guard:
                    // Allow normal 40-70ms jitter absorption without buffer underruns or robotic distortion.
                    // Only purge if backlog exceeds 140ms to avoid audio drift.
                    if (_waveProvider.BufferedDuration.TotalMilliseconds > 140)
                    {
                        _waveProvider.ClearBuffer();
                    }
                    _waveProvider.AddSamples(data, 0, length);
                }
            }
            catch {}
        }

        public void PlaySamples(byte[] data)
        {
            if (data != null) PlaySamples(data, data.Length);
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
            catch {}
        }

        public void Dispose()
        {
            try
            {
                _waveOut?.Stop();
                _waveOut?.Dispose();
                _waveOut = null;
                _waveProvider = null;
            }
            catch {}
        }
    }
}
