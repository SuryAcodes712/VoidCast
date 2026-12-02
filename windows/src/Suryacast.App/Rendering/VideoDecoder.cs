using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using FFmpeg.AutoGen;
using Suryacast.Core.Rendering;

namespace Suryacast.App.Rendering
{
    public unsafe class VideoDecoder : IDisposable
    {
        private const int AvCodecHwConfigMethodHwDeviceCtx = 1;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetDllDirectory(string lpPathName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibrary(string lpFileName);

        public static bool IsInitialized { get; private set; }

        private readonly struct VideoPacket
        {
            public byte[] Data { get; }
            public int Length { get; }
            public bool IsHevc { get; }

            public VideoPacket(byte[] data, int length, bool isHevc)
            {
                Data = data;
                Length = length;
                IsHevc = isHevc;
            }
        }

        // Ordered packet queue: never drops inter-frames mid-GOP; only fast-forwards to a
        // fresh sync frame when a backlog builds so reference prediction stays intact.
        private readonly Queue<VideoPacket> _packetQueue = new Queue<VideoPacket>();
        private readonly object _queueLock = new object();

        private Thread? _decodeThread;
        private volatile bool _isRunning = false;

        private AVCodec* _codec;
        private AVCodecContext* _codecCtx;
        private AVBufferRef* _hwDeviceCtx;
        private AVCodecContext_get_format? _getFormatCallback;
        private AVPacket* _packet;
        private AVFrame* _frame;
        private AVFrame* _swStagingFrame;
        private SwsContext* _swsCtx;

        private byte* _convertedFrameBuffer;
        private int _convertedFrameBufferSize;
        private int _lastWidth = 0;
        private int _lastHeight = 0;
        private AVPixelFormat _lastPixelFormat = AVPixelFormat.AV_PIX_FMT_NONE;

        private AVCodecID _currentCodecId = AVCodecID.AV_CODEC_ID_NONE;
        private readonly object _lock = new object();

        public bool IsHardwareAccelerated { get; private set; }

        public delegate void FrameDecodedHandler(IntPtr bgraBuffer, int width, int height, int stride);
        public event FrameDecodedHandler? OnFrameDecoded;
        public event Action<DecodedYuvFrame>? OnYuvFrameDecoded;
        public event Action? OnKeyframeNeeded;

        static VideoDecoder()
        {
            InitializeNativeLibraries();
        }

        public static void InitializeNativeLibraries()
        {
            if (IsInitialized) return;

            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                SetDllDirectory(baseDir);
                ffmpeg.RootPath = baseDir;

                // Pre-load in strict dependency order so Windows can resolve imports
                string[] libs = new[]
                {
                    "zlib.dll",
                    "libx264-164.dll",
                    "avutil-59.dll",
                    "swresample-5.dll",
                    "swscale-8.dll",
                    "avcodec-61.dll"
                };

                foreach (var lib in libs)
                {
                    string path = Path.Combine(baseDir, lib);
                    if (File.Exists(path))
                    {
                        LoadLibrary(path);
                    }
                }

                IsInitialized = true;
            }
            catch
            {
                IsInitialized = false;
            }
        }

        public VideoDecoder()
        {
            if (!IsInitialized)
            {
                InitializeNativeLibraries();
            }

            try
            {
                if (IsInitialized)
                {
                    _packet = ffmpeg.av_packet_alloc();
                    _frame = ffmpeg.av_frame_alloc();
                    _swStagingFrame = ffmpeg.av_frame_alloc();
                    if (_packet == null || _frame == null || _swStagingFrame == null)
                    {
                        FreeReusableFrames();
                        IsInitialized = false;
                        return;
                    }

                    _isRunning = true;
                    _decodeThread = new Thread(DecodeWorkerLoop)
                    {
                        Name = "Suryacast-VideoDecoder",
                        IsBackground = true,
                        Priority = ThreadPriority.AboveNormal
                    };
                    _decodeThread.Start();
                }
            }
            catch (Exception)
            {
                FreeReusableFrames();
                IsInitialized = false;
            }
        }

