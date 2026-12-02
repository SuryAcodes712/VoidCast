using System;
using System.Buffers;
using FFmpeg.AutoGen;
using Suryacast.App.Rendering;
using Suryacast.Core.Audio;

namespace Suryacast.App.Audio
{
    /// <summary>
    /// Decodes ADTS-prefixed or raw AudioSpecificConfig AAC-LC packets into
    /// 48 kHz 16-bit stereo interleaved PCM using FFmpeg avcodec + swresample.
    /// </summary>
    public sealed unsafe class AacAudioDecoder : IDisposable
    {
        private readonly object _lock = new object();

        private AVCodecContext* _codecCtx;
        private AVPacket* _packet;
        private AVFrame* _frame;
        private SwrContext* _swrCtx;

        private int _lastInSampleRate;
        private int _lastInChannels;
        private AVSampleFormat _lastInSampleFormat = AVSampleFormat.AV_SAMPLE_FMT_NONE;
        private AVChannelLayout _lastInChannelLayout;
        private byte[] _scratchOutputBuffer = Array.Empty<byte>();
        private bool _disposed;

        public bool IsInitialized { get; private set; }

        public AacAudioDecoder() : this(null)
        {
        }

        public AacAudioDecoder(byte[]? audioSpecificConfig)
        {
            VideoDecoder.InitializeNativeLibraries();
            if (!VideoDecoder.IsInitialized)
            {
                return;
            }

            try
            {
                _packet = ffmpeg.av_packet_alloc();
                _frame = ffmpeg.av_frame_alloc();
                if (_packet == null || _frame == null)
                {
                    CleanupAll();
                    return;
                }

                ReadOnlySpan<byte> extradata = audioSpecificConfig != null
                    ? audioSpecificConfig.AsSpan()
                    : ReadOnlySpan<byte>.Empty;

                if (!OpenCodec(extradata))
                {
                    CleanupAll();
                    return;
                }

                IsInitialized = true;
            }
            catch
            {
                CleanupAll();
            }
        }

        /// <summary>
        /// Reconfigures the AAC decoder with optional AudioSpecificConfig extradata
        /// (for raw AAC frames without ADTS headers) or resets to ADTS mode when empty.
        /// </summary>
        public bool ConfigureExtradata(byte[]? extradata)
        {
            return ConfigureExtradata(extradata != null ? extradata.AsSpan() : ReadOnlySpan<byte>.Empty);
        }

        /// <summary>
        /// Reconfigures the AAC decoder with optional AudioSpecificConfig extradata.
        /// </summary>
        public bool ConfigureExtradata(ReadOnlySpan<byte> extradata)
        {
            lock (_lock)
            {
                if (_disposed || !VideoDecoder.IsInitialized || _packet == null || _frame == null)
                {
                    return false;
                }

                bool opened = OpenCodec(extradata);
                IsInitialized = opened;
                return opened;
            }
        }

        /// <summary>
        /// Decodes a compressed AAC-LC packet into 48 kHz 16-bit stereo PCM bytes.
        /// Returns an empty array on invalid, corrupt, or non-output packets.
        /// </summary>
        public byte[] Decode(byte[]? data)
        {
            if (data == null || data.Length == 0)
            {
                return Array.Empty<byte>();
            }

            return Decode(data, data.Length);
        }

        /// <summary>
        /// Decodes a compressed AAC-LC packet into 48 kHz 16-bit stereo PCM bytes.
        /// Returns an empty array on invalid, corrupt, or non-output packets.
        /// </summary>
        public byte[] Decode(byte[]? data, int length)
        {
            if (data == null || length <= 0 || length > data.Length)
            {
                return Array.Empty<byte>();
            }

            lock (_lock)
            {
                int pcmBytes = DecodeInternal(data.AsSpan(0, length), ref _scratchOutputBuffer);
                if (pcmBytes <= 0)
                {
                    return Array.Empty<byte>();
                }

                byte[] result = new byte[pcmBytes];
                Buffer.BlockCopy(_scratchOutputBuffer, 0, result, 0, pcmBytes);
                return result;
            }
        }

        /// <summary>
        /// Decodes a compressed AAC-LC packet into <paramref name="outputBuffer"/>,
        /// resizing it only if needed, and returns the 4-byte-aligned PCM byte count.
        /// </summary>
        public int Decode(ReadOnlySpan<byte> aacPacket, ref byte[] outputBuffer)
        {
            if (aacPacket.IsEmpty)
            {
                return 0;
            }

            lock (_lock)
            {
                return DecodeInternal(aacPacket, ref outputBuffer);
            }
        }

        public void Reset()
        {
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                try
                {
                    if (_codecCtx != null)
                    {
                        ffmpeg.avcodec_flush_buffers(_codecCtx);
                    }
                }
                catch { }

                CleanupResampler();
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                IsInitialized = false;
                CleanupAll();
            }
        }

