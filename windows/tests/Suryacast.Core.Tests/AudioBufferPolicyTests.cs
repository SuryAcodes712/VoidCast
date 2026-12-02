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

            Assert.Equal(35, AudioBufferPolicy.DesiredLatencyMs);
            Assert.Equal(200, AudioBufferPolicy.BufferDurationMs);
            Assert.Equal(90, AudioBufferPolicy.MaxBufferedMs);
            Assert.Equal(45, AudioBufferPolicy.TargetBufferedMs);
        }

        [Fact]
        public void CalculateBytesToTrim_At35Ms_DropsZeroBytes()
        {
            int bufferedBytes = BytesForMs(35);

            int bytesToTrim = AudioBufferPolicy.CalculateBytesToTrim(bufferedBytes);

            Assert.Equal(0, bytesToTrim);
        }

        [Fact]
        public void CalculateBytesToTrim_At90MsThreshold_DropsZeroBytes()
        {
            int bufferedBytes = BytesForMs(90);

            int bytesToTrim = AudioBufferPolicy.CalculateBytesToTrim(bufferedBytes);

            Assert.Equal(0, bytesToTrim);
        }

        [Fact]
        public void CalculateBytesToTrim_At110Ms_TrimsExcessToNear45MsWithoutWipingBuffer()
        {
            int bufferedBytes = BytesForMs(110); // 21,120 bytes
            int targetBytes = BytesForMs(45);    // 8,640 bytes

            int bytesToTrim = AudioBufferPolicy.CalculateBytesToTrim(bufferedBytes);
            int remainingBytes = bufferedBytes - bytesToTrim;

            Assert.True(bytesToTrim > 0);
            Assert.Equal(0, bytesToTrim % AudioBufferPolicy.FrameBytes);
            Assert.Equal(bufferedBytes - targetBytes, bytesToTrim);
            Assert.Equal(targetBytes, remainingBytes);
            Assert.True(remainingBytes > 0);
        }

        [Fact]
        public void CalculateBytesToTrim_JustAbove90MsAndUnaligned_RemainsFrameAlignedAndPreservesTarget()
        {
            int bufferedBytes = BytesForMs(110) + 3; // 21,123 bytes (not 4-byte aligned)

            int bytesToTrim = AudioBufferPolicy.CalculateBytesToTrim(bufferedBytes);
            int remainingBytes = bufferedBytes - bytesToTrim;

            Assert.True(bytesToTrim > 0);
            Assert.Equal(0, bytesToTrim % AudioBufferPolicy.FrameBytes);
            Assert.InRange(remainingBytes, BytesForMs(45), BytesForMs(45) + AudioBufferPolicy.FrameBytes - 1);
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