        public void FeedData(byte[] data, int length, bool isHevc)
        {
            if (!IsInitialized || data == null || length <= 0 || length > data.Length || !_isRunning)
            {
                return;
            }

            // Pad with 64 zero bytes to satisfy FFmpeg SIMD over-read safety without altering packet size
            byte[] paddedData = ArrayPool<byte>.Shared.Rent(length + 64);
            Buffer.BlockCopy(data, 0, paddedData, 0, length);
            Array.Clear(paddedData, length, 64);

            bool isSyncFrame = AnnexBHelper.ContainsSyncFrame(data.AsSpan(0, length), isHevc);
            bool shouldRequestKeyframe = false;
            bool rejected = false;

            lock (_queueLock)
            {
                if (!_isRunning)
                {
                    rejected = true;
                }
                else
                {
                    if (isSyncFrame && _packetQueue.Count >= 2)
                    {
                        while (_packetQueue.Count > 0)
                        {
                            var stale = _packetQueue.Dequeue();
                            if (stale.Data.Length > 0)
                            {
                                ArrayPool<byte>.Shared.Return(stale.Data);
                            }
                        }
                    }
                    else if (_packetQueue.Count >= 4)
                    {
                        shouldRequestKeyframe = true;
                    }

                    _packetQueue.Enqueue(new VideoPacket(paddedData, length, isHevc));
                    Monitor.Pulse(_queueLock);
                }
            }

            if (rejected)
            {
                ArrayPool<byte>.Shared.Return(paddedData);
                return;
            }

            if (shouldRequestKeyframe)
            {
                OnKeyframeNeeded?.Invoke();
            }
        }

        public void FeedData(byte[] data, bool isHevc)
        {
            if (data != null) FeedData(data, data.Length, isHevc);
        }

        private void DecodeWorkerLoop()
        {
            while (_isRunning)
            {
                VideoPacket packet = default;
                bool hasPacket = false;

                lock (_queueLock)
                {
                    while (_isRunning && _packetQueue.Count == 0)
                    {
                        Monitor.Wait(_queueLock, 50);
                    }

                    if (_isRunning && _packetQueue.Count > 0)
                    {
                        packet = _packetQueue.Dequeue();
                        hasPacket = true;
                    }
                }

                if (!hasPacket)
                {
                    continue;
                }

                try
                {
                    DecodeInternal(packet.Data, packet.Length, packet.IsHevc);
                }
                catch { }
                finally
                {
                    if (packet.Data != null && packet.Data.Length > 0)
                    {
                        ArrayPool<byte>.Shared.Return(packet.Data);
                    }
                }
            }
        }

        private void DecodeInternal(byte[] data, int length, bool isHevc)
        {
            if (_packet == null || _frame == null) return;

            lock (_lock)
            {
                try
                {
                    var targetCodecId = isHevc ? AVCodecID.AV_CODEC_ID_HEVC : AVCodecID.AV_CODEC_ID_H264;
                    if (_currentCodecId != targetCodecId || _codecCtx == null)
                    {
                        InitializeCodec(targetCodecId);
                    }

                    if (_codecCtx == null) return;

                    fixed (byte* pData = data)
                    {
                        _packet->data = pData;
                        _packet->size = length; // Exact payload length (without trailing zeros)
                        _packet->pts = ffmpeg.AV_NOPTS_VALUE;
                        _packet->dts = ffmpeg.AV_NOPTS_VALUE;

                        DecodePacket(_packet);

                        ffmpeg.av_packet_unref(_packet);
                        _packet->data = null;
                        _packet->size = 0;
                    }
                }
                catch { }
            }
        }

        private void InitializeCodec(AVCodecID codecId)
        {
            CleanupCodec();

            try
            {
                _codec = ffmpeg.avcodec_find_decoder(codecId);
                if (_codec == null) return;

                if (TryInitializeD3D11HardwareCodec(_codec, codecId))
                {
                    return;
                }

                // Fallback: slice-threaded low-delay software decode (zero frame pipeline delay across cores)
                _codecCtx = ffmpeg.avcodec_alloc_context3(_codec);
                if (_codecCtx == null) return;

                _codecCtx->thread_type = ffmpeg.FF_THREAD_SLICE;
                _codecCtx->thread_count = Math.Clamp(Environment.ProcessorCount, 1, 4);
                _codecCtx->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;
                _codecCtx->flags2 |= ffmpeg.AV_CODEC_FLAG2_FAST;

                if (ffmpeg.avcodec_open2(_codecCtx, _codec, null) < 0)
                {
                    CleanupCodec();
                    return;
                }

                IsHardwareAccelerated = false;
                _currentCodecId = codecId;
            }
            catch
            {
                CleanupCodec();
            }
        }