        private int DecodeInternal(ReadOnlySpan<byte> aacPacket, ref byte[] outputBuffer)
        {
            if (_disposed || !IsInitialized || _codecCtx == null || _packet == null || _frame == null)
            {
                return 0;
            }

            int paddedLength = aacPacket.Length + ffmpeg.AV_INPUT_BUFFER_PADDING_SIZE;
            byte[] paddedPacket = ArrayPool<byte>.Shared.Rent(paddedLength);
            try
            {
                aacPacket.CopyTo(paddedPacket);
                Array.Clear(paddedPacket, aacPacket.Length, ffmpeg.AV_INPUT_BUFFER_PADDING_SIZE);

                fixed (byte* pIn = paddedPacket)
                {
                    _packet->data = pIn;
                    _packet->size = aacPacket.Length;
                    _packet->pts = ffmpeg.AV_NOPTS_VALUE;
                    _packet->dts = ffmpeg.AV_NOPTS_VALUE;

                    int sendRet = ffmpeg.avcodec_send_packet(_codecCtx, _packet);
                    ffmpeg.av_packet_unref(_packet);
                    _packet->data = null;
                    _packet->size = 0;

                    if (sendRet < 0 && sendRet != ffmpeg.AVERROR(ffmpeg.EAGAIN))
                    {
                        return 0;
                    }

                    int totalPcmBytes = ReceiveAndResampleFrames(ref outputBuffer);

                    if (sendRet == ffmpeg.AVERROR(ffmpeg.EAGAIN))
                    {
                        _packet->data = pIn;
                        _packet->size = aacPacket.Length;
                        _packet->pts = ffmpeg.AV_NOPTS_VALUE;
                        _packet->dts = ffmpeg.AV_NOPTS_VALUE;

                        int retryRet = ffmpeg.avcodec_send_packet(_codecCtx, _packet);
                        ffmpeg.av_packet_unref(_packet);
                        _packet->data = null;
                        _packet->size = 0;

                        if (retryRet >= 0)
                        {
                            totalPcmBytes += ReceiveAndResampleFrames(ref outputBuffer, totalPcmBytes);
                        }
                    }

                    return AudioBufferPolicy.AlignToFrame(totalPcmBytes);
                }
            }
            catch
            {
                try
                {
                    ffmpeg.av_packet_unref(_packet);
                    _packet->data = null;
                    _packet->size = 0;
                }
                catch { }

                return 0;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(paddedPacket);
            }
        }

        private int ReceiveAndResampleFrames(ref byte[] outputBuffer, int initialOffset = 0)
        {
            int writtenBytes = 0;

            while (true)
            {
                int recvRet = ffmpeg.avcodec_receive_frame(_codecCtx, _frame);
                if (recvRet == ffmpeg.AVERROR(ffmpeg.EAGAIN) || recvRet == ffmpeg.AVERROR_EOF || recvRet < 0)
                {
                    break;
                }

                try
                {
                    writtenBytes += ResampleDecodedFrame(_frame, ref outputBuffer, initialOffset + writtenBytes);
                }
                finally
                {
                    ffmpeg.av_frame_unref(_frame);
                }
            }

            return writtenBytes;
        }

        private int ResampleDecodedFrame(AVFrame* frame, ref byte[] outputBuffer, int writeOffset)
        {
            if (frame->nb_samples <= 0 || frame->sample_rate <= 0 || frame->ch_layout.nb_channels <= 0)
            {
                return 0;
            }

            if (!EnsureResampler(frame) || _swrCtx == null)
            {
                return 0;
            }

            int outSampleCapacity = ffmpeg.swr_get_out_samples(_swrCtx, frame->nb_samples);
            if (outSampleCapacity <= 0)
            {
                return 0;
            }

            int requiredBytes = checked(outSampleCapacity * AudioBufferPolicy.FrameBytes);
            int totalRequired = checked(writeOffset + requiredBytes);
            if (outputBuffer == null || outputBuffer.Length < totalRequired)
            {
                int newSize = Math.Max(totalRequired, AudioBufferPolicy.FrameBytes * 2048);
                Array.Resize(ref outputBuffer, newSize);
            }

            fixed (byte* pOutBase = outputBuffer)
            {
                byte* pOut = pOutBase + writeOffset;
                int samplesConverted = ffmpeg.swr_convert(
                    _swrCtx,
                    &pOut,
                    outSampleCapacity,
                    frame->extended_data,
                    frame->nb_samples);

                if (samplesConverted <= 0)
                {
                    return 0;
                }

                return samplesConverted * AudioBufferPolicy.FrameBytes;
            }
        }

