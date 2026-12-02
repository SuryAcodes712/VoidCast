package com.suryacast.companion

import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaFormat
import android.os.Build
import android.view.Surface
import java.io.OutputStream
import java.nio.ByteBuffer
import java.util.concurrent.atomic.AtomicBoolean

class VideoEncoder(
    private val width: Int = 1920,
    private val height: Int = 1080,
    private val fps: Int = 60,
    private val bitrate: Int = 24_000_000,
    private val useHevc: Boolean = false,
    private val onStreamError: ((String) -> Unit)? = null
) {
    companion object {
        private const val IDLE_REPEAT_FRAME_US = 100_000L

        /**
         * Computes 16-pixel aligned dimensions preserving device aspect ratio without a forced 1920 clamp.
         * If [requestedMaxEdge] > 0, scales down only if the physical major edge exceeds [requestedMaxEdge].
         */
        fun computeAlignedDimensions(
            physW: Int,
            physH: Int,
            requestedMaxEdge: Int,
            isLandscape: Boolean
        ): Pair<Int, Int> {
            val safeW = maxOf(16, physW)
            val safeH = maxOf(16, physH)
            val nativeMajor = maxOf(safeW, safeH)
            val nativeMinor = minOf(safeW, safeH)

            val targetMajor = if (requestedMaxEdge > 0) minOf(nativeMajor, requestedMaxEdge) else nativeMajor
            val targetMinor = maxOf(16, (nativeMinor.toLong() * targetMajor / nativeMajor).toInt())

            val alignedMajor = maxOf(16, ((targetMajor + 8) / 16) * 16)
            val alignedMinor = maxOf(16, ((targetMinor + 8) / 16) * 16)

            return if (isLandscape) alignedMajor to alignedMinor else alignedMinor to alignedMajor
        }
    }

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

        val alignedWidth = maxOf(16, ((width + 8) / 16) * 16)
        val alignedHeight = maxOf(16, ((height + 8) / 16) * 16)
        val targetBitrate = maxOf(bitrate, 1_000_000)
        val targetFps = maxOf(fps, 15)

        val format = MediaFormat.createVideoFormat(mime, alignedWidth, alignedHeight).apply {
            applyCommonEncoderOptions(this, targetBitrate, targetFps)
            try { setInteger(MediaFormat.KEY_BITRATE_MODE, MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_VBR) } catch (_: Exception) {}
            try { setFloat(MediaFormat.KEY_OPERATING_RATE, (targetFps * 2).coerceAtLeast(120).toFloat()) } catch (_: Exception) {}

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
                applyCommonEncoderOptions(this, targetBitrate, targetFps)
                try { setInteger(MediaFormat.KEY_BITRATE_MODE, MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_CBR) } catch (_: Exception) {}
            }
            try {
                codec.configure(fallbackFormat, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
                configured = true
            } catch (_: Exception) {}
        }

        // Ultimate safe 1080p fallback if hardware VPU rejects 4K/1440p dimensions or bitrate
        if (!configured) {
            try { codec.release() } catch (_: Exception) {}
            codec = MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_VIDEO_AVC)
            val safeW = if (alignedWidth >= alignedHeight) 1920 else 1080
            val safeH = if (alignedWidth >= alignedHeight) 1080 else 1920
            val basicFormat = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, safeW, safeH).apply {
                applyCommonEncoderOptions(this, minOf(targetBitrate, 24_000_000), minOf(targetFps, 60))
            }
            codec.configure(basicFormat, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
        }

        inputSurface = codec.createInputSurface()
        mediaCodec = codec
        return inputSurface!!
    }

    private fun applyCommonEncoderOptions(format: MediaFormat, targetBitrate: Int, targetFps: Int) {
        format.setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
        format.setInteger(MediaFormat.KEY_BIT_RATE, targetBitrate)
        format.setInteger(MediaFormat.KEY_FRAME_RATE, targetFps)
        format.setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 1) // Keyframe every 1 second

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.N) {
            try { format.setInteger(MediaFormat.KEY_COLOR_STANDARD, MediaFormat.COLOR_STANDARD_BT709) } catch (_: Exception) {}
            try { format.setInteger(MediaFormat.KEY_COLOR_RANGE, MediaFormat.COLOR_RANGE_FULL) } catch (_: Exception) {}
        }
        try { format.setInteger(MediaFormat.KEY_LATENCY, 1) } catch (_: Exception) {}
        try { format.setInteger(MediaFormat.KEY_PRIORITY, 0) } catch (_: Exception) {}
        try { format.setInteger(MediaFormat.KEY_MAX_B_FRAMES, 0) } catch (_: Exception) {}
        // Prepend SPS/PPS/VPS to sync frames so decoder never gets out of sync
        try { format.setInteger(MediaFormat.KEY_PREPEND_HEADER_TO_SYNC_FRAMES, 1) } catch (_: Exception) {}
        // Repeat previous frame every 100ms when screen is idle so static screens stay crisp without stressing CPU/GPU
        try { format.setLong(MediaFormat.KEY_REPEAT_PREVIOUS_FRAME_AFTER, IDLE_REPEAT_FRAME_US) } catch (_: Exception) {}
    }

    fun startStreaming(stream: OutputStream) {
        outputStream = stream
        val codec = mediaCodec ?: return
        codec.start()
        isRunning.set(true)

        workerThread = Thread({
            val bufferInfo = MediaCodec.BufferInfo()
            val frameType = if (isActualHevc) Protocol.TYPE_VIDEO_HEVC else Protocol.TYPE_VIDEO_H264
            var reusablePacket = ByteArray(Protocol.HEADER_SIZE + 256 * 1024)
            var cachedCodecConfig: ByteArray? = null

            while (isRunning.get()) {
                val outIndex = try {
                    codec.dequeueOutputBuffer(bufferInfo, 2_000)
                } catch (_: Exception) {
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
                                val totalPacketLen = Protocol.HEADER_SIZE + configBytes.size
                                if (reusablePacket.size < totalPacketLen) {
                                    reusablePacket = ByteArray(totalPacketLen)
                                }
                                Protocol.writeHeaderToBuffer(reusablePacket, 0, frameType, configBytes.size, 0)
                                System.arraycopy(configBytes, 0, reusablePacket, Protocol.HEADER_SIZE, configBytes.size)
                                try {
                                    synchronized(out) {
                                        out.write(reusablePacket, 0, totalPacketLen)
                                        out.flush()
                                    }
                                } catch (_: Exception) {
                                    onStreamError?.invoke("Connection lost to PC")
                                    break
                                }
                            }
                        } else {
                            val out = outputStream
                            if (out != null) {
                                val cfg = cachedCodecConfig
                                val payloadSize = if (isKeyFrame && cfg != null) {
                                    cfg.size + bufferInfo.size
                                } else {
                                    bufferInfo.size
                                }
                                val totalPacketLen = Protocol.HEADER_SIZE + payloadSize
                                if (reusablePacket.size < totalPacketLen) {
                                    reusablePacket = ByteArray(totalPacketLen)
                                }

                                Protocol.writeHeaderToBuffer(
                                    reusablePacket,
                                    0,
                                    frameType,
                                    payloadSize,
                                    System.currentTimeMillis()
                                )
                                if (isKeyFrame && cfg != null) {
                                    System.arraycopy(cfg, 0, reusablePacket, Protocol.HEADER_SIZE, cfg.size)
                                    encodedBuffer.get(reusablePacket, Protocol.HEADER_SIZE + cfg.size, bufferInfo.size)
                                } else {
                                    encodedBuffer.get(reusablePacket, Protocol.HEADER_SIZE, bufferInfo.size)
                                }

                                try {
                                    synchronized(out) {
                                        out.write(reusablePacket, 0, totalPacketLen)
                                        out.flush()
                                    }
                                } catch (_: Exception) {
                                    onStreamError?.invoke("Connection lost to PC")
                                    break // Socket closed or write error
                                }
                            }
                        }
                    }
                    try {
                        codec.releaseOutputBuffer(outIndex, false)
                    } catch (_: Exception) {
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
        } catch (_: Exception) {}

        try {
            mediaCodec?.stop()
            mediaCodec?.release()
        } catch (_: Exception) {}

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