        private bool TryInitializeD3D11HardwareCodec(AVCodec* codec, AVCodecID codecId)
        {
            if (!SupportsD3D11HwAccel(codec))
            {
                return false;
            }

            AVBufferRef* hwDeviceCtx = null;
            if (ffmpeg.av_hwdevice_ctx_create(&hwDeviceCtx, AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA, null, null, 0) < 0 ||
                hwDeviceCtx == null)
            {
                return false;
            }

            _hwDeviceCtx = hwDeviceCtx;
            _codecCtx = ffmpeg.avcodec_alloc_context3(codec);
            if (_codecCtx == null)
            {
                CleanupCodec();
                return false;
            }

            _codecCtx->hw_device_ctx = ffmpeg.av_buffer_ref(_hwDeviceCtx);
            if (_codecCtx->hw_device_ctx == null)
            {
                CleanupCodec();
                return false;
            }

            _getFormatCallback ??= SelectD3D11PixelFormat;
            _codecCtx->get_format = _getFormatCallback;
            _codecCtx->thread_count = 1;
            _codecCtx->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;
            _codecCtx->flags2 |= ffmpeg.AV_CODEC_FLAG2_FAST;

            if (ffmpeg.avcodec_open2(_codecCtx, codec, null) < 0)
            {
                CleanupCodec();
                return false;
            }

            IsHardwareAccelerated = true;
            _currentCodecId = codecId;
            return true;
        }

        private static bool SupportsD3D11HwAccel(AVCodec* codec)
        {
            for (int i = 0; ; i++)
            {
                AVCodecHWConfig* config = ffmpeg.avcodec_get_hw_config(codec, i);
                if (config == null)
                {
                    return false;
                }

                if (config->device_type == AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA &&
                    config->pix_fmt == AVPixelFormat.AV_PIX_FMT_D3D11 &&
                    (config->methods & AvCodecHwConfigMethodHwDeviceCtx) != 0)
                {
                    return true;
                }
            }
        }

        private static AVPixelFormat SelectD3D11PixelFormat(AVCodecContext* ctx, AVPixelFormat* pixFmts)
        {
            if (pixFmts == null) return AVPixelFormat.AV_PIX_FMT_NONE;

            for (AVPixelFormat* p = pixFmts; *p != AVPixelFormat.AV_PIX_FMT_NONE; p++)
            {
                if (*p == AVPixelFormat.AV_PIX_FMT_D3D11)
                {
                    return AVPixelFormat.AV_PIX_FMT_D3D11;
                }
            }

            return ffmpeg.avcodec_default_get_format(ctx, pixFmts);
        }

        private void DecodePacket(AVPacket* pkt)
        {
            if (_codecCtx == null || _frame == null) return;

            int sendRet = ffmpeg.avcodec_send_packet(_codecCtx, pkt);
            if (sendRet < 0 && sendRet != ffmpeg.AVERROR(ffmpeg.EAGAIN))
            {
                OnKeyframeNeeded?.Invoke();
                return;
            }

            ReceiveAvailableFrames();

            if (sendRet == ffmpeg.AVERROR(ffmpeg.EAGAIN))
            {
                int retryRet = ffmpeg.avcodec_send_packet(_codecCtx, pkt);
                if (retryRet < 0 && retryRet != ffmpeg.AVERROR(ffmpeg.EAGAIN))
                {
                    OnKeyframeNeeded?.Invoke();
                    return;
                }

                ReceiveAvailableFrames();
            }
        }

        private void ReceiveAvailableFrames()
        {
            while (true)
            {
                int receiveRet = ffmpeg.avcodec_receive_frame(_codecCtx, _frame);
                if (receiveRet == ffmpeg.AVERROR(ffmpeg.EAGAIN) || receiveRet == ffmpeg.AVERROR_EOF || receiveRet < 0)
                {
                    break;
                }

                try
                {
                    ProcessDecodedFrame(_frame);
                }
                finally
                {
                    ffmpeg.av_frame_unref(_frame);
                }
            }
        }

