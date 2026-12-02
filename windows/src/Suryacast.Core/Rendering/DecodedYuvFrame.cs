using System;
using System.Buffers;
using System.Threading;

namespace Suryacast.Core.Rendering
{
    public enum YuvPixelFormat
    {
        Yuv420P = 0,
        Nv12 = 1
    }

    public enum YuvColorSpace
    {
        Bt709 = 0,
        Bt601 = 1
    }

    /// <summary>
    /// Holds planar (YUV420P) or semi-planar (NV12) decoded video planes backed by
    /// <see cref="ArrayPool{T}.Shared"/> buffers and associated color metadata.
    /// </summary>
    public sealed class DecodedYuvFrame : IDisposable
    {
        private readonly bool _returnToPool;
        private int _disposed;

        public int Width { get; }
        public int Height { get; }
        public YuvPixelFormat PixelFormat { get; }
        public YuvColorSpace ColorSpace { get; }
        public bool IsFullRange { get; }
        public byte[] YPlane { get; }
        public byte[] UPlane { get; }
        public byte[]? VPlane { get; }
        public int YStride { get; }
        public int UVStride { get; }
        public int YPlaneLength { get; }
        public int UPlaneLength { get; }
        public int VPlaneLength { get; }

        public DecodedYuvFrame(
            int width,
            int height,
            YuvPixelFormat pixelFormat,
            YuvColorSpace colorSpace,
            bool isFullRange,
            byte[] yPlane,
            byte[] uPlane,
            byte[]? vPlane,
            int yStride,
            int uvStride,
            int yPlaneLength,
            int uPlaneLength,
            int vPlaneLength,
            bool returnToPool = false)
        {
            if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
            if (yStride < width) throw new ArgumentOutOfRangeException(nameof(yStride));

            Width = width;
            Height = height;
            PixelFormat = pixelFormat;
            ColorSpace = colorSpace;
            IsFullRange = isFullRange;
            YPlane = yPlane ?? throw new ArgumentNullException(nameof(yPlane));
            UPlane = uPlane ?? throw new ArgumentNullException(nameof(uPlane));
            VPlane = vPlane;
            YStride = yStride;
            UVStride = uvStride;
            YPlaneLength = yPlaneLength;
            UPlaneLength = uPlaneLength;
            VPlaneLength = vPlaneLength;
            _returnToPool = returnToPool;
        }

        public static DecodedYuvFrame Rent(
            int width,
            int height,
            YuvPixelFormat pixelFormat,
            YuvColorSpace colorSpace,
            bool isFullRange)
        {
            if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));

            int chromaHeight = (height + 1) / 2;
            int yStride = width;
            int uvStride = pixelFormat == YuvPixelFormat.Nv12
                ? ((width + 1) / 2) * 2
                : (width + 1) / 2;

            int yLen = yStride * height;
            int uLen = uvStride * chromaHeight;
            int vLen = pixelFormat == YuvPixelFormat.Yuv420P ? uvStride * chromaHeight : 0;

            byte[]? yPlane = null;
            byte[]? uPlane = null;
            byte[]? vPlane = null;

            try
            {
                yPlane = ArrayPool<byte>.Shared.Rent(yLen);
                uPlane = ArrayPool<byte>.Shared.Rent(uLen);
                if (vLen > 0)
                {
                    vPlane = ArrayPool<byte>.Shared.Rent(vLen);
                }

                return new DecodedYuvFrame(
                    width,
                    height,
                    pixelFormat,
                    colorSpace,
                    isFullRange,
                    yPlane,
                    uPlane,
                    vPlane,
                    yStride,
                    uvStride,
                    yLen,
                    uLen,
                    vLen,
                    returnToPool: true);
            }
            catch
            {
                if (yPlane != null) ArrayPool<byte>.Shared.Return(yPlane);
                if (uPlane != null) ArrayPool<byte>.Shared.Return(uPlane);
                if (vPlane != null) ArrayPool<byte>.Shared.Return(vPlane);
                throw;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            if (_returnToPool)
            {
                if (YPlane.Length > 0) ArrayPool<byte>.Shared.Return(YPlane);
                if (UPlane.Length > 0) ArrayPool<byte>.Shared.Return(UPlane);
                if (VPlane != null && VPlane.Length > 0) ArrayPool<byte>.Shared.Return(VPlane);
            }
        }
    }
}
