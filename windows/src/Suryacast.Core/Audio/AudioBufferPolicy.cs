using System;

namespace Suryacast.Core.Audio
{
    /// <summary>
    /// Low-latency PCM format constants and adaptive jitter-buffer trim calculations
    /// shared by the Windows audio pipeline and unit tests.
    /// </summary>
    public static class AudioBufferPolicy
    {
        public const int SampleRate = 48000;
        public const int Channels = 2;
        public const int BitsPerSample = 16;
        public const int FrameBytes = (BitsPerSample / 8) * Channels; // 4 bytes per stereo S16 frame
        public const int BytesPerSecond = SampleRate * FrameBytes;    // 192,000 bytes/sec

        public const int DesiredLatencyMs = 35;
        public const int BufferDurationMs = 200;
        public const int MaxBufferedMs = 90;
        public const int TargetBufferedMs = 45;

        /// <summary>
        /// Rounds <paramref name="byteCount"/> down to the nearest complete PCM frame boundary.
        /// </summary>
        public static int AlignToFrame(int byteCount, int frameBytes = FrameBytes)
        {
            if (byteCount <= 0 || frameBytes <= 0)
            {
                return 0;
            }

            return byteCount - (byteCount % frameBytes);
        }

        /// <summary>
        /// Calculates how many oldest PCM bytes should be drained from the playback buffer
        /// to prevent latency drift without wiping the entire buffer.
        /// Returns 0 when buffered audio is at or below <paramref name="maxBufferedMs"/>.
        /// </summary>
        public static int CalculateBytesToTrim(
            int bufferedBytes,
            int sampleRate = SampleRate,
            int channels = Channels,
            int bitsPerSample = BitsPerSample,
            int maxBufferedMs = MaxBufferedMs,
            int targetBufferedMs = TargetBufferedMs)
        {
            if (bufferedBytes <= 0 ||
                sampleRate <= 0 ||
                channels <= 0 ||
                bitsPerSample < 8 ||
                bitsPerSample % 8 != 0 ||
                maxBufferedMs <= 0 ||
                targetBufferedMs < 0)
            {
                return 0;
            }

            int frameBytes = (bitsPerSample / 8) * channels;
            long bytesPerSecond = (long)sampleRate * frameBytes;
            if (bytesPerSecond <= 0)
            {
                return 0;
            }

            long maxBytes = (long)Math.Round(bytesPerSecond * (maxBufferedMs / 1000.0));
            if (bufferedBytes <= maxBytes)
            {
                return 0;
            }

            long targetBytes = (long)Math.Round(bytesPerSecond * (targetBufferedMs / 1000.0));
            targetBytes = Math.Clamp(targetBytes, 0, maxBytes);

            long excessBytes = bufferedBytes - targetBytes;
            if (excessBytes <= 0)
            {
                return 0;
            }

            long alignedTrim = excessBytes - (excessBytes % frameBytes);
            int maxSafeTrim = AlignToFrame(bufferedBytes, frameBytes);
            return (int)Math.Clamp(alignedTrim, 0, maxSafeTrim);
        }
    }
}
