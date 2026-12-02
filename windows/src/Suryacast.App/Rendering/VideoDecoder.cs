using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using FFmpeg.AutoGen;

namespace Suryacast.App.Rendering
{
    public unsafe class VideoDecoder : IDisposable
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetDllDirectory(string lpPathName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibrary(string lpFileName);

        public static bool IsInitialized { get; private set; }

        private class VideoPacket
        {
            public byte[] Data { get; set; } = Array.Empty<byte>();
            public int Length { get; set; }
            public bool IsHevc { get; set; }
        }

        private readonly BlockingCollection<VideoPacket> _decodeQueue =
            new BlockingCollection<VideoPacket>(new ConcurrentQueue<VideoPacket>(), 2);

        private Thread? _decodeThread;
        private volatile bool _isRunning = false;

        private AVCodec* _codec;
        private AVCodecContext* _codecCtx;
        private AVPacket* _packet;
        private AVFrame* _frame;
        private SwsContext* _swsCtx;

        private byte* _convertedFrameBuffer;
        private int _convertedFrameBufferSize;
        private int _lastWidth = 0;
        private int _lastHeight = 0;
        private AVPixelFormat _lastPixelFormat = AVPixelFormat.AV_PIX_FMT_NONE;

        private AVCodecID _currentCodecId = AVCodecID.AV_CODEC_ID_NONE;
        private readonly object _lock = new object();

        public delegate void FrameDecodedHandler(IntPtr bgraBuffer, int width, int height, int stride);
        public event FrameDecodedHandler? OnFrameDecoded;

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
                IsInitialized = false;
                _packet = null;
                _frame = null;
            }
        }

        public void FeedData(byte[] data, int length, bool isHevc)
        {
            if (!IsInitialized || data == null || length <= 0 || !_isRunning) return;

            // Pad with 64 bytes to satisfy FFmpeg SIMD over-read safety without altering packet size
            byte[] paddedData = new byte[length + 64];
            Buffer.BlockCopy(data, 0, paddedData, 0, length);

            var packet = new VideoPacket
            {
                Data = paddedData,
                Length = length,
                IsHevc = isHevc
            };

            // Non-blocking queue: drop stale frame if backlog exists to guarantee true 0ms latency
            while (_decodeQueue.Count >= 2)
            {
                _decodeQueue.TryTake(out _);
            }
            _decodeQueue.TryAdd(packet);
        }

        public void FeedData(byte[] data, bool isHevc)
        {
            if (data != null) FeedData(data, data.Length, isHevc);
        }

        private void DecodeWorkerLoop()
        {
            while (_isRunning)
            {
                try
                {
                    if (_decodeQueue.TryTake(out var packet, 50))
                    {
                        DecodeInternal(packet.Data, packet.Length, packet.IsHevc);
                    }
                }
                catch {}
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
                catch {}
            }
        }

        private void InitializeCodec(AVCodecID codecId)
        {
            CleanupCodec();

            try
            {
                _codec = ffmpeg.avcodec_find_decoder(codecId);
                if (_codec == null) return;

                _codecCtx = ffmpeg.avcodec_alloc_context3(_codec);
                if (_codecCtx == null) return;

                // Ultra-low latency decoding with full precision:
                // Single-thread decoding eliminates frame-buffering delay (0 frame lag).
                _codecCtx->thread_count = 1;
                _codecCtx->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;

                if (ffmpeg.avcodec_open2(_codecCtx, _codec, null) < 0)
                {
                    CleanupCodec();
                    return;
                }

                _currentCodecId = codecId;
            }
            catch
            {
                CleanupCodec();
            }
        }

        private void DecodePacket(AVPacket* pkt)
        {
            if (_codecCtx == null || _frame == null) return;

            int sendRet = ffmpeg.avcodec_send_packet(_codecCtx, pkt);
            if (sendRet < 0 && sendRet != ffmpeg.AVERROR(ffmpeg.EAGAIN)) return;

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

            if (sendRet == ffmpeg.AVERROR(ffmpeg.EAGAIN))
            {
                if (ffmpeg.avcodec_send_packet(_codecCtx, pkt) == 0)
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
            }
        }

        private void ProcessDecodedFrame(AVFrame* frame)
        {
            int width = frame->width;
            int height = frame->height;
            var format = (AVPixelFormat)frame->format;

            if (width <= 0 || height <= 0) return;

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
                frame->data,
                frame->linesize,
                0,
                height,
                dstData,
                dstLinesize
            );

            OnFrameDecoded?.Invoke((IntPtr)_convertedFrameBuffer, width, height, width * 4);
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
            }
            catch {}

            _currentCodecId = AVCodecID.AV_CODEC_ID_NONE;
            _lastWidth = 0;
            _lastHeight = 0;
        }

        public void Reset()
        {
            while (_decodeQueue.TryTake(out _)) {}
            lock (_lock)
            {
                CleanupCodec();
            }
        }

        public void Dispose()
        {
            _isRunning = false;
            while (_decodeQueue.TryTake(out _)) {}
            try
            {
                _decodeThread?.Join(300);
            }
            catch {}

            lock (_lock)
            {
                CleanupCodec();

                try
                {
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

                    if (_convertedFrameBuffer != null)
                    {
                        ffmpeg.av_free(_convertedFrameBuffer);
                        _convertedFrameBuffer = null;
                    }
                }
                catch {}
            }
        }
    }
}