        private bool EnsureResampler(AVFrame* frame)
        {
            AVChannelLayout inLayout = default;
            bool ownsInLayout = false;
            if (ffmpeg.av_channel_layout_check(&frame->ch_layout) == 0)
            {
                ffmpeg.av_channel_layout_default(&inLayout, frame->ch_layout.nb_channels);
                ownsInLayout = true;
            }
            else
            {
                inLayout = frame->ch_layout;
            }

            try
            {
                var inFormat = (AVSampleFormat)frame->format;
                bool layoutChanged;
                fixed (AVChannelLayout* lastLayout = &_lastInChannelLayout)
                {
                    layoutChanged = _swrCtx == null ||
                        _lastInSampleRate != frame->sample_rate ||
                        _lastInSampleFormat != inFormat ||
                        _lastInChannels != inLayout.nb_channels ||
                        ffmpeg.av_channel_layout_compare(lastLayout, &inLayout) != 0;
                }

                if (!layoutChanged)
                {
                    return true;
                }

                CleanupResampler();

                AVChannelLayout outLayout = default;
                ffmpeg.av_channel_layout_default(&outLayout, AudioBufferPolicy.Channels);

                SwrContext* swr = null;
                int allocRet = ffmpeg.swr_alloc_set_opts2(
                    &swr,
                    &outLayout,
                    AVSampleFormat.AV_SAMPLE_FMT_S16,
                    AudioBufferPolicy.SampleRate,
                    &inLayout,
                    inFormat,
                    frame->sample_rate,
                    0,
                    null);

                ffmpeg.av_channel_layout_uninit(&outLayout);

                if (allocRet < 0 || swr == null)
                {
                    if (swr != null)
                    {
                        ffmpeg.swr_free(&swr);
                    }
                    return false;
                }

                if (ffmpeg.swr_init(swr) < 0)
                {
                    ffmpeg.swr_free(&swr);
                    return false;
                }

                _swrCtx = swr;
                _lastInSampleRate = frame->sample_rate;
                _lastInSampleFormat = inFormat;
                _lastInChannels = inLayout.nb_channels;
                fixed (AVChannelLayout* lastLayout = &_lastInChannelLayout)
                {
                    ffmpeg.av_channel_layout_copy(lastLayout, &inLayout);
                }
                return true;
            }
            finally
            {
                if (ownsInLayout)
                {
                    ffmpeg.av_channel_layout_uninit(&inLayout);
                }
            }
        }

        private bool OpenCodec(ReadOnlySpan<byte> extradata)
        {
            CleanupCodecAndResampler();

            AVCodec* codec = ffmpeg.avcodec_find_decoder(AVCodecID.AV_CODEC_ID_AAC);
            if (codec == null)
            {
                return false;
            }

            _codecCtx = ffmpeg.avcodec_alloc_context3(codec);
            if (_codecCtx == null)
            {
                return false;
            }

            if (!extradata.IsEmpty)
            {
                _codecCtx->extradata = (byte*)ffmpeg.av_mallocz(
                    (ulong)(extradata.Length + ffmpeg.AV_INPUT_BUFFER_PADDING_SIZE));
                if (_codecCtx->extradata == null)
                {
                    CleanupCodecAndResampler();
                    return false;
                }

                fixed (byte* pExtra = extradata)
                {
                    Buffer.MemoryCopy(pExtra, _codecCtx->extradata, extradata.Length, extradata.Length);
                }
                _codecCtx->extradata_size = extradata.Length;
            }

            if (ffmpeg.avcodec_open2(_codecCtx, codec, null) < 0)
            {
                CleanupCodecAndResampler();
                return false;
            }

            return true;
        }

        private void CleanupResampler()
        {
            try
            {
                if (_swrCtx != null)
                {
                    fixed (SwrContext** swr = &_swrCtx)
                    {
                        ffmpeg.swr_free(swr);
                    }
                    _swrCtx = null;
                }

                fixed (AVChannelLayout* layout = &_lastInChannelLayout)
                {
                    ffmpeg.av_channel_layout_uninit(layout);
                }
            }
            catch { }

            _lastInSampleRate = 0;
            _lastInChannels = 0;
            _lastInSampleFormat = AVSampleFormat.AV_SAMPLE_FMT_NONE;
        }

        private void CleanupCodecAndResampler()
        {
            CleanupResampler();

            try
            {
                if (_codecCtx != null)
                {
                    fixed (AVCodecContext** ctx = &_codecCtx)
                    {
                        ffmpeg.avcodec_free_context(ctx);
                    }
                    _codecCtx = null;
                }
            }
            catch { }
        }

        private void CleanupAll()
        {
            CleanupCodecAndResampler();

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
            }
            catch { }
        }
    }
}
