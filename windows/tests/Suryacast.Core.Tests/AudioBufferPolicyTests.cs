using System;
using Suryacast.Core.Audio;
using Xunit;

namespace Suryacast.Core.Tests
{
    public class AudioBufferPolicyTests
    {
        private static int BytesForMs(double ms)
            => (int)Math.Round(AudioBufferPolicy.BytesPerSecond * (ms / 1000.0));

        [Fact]
        public void PolicyConstants_MatchLowLatencyAdaptiveDefaults()
        {
            Assert.Equal(48000, AudioBufferPolicy.SampleRate);
            Assert.Equal(2, AudioBufferPolicy.Channels);
            Assert.Equal(16, AudioBufferPolicy.BitsPerSample);
            Assert.Equal(4, AudioBufferPolicy.FrameBytes);
            Assert.Equal(192000, AudioBufferPolicy.BytesPerSecond);

            Assert.Equal(40, AudioBufferPolicy.DesiredLatencyMs);
            Assert.Equal(350, AudioBufferPolicy.BufferDurationMs);
            Assert.Equal(140, AudioBufferPolicy.MaxBufferedMs);
            Assert.Equal(60, AudioBufferPolicy.TargetBufferedMs);
        }

        [Fact]
        public void CalculateBytesToTrim_At35Ms_DropsZeroBytes()
        {
            int bufferedBytes = BytesForMs(35);

            int bytesToTrim = AudioBufferPolicy.CalculateBytesToTrim(bufferedBytes);

            Assert.Equal(0, bytesToTrim);
        }

        [Fact]
        public void CalculateBytesToTrim_At140MsThreshold_DropsZeroBytes()
        {
            int bufferedBytes = BytesForMs(140);

            int bytesToTrim = AudioBufferPolicy.CalculateBytesToTrim(bufferedBytes);

            Assert.Equal(0, bytesToTrim);
        }

        [Fact]
        public void CalculateBytesToTrim_At180Ms_TrimsExcessToNear60MsWithoutWipingBuffer()
        {
            int bufferedBytes = BytesForMs(180);
            int targetBytes = BytesForMs(60);

            int bytesToTrim = AudioBufferPolicy.CalculateBytesToTrim(bufferedBytes);
            int remainingBytes = bufferedBytes - bytesToTrim;

            Assert.True(bytesToTrim > 0);
            Assert.Equal(0, bytesToTrim % AudioBufferPolicy.FrameBytes);
            Assert.Equal(bufferedBytes - targetBytes, bytesToTrim);
            Assert.Equal(targetBytes, remainingBytes);
            Assert.True(remainingBytes > 0);
        }

        [Fact]
        public void CalculateBytesToTrim_JustAbove140MsAndUnaligned_RemainsFrameAlignedAndPreservesTarget()
        {
            int bufferedBytes = BytesForMs(160) + 3;

            int bytesToTrim = AudioBufferPolicy.CalculateBytesToTrim(bufferedBytes);
            int remainingBytes = bufferedBytes - bytesToTrim;

            Assert.True(bytesToTrim > 0);
            Assert.Equal(0, bytesToTrim % AudioBufferPolicy.FrameBytes);
            Assert.InRange(remainingBytes, BytesForMs(60), BytesForMs(60) + AudioBufferPolicy.FrameBytes - 1);
        }

        [Fact]
        public void ApplySoftFadeIn_RampsFirstFramesFromZeroWithoutAlteringTail()
        {
            byte[] pcm = new byte[400];
            for (int f = 0; f < 100; f++)
            {
                short val = 10000;
                int idx = f * 4;
                pcm[idx] = (byte)val;
                pcm[idx + 1] = (byte)(val >> 8);
                pcm[idx + 2] = (byte)val;
                pcm[idx + 3] = (byte)(val >> 8);
            }

            AudioBufferPolicy.ApplySoftFadeIn(pcm, pcm.Length, fadeFrames: 10);

            short firstSample = (short)(pcm[0] | (pcm[1] << 8));
            short midSample = (short)(pcm[5 * 4] | (pcm[5 * 4 + 1] << 8));
            short tailSample = (short)(pcm[20 * 4] | (pcm[20 * 4 + 1] << 8));

            Assert.Equal(0, firstSample);
            Assert.Equal(5000, midSample);
            Assert.Equal(10000, tailSample);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-1)]
        [InlineData(-4096)]
        public void CalculateBytesToTrim_NonPositiveBufferedBytes_ReturnsZero(int bufferedBytes)
        {
            Assert.Equal(0, AudioBufferPolicy.CalculateBytesToTrim(bufferedBytes));
        }

        [Theory]
        [InlineData(-8, 0)]
        [InlineData(0, 0)]
        [InlineData(3, 0)]
        [InlineData(4, 4)]
        [InlineData(7, 4)]
        [InlineData(4096, 4096)]
        [InlineData(4099, 4096)]
        public void AlignToFrame_RoundsDownTo4ByteBoundary(int byteCount, int expected)
        {
            Assert.Equal(expected, AudioBufferPolicy.AlignToFrame(byteCount));
        }
    }
}
