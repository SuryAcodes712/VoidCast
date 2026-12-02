package com.suryacast.companion

import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaFormat
import android.view.Surface
import java.io.OutputStream
import java.nio.ByteBuffer
import java.util.concurrent.atomic.AtomicBoolean

class VideoEncoder(
    private val width: Int = 1920,
    private val height: Int = 1080,
    private val fps: Int = 60,
    private val bitrate: Int = 30_000_000, // 30 Mbps for pristine 4K/1080p text clarity
    private val useHevc: Boolean = false,
    private val onStreamError: ((String) -> Unit)? = null
) {
    private var mediaCodec: MediaCodec? = null
    private var inputSurface: Surface? = null
    private var outputStream: OutputStream? = null
    private var isActualHevc: Boolean = false

    private val isRunning = AtomicBoolean(false)
    private var workerThread: Thread? = null

    fun getInputSurface(): Surface? = inputSurface

    fun prepare(): Surface {
        var mime = if (useHevc) MediaFormat.MIMETYPE_VIDEO_HEVC else MediaFormat.MIMETYPE_VIDEO_AVC
        var codec: MediaCodec

        try {
            codec = MediaCodec.createEncoderByType(mime)
            isActualHevc = (mime == MediaFormat.MIMETYPE_VIDEO_HEVC)
        } catch (_: Exception) {
            mime = MediaFormat.MIMETYPE_VIDEO_AVC
            codec = MediaCodec.createEncoderByType(mime)
            isActualHevc = false
        }

        val alignedWidth = maxOf(16, (width / 16) * 16)
        val alignedHeight = maxOf(16, (height / 16) * 16)

        val targetBitrate = minOf(bitrate, 30_000_000)

        val format = MediaFormat.createVideoFormat(mime, alignedWidth, alignedHeight).apply {
            setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
            setInteger(MediaFormat.KEY_BIT_RATE, targetBitrate)
            setInteger(MediaFormat.KEY_FRAME_RATE, fps)
            setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 1) // Keyframe every 1 second
            try { setInteger(MediaFormat.KEY_BITRATE_MODE, MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_VBR) } catch (_: Exception) {}
            try { setInteger(MediaFormat.KEY_LATENCY, 0) } catch (_: Exception) {}
            try { setInteger(MediaFormat.KEY_PRIORITY, 0) } catch (_: Exception) {}
            try { setInteger(MediaFormat.KEY_MAX_B_FRAMES, 0) } catch (_: Exception) {}
            try { setFloat(MediaFormat.KEY_OPERATING_RATE, Short.MAX_VALUE.toFloat()) } catch (_: Exception) {}
            // Prepend SPS/PPS to sync frames so decoder never gets out of sync
            try { setInteger(MediaFormat.KEY_PREPEND_HEADER_TO_SYNC_FRAMES, 1) } catch (_: Exception) {}
            // Repeat previous frame every 100ms when screen is idle so still images stay alive and clear
            try { setLong(MediaFormat.KEY_REPEAT_PREVIOUS_FRAME_AFTER, 100_000L) } catch (_: Exception) {}

            if (mime == MediaFormat.MIMETYPE_VIDEO_AVC) {
                try {
                    setInteger(MediaFormat.KEY_PROFILE, MediaCodecInfo.CodecProfileLevel.AVCProfileHigh)
                } catch (_: Exception) {}
            } else if (mime == MediaFormat.MIMETYPE_VIDEO_HEVC) {
                try {
                    setInteger(MediaFormat.KEY_PROFILE, MediaCodecInfo.CodecProfileLevel.HEVCProfileMain)
                } catch (_: Exception) {}
            }
        }

        var configured = false
        try {
            codec.configure(format, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
            configured = true
        } catch (_: Exception) {}

        if (!configured) {
            try {
                codec.release()
            } catch (_: Exception) {}

            mime = MediaFormat.MIMETYPE_VIDEO_AVC
            isActualHevc = false
            codec = MediaCodec.createEncoderByType(mime)

            // Safe fallback without explicit profile - lets hardware pick its native defaults
            val fallbackFormat = MediaFormat.createVideoFormat(mime, alignedWidth, alignedHeight).apply {
                setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
                setInteger(MediaFormat.KEY_BIT_RATE, targetBitrate)
                setInteger(MediaFormat.KEY_FRAME_RATE, fps)
                setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 1)
                try { setInteger(MediaFormat.KEY_BITRATE_MODE, MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_CBR) } catch (_: Exception) {}
                try { setInteger(MediaFormat.KEY_LATENCY, 0) } catch (_: Exception) {}
                try { setInteger(MediaFormat.KEY_PRIORITY, 0) } catch (_: Exception) {}
                try { setInteger(MediaFormat.KEY_MAX_B_FRAMES, 0) } catch (_: Exception) {}
            }
            try {
                codec.configure(fallbackFormat, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
                configured = true
            } catch (_: Exception) {}
        }

        // Ultimate safe 1080p fallback
        if (!configured) {
            try { codec.release() } catch (_: Exception) {}
            codec = MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_VIDEO_AVC)
            val safeW = if (alignedWidth >= alignedHeight) 1920 else 1080
            val safeH = if (alignedWidth >= alignedHeight) 1080 else 1920
            val basicFormat = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, safeW, safeH).apply {
                setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
                setInteger(MediaFormat.KEY_BIT_RATE, 15_000_000)
                setInteger(MediaFormat.KEY_FRAME_RATE, 60)
                setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 1)
            }
            codec.configure(basicFormat, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
        }

        inputSurface = codec.createInputSurface()
        mediaCodec = codec
        return inputSurface!!
    }

    fun startStreaming(stream: OutputStream) {
        outputStream = stream
        val codec = mediaCodec ?: return
        codec.start()
        isRunning.set(true)

        workerThread = Thread({
            val bufferInfo = MediaCodec.BufferInfo()
            val frameType = if (isActualHevc) Protocol.TYPE_VIDEO_HEVC else Protocol.TYPE_VIDEO_H264
            var reusablePayload = ByteArray(256 * 1024)
            var cachedCodecConfig: ByteArray? = null

            while (isRunning.get()) {
                val outIndex = try {
                    codec.dequeueOutputBuffer(bufferInfo, 2_000)
                } catch (e: Exception) {
                    break
                }

                if (outIndex >= 0) {
                    val encodedBuffer: ByteBuffer? = codec.getOutputBuffer(outIndex)
                    if (encodedBuffer != null && bufferInfo.size > 0) {
                        encodedBuffer.position(bufferInfo.offset)
                        encodedBuffer.limit(bufferInfo.offset + bufferInfo.size)

                        val isConfig = (bufferInfo.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG) != 0
                        val isKeyFrame = (bufferInfo.flags and MediaCodec.BUFFER_FLAG_KEY_FRAME) != 0

                        if (isConfig) {
                            val configBytes = ByteArray(bufferInfo.size)
                            encodedBuffer.get(configBytes)
                            cachedCodecConfig = configBytes

                            val out = outputStream
                            if (out != null) {
                                try {
                                    synchronized(out) {
                                        Protocol.writeHeader(out, frameType, configBytes.size, 0)
                                        out.write(configBytes)
                                        out.flush()
                                    }
                                } catch (e: Exception) {
                                    onStreamError?.invoke("Connection lost to PC")
                                    break
                                }
                            }
                        } else {
                            val out = outputStream
                            if (out != null) {
                                try {
                                    synchronized(out) {
                                        if (isKeyFrame && cachedCodecConfig != null) {
                                            val totalSize = cachedCodecConfig.size + bufferInfo.size
                                            if (reusablePayload.size < totalSize) {
                                                reusablePayload = ByteArray(totalSize)
                                            }
                                            System.arraycopy(cachedCodecConfig, 0, reusablePayload, 0, cachedCodecConfig.size)
                                            encodedBuffer.get(reusablePayload, cachedCodecConfig.size, bufferInfo.size)

                                            Protocol.writeHeader(out, frameType, totalSize, bufferInfo.presentationTimeUs / 1000)
                                            out.write(reusablePayload, 0, totalSize)
                                            out.flush()
                                        } else {
                                            if (reusablePayload.size < bufferInfo.size) {
                                                reusablePayload = ByteArray(bufferInfo.size)
                                            }
                                            encodedBuffer.get(reusablePayload, 0, bufferInfo.size)

                                            Protocol.writeHeader(out, frameType, bufferInfo.size, bufferInfo.presentationTimeUs / 1000)
                                            out.write(reusablePayload, 0, bufferInfo.size)
                                            out.flush()
                                        }
                                    }
                                } catch (e: Exception) {
                                    onStreamError?.invoke("Connection lost to PC")
                                    break // Socket closed or write error
                                }
                            }
                        }
                    }
                    try {
                        codec.releaseOutputBuffer(outIndex, false)
                    } catch (e: Exception) {
                        break
                    }
                }
            }
        }, "VideoEncoderThread").apply { start() }
    }

    fun stop() {
        isRunning.set(false)
        try {
            workerThread?.interrupt()
            workerThread?.join(500)
        } catch (ignored: Exception) {}

        try {
            mediaCodec?.stop()
            mediaCodec?.release()
        } catch (ignored: Exception) {}

        mediaCodec = null
        inputSurface = null
        outputStream = null
    }

    fun requestKeyframe() {
        try {
            val params = android.os.Bundle()
            params.putInt(MediaCodec.PARAMETER_KEY_REQUEST_SYNC_FRAME, 0)
            mediaCodec?.setParameters(params)
        } catch (_: Exception) {}
    }
}
