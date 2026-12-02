using System;
using System.Threading;
using System.Threading.Tasks;
using Suryacast.Core.Rendering;
using Xunit;

namespace Suryacast.Core.Tests
{
    public class VideoFrameSlotTests
    {
        private sealed class TrackedFrame : IDisposable
        {
            private int _disposed;

            public int Sequence { get; }
            public int DisposeCount => Volatile.Read(ref _disposed);
            public bool IsDisposed => DisposeCount > 0;

            public TrackedFrame(int sequence)
            {
                Sequence = sequence;
            }

            public void Dispose()
            {
                Interlocked.Increment(ref _disposed);
            }
        }

        [Fact]
        public void LatestFrameSlot_FeedAndTryTakeLatest_ReturnsLatestAndTracksDroppedCount()
        {
            using var slot = new LatestFrameSlot<TrackedFrame>();

            var f1 = new TrackedFrame(1);
            var f2 = new TrackedFrame(2);
            var f3 = new TrackedFrame(3);

            Assert.False(slot.HasPending);
            Assert.True(slot.Feed(f1));
            Assert.True(slot.HasPending);
            Assert.Equal(0, slot.DroppedCount);

            Assert.False(slot.Feed(f2));
            Assert.Equal(1, slot.DroppedCount);

            Assert.False(slot.Feed(f3));
            Assert.Equal(2, slot.DroppedCount);
            Assert.Equal(3, slot.FedCount);

            Assert.True(slot.TryTakeLatest(out var taken));
            Assert.NotNull(taken);
            Assert.Equal(3, taken!.Sequence);
            Assert.False(slot.HasPending);
            Assert.False(taken.IsDisposed);
            taken.Dispose();

            Assert.False(slot.TryTakeLatest(out var empty));
            Assert.Null(empty);
        }

        [Fact]
        public void LatestFrameSlot_OverwrittenAndClearedFrames_AreDisposedWithoutLeaks()
        {
            var slot = new LatestFrameSlot<TrackedFrame>();

            var f1 = new TrackedFrame(1);
            var f2 = new TrackedFrame(2);
            var f3 = new TrackedFrame(3);

            slot.Feed(f1);
            slot.Feed(f2);
            slot.Feed(f3);

            Assert.Equal(1, f1.DisposeCount);
            Assert.Equal(1, f2.DisposeCount);
            Assert.Equal(0, f3.DisposeCount);

            Assert.True(slot.TryTakeLatest(out var taken));
            Assert.Same(f3, taken);
            Assert.Equal(0, f3.DisposeCount);
            taken!.Dispose();
            Assert.Equal(1, f3.DisposeCount);

            var f4 = new TrackedFrame(4);
            Assert.True(slot.Feed(f4));
            slot.Clear();
            Assert.False(slot.HasPending);
            Assert.Equal(1, f4.DisposeCount);

            slot.Dispose();
            var f5 = new TrackedFrame(5);
            Assert.False(slot.Feed(f5));
            Assert.Equal(1, f5.DisposeCount);
        }

        [Fact]
        public async Task LatestFrameSlot_ConcurrentProducerConsumer_PreservesOrderAndZeroLeaks()
        {
            const int totalFrames = 1000;
            using var slot = new LatestFrameSlot<TrackedFrame>();
            var frames = new TrackedFrame[totalFrames];
            for (int i = 0; i < totalFrames; i++)
            {
                frames[i] = new TrackedFrame(i + 1);
            }

            long takenCount = 0;
            int lastSeq = 0;
            bool producerDone = false;

            var consumer = Task.Run(() =>
            {
                while (!Volatile.Read(ref producerDone) || slot.HasPending)
                {
                    if (slot.TryTakeLatest(out var frame) && frame != null)
                    {
                        Assert.True(frame.Sequence > lastSeq, $"Out-of-order frame {frame.Sequence} after {lastSeq}");
                        lastSeq = frame.Sequence;
                        takenCount++;
                        frame.Dispose();
                    }
                    else
                    {
                        Thread.Yield();
                    }
                }
            });

            var producer = Task.Run(() =>
            {
                for (int i = 0; i < totalFrames; i++)
                {
                    slot.Feed(frames[i]);
                    if ((i & 7) == 0) Thread.Yield();
                }
                Volatile.Write(ref producerDone, true);
            });

            await Task.WhenAll(producer, consumer);

            Assert.Equal(totalFrames, slot.FedCount);
            Assert.Equal(totalFrames, takenCount + slot.DroppedCount);
            foreach (var frame in frames)
            {
                Assert.Equal(1, frame.DisposeCount);
            }
        }

