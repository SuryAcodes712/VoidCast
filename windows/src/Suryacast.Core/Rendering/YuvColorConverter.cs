using System;

namespace Suryacast.Core.Rendering
{
    /// <summary>
    /// Converts planar YUV420P and semi-planar NV12 frames into packed BGRA32 buffers
    /// matching ITU-R BT.709 / BT.601 and Full / Limited range semantics for CPU fallback rendering.
    /// </summary>
    public static class YuvColorConverter
    {
        public static void ConvertToBgra32(DecodedYuvFrame frame, byte[] dstBuffer, int dstStride)
        {
            if (frame == null) throw new ArgumentNullException(nameof(frame));
            if (dstBuffer == null) throw new ArgumentNullException(nameof(dstBuffer));
            if (dstStride < frame.Width * 4) throw new ArgumentOutOfRangeException(nameof(dstStride));

            long requiredBytes = (long)(frame.Height - 1) * dstStride + (long)frame.Width * 4;
            if (dstBuffer.Length < requiredBytes)
            {
                throw new ArgumentException("Destination buffer is smaller than required image dimensions.", nameof(dstBuffer));
            }

            unsafe
            {
                fixed (byte* pDst = dstBuffer)
                {
                    ConvertToBgra32(frame, (IntPtr)pDst, dstStride);
                }
            }
        }

        public static unsafe void ConvertToBgra32(DecodedYuvFrame frame, IntPtr dstBuffer, int dstStride)
        {
            if (frame == null) throw new ArgumentNullException(nameof(frame));
            if (dstBuffer == IntPtr.Zero) throw new ArgumentNullException(nameof(dstBuffer));
            if (dstStride < frame.Width * 4) throw new ArgumentOutOfRangeException(nameof(dstStride));

            int width = frame.Width;
            int height = frame.Height;
            int yStride = frame.YStride;
            int uvStride = frame.UVStride;
            int chromaHeight = (height + 1) / 2;
            bool isNv12 = frame.PixelFormat == YuvPixelFormat.Nv12;

            if (frame.YPlane.Length < (long)(height - 1) * yStride + width) return;
            if (isNv12)
            {
                int maxUvIndex = (chromaHeight - 1) * uvStride + (((width - 1) >> 1) << 1) + 1;
                if (frame.UPlane.Length <= maxUvIndex) return;
            }
            else
            {
                if (frame.VPlane == null) return;
                int maxChromaIndex = (chromaHeight - 1) * uvStride + ((width - 1) >> 1);
                if (frame.UPlane.Length <= maxChromaIndex || frame.VPlane.Length <= maxChromaIndex) return;
            }

            SelectCoefficients(
                frame.ColorSpace,
                frame.IsFullRange,
                out int yOffset,
                out int yScale,
                out int rv,
                out int gu,
                out int gv,
                out int bu);

            byte* pDstBase = (byte*)dstBuffer;

            fixed (byte* pYBase = frame.YPlane)
            fixed (byte* pUBase = frame.UPlane)
            fixed (byte* pVBase = frame.VPlane)
            {
                for (int row = 0; row < height; row++)
                {
                    byte* pYRow = pYBase + (long)row * yStride;
                    int cy = row >> 1;
                    if (cy >= chromaHeight) cy = chromaHeight - 1;
                    byte* pURow = pUBase + (long)cy * uvStride;
                    byte* pVRow = isNv12 ? null : pVBase + (long)cy * uvStride;
                    byte* pDstRow = pDstBase + (long)row * dstStride;

                    for (int col = 0; col < width; col++)
                    {
                        int yVal = pYRow[col] - yOffset;
                        if (yVal < 0) yVal = 0;
                        int yScaled = yVal * yScale;

                        int cx = col >> 1;
                        int uDiff;
                        int vDiff;
                        if (isNv12)
                        {
                            int uvIdx = cx << 1;
                            uDiff = pURow[uvIdx] - 128;
                            vDiff = pURow[uvIdx + 1] - 128;
                        }
                        else
                        {
                            uDiff = pURow[cx] - 128;
                            vDiff = pVRow![cx] - 128;
                        }

                        int r = (yScaled + rv * vDiff + 32768) >> 16;
                        int g = (yScaled - gu * uDiff - gv * vDiff + 32768) >> 16;
                        int b = (yScaled + bu * uDiff + 32768) >> 16;

                        byte* pOut = pDstRow + (col << 2);
                        pOut[0] = ClampToByte(b);
                        pOut[1] = ClampToByte(g);
                        pOut[2] = ClampToByte(r);
                        pOut[3] = 255;
                    }
                }
            }
        }

        private static void SelectCoefficients(
            YuvColorSpace colorSpace,
            bool isFullRange,
            out int yOffset,
            out int yScale,
            out int rv,
            out int gu,
            out int gv,
            out int bu)
        {
            if (isFullRange)
            {
                yOffset = 0;
                yScale = 65536;
                if (colorSpace == YuvColorSpace.Bt709)
                {
                    rv = 103206; // 1.5748 * 65536
                    gu = 12276;  // 0.187324 * 65536
                    gv = 30679;  // 0.468124 * 65536
                    bu = 121609; // 1.8556 * 65536
                }
                else
                {
                    rv = 91881;  // 1.402 * 65536
                    gu = 22553;  // 0.344136 * 65536
                    gv = 46802;  // 0.714136 * 65536
                    bu = 116130; // 1.772 * 65536
                }
            }
            else
            {
                yOffset = 16;
                yScale = 76309; // (255 / 219) * 65536
                if (colorSpace == YuvColorSpace.Bt709)
                {
                    rv = 117489; // 1.5748 * (255 / 224) * 65536
                    gu = 13975;  // 0.187324 * (255 / 224) * 65536
                    gv = 34925;  // 0.468124 * (255 / 224) * 65536
                    bu = 138438; // 1.8556 * (255 / 224) * 65536
                }
                else
                {
                    rv = 104597; // 1.402 * (255 / 224) * 65536
                    gu = 25674;  // 0.344136 * (255 / 224) * 65536
                    gv = 53279;  // 0.714136 * (255 / 224) * 65536
                    bu = 132201; // 1.772 * (255 / 224) * 65536
                }
            }
        }

        private static byte ClampToByte(int value)
        {
            if (value <= 0) return 0;
            if (value >= 255) return 255;
            return (byte)value;
        }
    }
}
