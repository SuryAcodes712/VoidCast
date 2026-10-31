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
    private val bitrate: Int = 25_000_000, // 25 Mbps default
    private val useHevc: Boolean = false
) {
    private var mediaCodec: MediaCodec? = null
    private var inputSurface: Surface? = null
    private var outputStream: OutputStream? = null

    private val isRunning = AtomicBoolean(false)
    private var workerThread: Thread? = null

    fun getInputSurface(): Surface? = inputSurface

    fun prepare(): Surface {
        val mime = if (useHevc) MediaFormat.MIMETYPE_VIDEO_HEVC else MediaFormat.MIMETYPE_VIDEO_AVC
        val codec = try {
            MediaCodec.createEncoderByType(mime)
        } catch (e: Exception) {
            MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_VIDEO_AVC)
        }

        val alignedWidth = (width / 16) * 16
        val alignedHeight = (height / 16) * 16

        val format = MediaFormat.createVideoFormat(mime, alignedWidth, alignedHeight).apply {
            setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
            setInteger(MediaFormat.KEY_BIT_RATE, bitrate)
            setInteger(MediaFormat.KEY_FRAME_RATE, fps)
            setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 1) // Keyframe every 1 second
            setInteger(MediaFormat.KEY_BITRATE_MODE, MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_VBR)
            try { setInteger(MediaFormat.KEY_LATENCY, 0) } catch (_: Exception) {}
            try { setInteger(MediaFormat.KEY_PRIORITY, 0) } catch (_: Exception) {}
        }

        try {
            codec.configure(format, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
        } catch (e: Exception) {
            // Fallback standard configuration
            val fallbackFormat = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, alignedWidth, alignedHeight).apply {
                setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
                setInteger(MediaFormat.KEY_BIT_RATE, bitrate)
                setInteger(MediaFormat.KEY_FRAME_RATE, fps)
                setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 1)
            }
            codec.configure(fallbackFormat, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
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
            val frameType = if (useHevc) Protocol.TYPE_VIDEO_HEVC else Protocol.TYPE_VIDEO_H264

            while (isRunning.get()) {
                val outIndex = try {
                    codec.dequeueOutputBuffer(bufferInfo, 10_000) // 10ms timeout
                } catch (e: Exception) {
                    break
                }

                if (outIndex >= 0) {
                    val encodedBuffer: ByteBuffer? = codec.getOutputBuffer(outIndex)
                    if (encodedBuffer != null && bufferInfo.size > 0) {
                        encodedBuffer.position(bufferInfo.offset)
                        encodedBuffer.limit(bufferInfo.offset + bufferInfo.size)

                        val payload = ByteArray(bufferInfo.size)
                        encodedBuffer.get(payload)

                        val out = outputStream
                        if (out != null) {
                            try {
                                synchronized(out) {
                                    Protocol.writeHeader(out, frameType, payload.size, bufferInfo.presentationTimeUs / 1000)
                                    out.write(payload)
                                    out.flush()
                                }
                            } catch (e: Exception) {
                                break // Socket closed or write error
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
}