        private void ProcessDecodedFrame(AVFrame* frame)
        {
            int width = frame->width;
            int height = frame->height;
            if (width <= 0 || height <= 0) return;

            var yuvHandler = OnYuvFrameDecoded;
            var bgraHandler = OnFrameDecoded;
            if (yuvHandler == null && bgraHandler == null) return;

            AVFrame* sourceFrame = frame;
            bool transferredFromHw = false;
            AVColorSpace avColorSpace = frame->colorspace;
            AVColorRange avColorRange = frame->color_range;

            if ((AVPixelFormat)frame->format == AVPixelFormat.AV_PIX_FMT_D3D11)
            {
                if (_swStagingFrame == null) return;

                ffmpeg.av_frame_unref(_swStagingFrame);
                if (ffmpeg.av_hwframe_transfer_data(_swStagingFrame, frame, 0) < 0)
                {
                    ffmpeg.av_frame_unref(_swStagingFrame);
                    OnKeyframeNeeded?.Invoke();
                    return;
                }

                sourceFrame = _swStagingFrame;
                transferredFromHw = true;
                if (avColorSpace == AVColorSpace.AVCOL_SPC_UNSPECIFIED)
                {
                    avColorSpace = sourceFrame->colorspace;
                }
                if (avColorRange == AVColorRange.AVCOL_RANGE_UNSPECIFIED)
                {
                    avColorRange = sourceFrame->color_range;
                }
            }

            try
            {
                var swFormat = (AVPixelFormat)sourceFrame->format;

                if (yuvHandler != null)
                {
                    EmitYuvFrame(yuvHandler, sourceFrame, width, height, swFormat, avColorSpace, avColorRange);
                }

                if (bgraHandler != null)
                {
                    EmitBgraFrame(bgraHandler, sourceFrame, width, height, swFormat);
                }
            }
            finally
            {
                if (transferredFromHw)
                {
                    ffmpeg.av_frame_unref(_swStagingFrame);
                }
            }
        }

        private static void EmitYuvFrame(
            Action<DecodedYuvFrame> handler,
            AVFrame* sourceFrame,
            int width,
            int height,
            AVPixelFormat format,
            AVColorSpace avColorSpace,
            AVColorRange avColorRange)
        {
            YuvPixelFormat pixelFormat;
            if (format == AVPixelFormat.AV_PIX_FMT_NV12)
            {
                pixelFormat = YuvPixelFormat.Nv12;
            }
            else if (format == AVPixelFormat.AV_PIX_FMT_YUV420P || format == AVPixelFormat.AV_PIX_FMT_YUVJ420P)
            {
                pixelFormat = YuvPixelFormat.Yuv420P;
            }
            else
            {
                return;
            }

            YuvColorSpace colorSpace = ResolveColorSpace(avColorSpace, width, height);
            bool isFullRange = avColorRange == AVColorRange.AVCOL_RANGE_JPEG || format == AVPixelFormat.AV_PIX_FMT_YUVJ420P;

            var yuvFrame = DecodedYuvFrame.Rent(width, height, pixelFormat, colorSpace, isFullRange);
            try
            {
                int chromaHeight = (height + 1) / 2;
                CopyPlane(sourceFrame->data[0], sourceFrame->linesize[0], yuvFrame.YPlane, yuvFrame.YStride, width, height);

                if (pixelFormat == YuvPixelFormat.Nv12)
                {
                    int uvRowBytes = ((width + 1) / 2) * 2;
                    CopyPlane(sourceFrame->data[1], sourceFrame->linesize[1], yuvFrame.UPlane, yuvFrame.UVStride, uvRowBytes, chromaHeight);
                }
                else
                {
                    int chromaRowBytes = (width + 1) / 2;
                    CopyPlane(sourceFrame->data[1], sourceFrame->linesize[1], yuvFrame.UPlane, yuvFrame.UVStride, chromaRowBytes, chromaHeight);
                    CopyPlane(sourceFrame->data[2], sourceFrame->linesize[2], yuvFrame.VPlane!, yuvFrame.UVStride, chromaRowBytes, chromaHeight);
                }

                handler(yuvFrame);
            }
            catch
            {
                yuvFrame.Dispose();
                throw;
            }
        }

        private static YuvColorSpace ResolveColorSpace(AVColorSpace avColorSpace, int width, int height)
        {
            return avColorSpace switch
            {
                AVColorSpace.AVCOL_SPC_BT709 => YuvColorSpace.Bt709,
                AVColorSpace.AVCOL_SPC_BT470BG or
                AVColorSpace.AVCOL_SPC_SMPTE170M or
                AVColorSpace.AVCOL_SPC_FCC or
                AVColorSpace.AVCOL_SPC_SMPTE240M => YuvColorSpace.Bt601,
                _ => (width >= 1280 || height >= 720) ? YuvColorSpace.Bt709 : YuvColorSpace.Bt601
            };
        }

        private static void CopyPlane(byte* src, int srcStride, byte[] dst, int dstStride, int rowBytes, int rows)
        {
            if (src == null || rows <= 0 || rowBytes <= 0) return;

            fixed (byte* pDst = dst)
            {
                if (srcStride == dstStride && srcStride == rowBytes)
                {
                    long totalBytes = (long)rowBytes * rows;
                    Buffer.MemoryCopy(src, pDst, totalBytes, totalBytes);
                    return;
                }

                int copyBytes = Math.Min(rowBytes, Math.Abs(srcStride));
                for (int y = 0; y < rows; y++)
                {
                    Buffer.MemoryCopy(src + (long)y * srcStride, pDst + (long)y * dstStride, dstStride, copyBytes);
                }
            }
        }