        [Fact]
        public void DecodedYuvFrame_RentAndDispose_AllocatesExpectedPlanesAndMetadata()
        {
            using (var nv12 = DecodedYuvFrame.Rent(1920, 1080, YuvPixelFormat.Nv12, YuvColorSpace.Bt709, isFullRange: true))
            {
                Assert.Equal(1920, nv12.Width);
                Assert.Equal(1080, nv12.Height);
                Assert.Equal(YuvPixelFormat.Nv12, nv12.PixelFormat);
                Assert.Equal(YuvColorSpace.Bt709, nv12.ColorSpace);
                Assert.True(nv12.IsFullRange);
                Assert.Equal(1920, nv12.YStride);
                Assert.Equal(1920, nv12.UVStride);
                Assert.Equal(1920 * 1080, nv12.YPlaneLength);
                Assert.Equal(1920 * 540, nv12.UPlaneLength);
                Assert.Equal(0, nv12.VPlaneLength);
                Assert.True(nv12.YPlane.Length >= nv12.YPlaneLength);
                Assert.True(nv12.UPlane.Length >= nv12.UPlaneLength);
                Assert.Null(nv12.VPlane);

                nv12.Dispose();
                nv12.Dispose(); // idempotent
            }

            using (var yuv420 = DecodedYuvFrame.Rent(1281, 721, YuvPixelFormat.Yuv420P, YuvColorSpace.Bt601, isFullRange: false))
            {
                Assert.Equal(1281, yuv420.Width);
                Assert.Equal(721, yuv420.Height);
                Assert.Equal(YuvPixelFormat.Yuv420P, yuv420.PixelFormat);
                Assert.Equal(YuvColorSpace.Bt601, yuv420.ColorSpace);
                Assert.False(yuv420.IsFullRange);
                Assert.Equal(1281, yuv420.YStride);
                Assert.Equal(641, yuv420.UVStride);
                Assert.Equal(1281 * 721, yuv420.YPlaneLength);
                Assert.Equal(641 * 361, yuv420.UPlaneLength);
                Assert.Equal(641 * 361, yuv420.VPlaneLength);
                Assert.NotNull(yuv420.VPlane);
                Assert.True(yuv420.VPlane!.Length >= yuv420.VPlaneLength);
            }
        }

        [Fact]
        public void LatestFrameSlot_WithDecodedYuvFrame_DropsStaleDecodedFrameCleanly()
        {
            using var slot = new LatestFrameSlot<DecodedYuvFrame>();
            var first = DecodedYuvFrame.Rent(64, 64, YuvPixelFormat.Nv12, YuvColorSpace.Bt709, isFullRange: false);
            var second = DecodedYuvFrame.Rent(128, 128, YuvPixelFormat.Yuv420P, YuvColorSpace.Bt709, isFullRange: true);

            Assert.True(slot.Feed(first));
            Assert.False(slot.Feed(second));
            Assert.Equal(1, slot.DroppedCount);

            Assert.True(slot.TryTakeLatest(out var latest));
            Assert.Same(second, latest);
            Assert.Equal(128, latest!.Width);
            latest.Dispose();
        }

        [Fact]
        public void AnnexBHelper_DetectsH264AndHevcSyncFramesAndIgnoresInterFrames()
        {
            // H.264 SPS (nalType 7 = 0x67) and IDR (nalType 5 = 0x65) vs non-IDR P-frame (nalType 1 = 0x41)
            byte[] h264SpsIdr = { 0x00, 0x00, 0x00, 0x01, 0x67, 0x64, 0x00, 0x28 };
            byte[] h264Idr3Byte = { 0x00, 0x00, 0x01, 0x65, 0x88, 0x84 };
            byte[] h264PFrame = { 0x00, 0x00, 0x00, 0x01, 0x41, 0x9A, 0x22 };

            Assert.True(AnnexBHelper.ContainsSyncFrame(h264SpsIdr, isHevc: false));
            Assert.True(AnnexBHelper.ContainsSyncFrame(h264Idr3Byte, isHevc: false));
            Assert.False(AnnexBHelper.ContainsSyncFrame(h264PFrame, isHevc: false));

            // HEVC VPS (nalType 32 -> 0x40), IDR_W_RADL (nalType 19 -> 0x26), TRAIL_R P-frame (nalType 1 -> 0x02)
            byte[] hevcVps = { 0x00, 0x00, 0x00, 0x01, 0x40, 0x01, 0x0C };
            byte[] hevcIdr = { 0x00, 0x00, 0x01, 0x26, 0x01, 0xAF };
            byte[] hevcTrail = { 0x00, 0x00, 0x00, 0x01, 0x02, 0x01, 0xD0 };

            Assert.True(AnnexBHelper.ContainsSyncFrame(hevcVps, isHevc: true));
            Assert.True(AnnexBHelper.ContainsSyncFrame(hevcIdr, isHevc: true));
            Assert.False(AnnexBHelper.ContainsSyncFrame(hevcTrail, isHevc: true));
        }
    }
}