        private void EmitBgraFrame(
            FrameDecodedHandler handler,
            AVFrame* sourceFrame,
            int width,
            int height,
            AVPixelFormat format)
        {
            if (_swsCtx == null || _lastWidth != width || _lastHeight != height || _lastPixelFormat != format)
            {
                if (_swsCtx != null)
                {
                    ffmpeg.sws_freeContext(_swsCtx);
                }

                _swsCtx = ffmpeg.sws_getContext(
                    width,
                    height,
                    format,
                    width,
                    height,
                    AVPixelFormat.AV_PIX_FMT_BGRA,
                    ffmpeg.SWS_FAST_BILINEAR,
                    null,
                    null,
                    null
                );

                int bufferSize = ffmpeg.av_image_get_buffer_size(AVPixelFormat.AV_PIX_FMT_BGRA, width, height, 4);
                if (bufferSize > _convertedFrameBufferSize)
                {
                    if (_convertedFrameBuffer != null)
                    {
                        ffmpeg.av_free(_convertedFrameBuffer);
                    }
                    _convertedFrameBuffer = (byte*)ffmpeg.av_malloc((ulong)bufferSize);
                    _convertedFrameBufferSize = bufferSize;
                }

                _lastWidth = width;
                _lastHeight = height;
                _lastPixelFormat = format;
            }

            if (_swsCtx == null || _convertedFrameBuffer == null) return;

            byte_ptrArray4 dstData = new byte_ptrArray4();
            dstData[0] = _convertedFrameBuffer;
            int_array4 dstLinesize = new int_array4();
            dstLinesize[0] = width * 4;

            ffmpeg.sws_scale(
                _swsCtx,
                sourceFrame->data,
                sourceFrame->linesize,
                0,
                height,
                dstData,
                dstLinesize
            );

            handler((IntPtr)_convertedFrameBuffer, width, height, width * 4);
        }

        private void DrainQueue()
        {
            lock (_queueLock)
            {
                while (_packetQueue.Count > 0)
                {
                    var packet = _packetQueue.Dequeue();
                    if (packet.Data != null && packet.Data.Length > 0)
                    {
                        ArrayPool<byte>.Shared.Return(packet.Data);
                    }
                }
            }
        }

        private void CleanupCodec()
        {
            try
            {
                if (_swsCtx != null)
                {
                    ffmpeg.sws_freeContext(_swsCtx);
                    _swsCtx = null;
                }

                if (_codecCtx != null)
                {
                    fixed (AVCodecContext** ctx = &_codecCtx)
                    {
                        ffmpeg.avcodec_free_context(ctx);
                    }
                    _codecCtx = null;
                }

                if (_hwDeviceCtx != null)
                {
                    fixed (AVBufferRef** hw = &_hwDeviceCtx)
                    {
                        ffmpeg.av_buffer_unref(hw);
                    }
                    _hwDeviceCtx = null;
                }
            }
            catch { }

            IsHardwareAccelerated = false;
            _currentCodecId = AVCodecID.AV_CODEC_ID_NONE;
            _lastWidth = 0;
            _lastHeight = 0;
            _lastPixelFormat = AVPixelFormat.AV_PIX_FMT_NONE;
        }

        private void FreeReusableFrames()
        {
            if (_swStagingFrame != null)
            {
                fixed (AVFrame** sf = &_swStagingFrame)
                {
                    ffmpeg.av_frame_free(sf);
                }
                _swStagingFrame = null;
            }

            if (_frame != null)
            {
                fixed (AVFrame** f = &_frame)
                {
                    ffmpeg.av_frame_free(f);
                }
                _frame = null;
            }

            if (_packet != null)
            {
                fixed (AVPacket** p = &_packet)
                {
                    ffmpeg.av_packet_free(p);
                }
                _packet = null;
            }
        }

        public void Reset()
        {
            DrainQueue();
            lock (_lock)
            {
                CleanupCodec();
            }
        }

        public void Dispose()
        {
            lock (_queueLock)
            {
                _isRunning = false;
                Monitor.PulseAll(_queueLock);
            }

            try
            {
                _decodeThread?.Join(500);
            }
            catch { }

            DrainQueue();

            lock (_lock)
            {
                CleanupCodec();

                try
                {
                    FreeReusableFrames();

                    if (_convertedFrameBuffer != null)
                    {
                        ffmpeg.av_free(_convertedFrameBuffer);
                        _convertedFrameBuffer = null;
                    }
                }
                catch { }
            }
        }
    }
}
