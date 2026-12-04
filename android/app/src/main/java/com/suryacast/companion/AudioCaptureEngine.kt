package com.suryacast.companion

import android.annotation.SuppressLint
import android.content.Context
import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioPlaybackCaptureConfiguration
import android.media.AudioRecord
import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaFormat
import android.media.MediaRecorder
import android.media.projection.MediaProjection
import android.os.Build
import java.io.OutputStream
import java.nio.ByteBuffer
import java.util.concurrent.atomic.AtomicBoolean

class AudioCaptureEngine(
    private val onStreamError: ((String) -> Unit)? = null
) {

    companion object {
        const val SAMPLE_RATE = 48000
        const val CHANNEL_COUNT = 2
        const val CHANNEL_CONFIG = AudioFormat.CHANNEL_IN_STEREO
        const val AUDIO_FORMAT = AudioFormat.ENCODING_PCM_16BIT
        const val AAC_BITRATE_BPS = 256_000
        const val ADTS_HEADER_SIZE = 7
        const val ADTS_FREQ_IDX_48000 = 3
        const val AAC_PROFILE_LC = MediaCodecInfo.CodecProfileLevel.AACObjectLC

        /**
         * Prepends a 7-byte MPEG-4 ADTS header (protection_absent=1, AAC-LC, 48kHz, stereo)
         * so FFmpeg's AAC decoder can decode every packet statelessly without out-of-band extradata.
         */
        fun writeAdtsHeader(
            dest: ByteArray,
            offset: Int = 0,
            aacFrameLength: Int,
            profile: Int = AAC_PROFILE_LC,
            freqIdx: Int = ADTS_FREQ_IDX_48000,
            chanCfg: Int = CHANNEL_COUNT
        ) {
            val packetLen = aacFrameLength + ADTS_HEADER_SIZE
            val adtsProfile = (profile - 1) and 0x03
            dest[offset] = 0xFF.toByte()
            dest[offset + 1] = 0xF1.toByte()
            dest[offset + 2] = ((adtsProfile shl 6) or ((freqIdx and 0x0F) shl 2) or ((chanCfg shr 2) and 0x01)).toByte()
            dest[offset + 3] = (((chanCfg and 0x03) shl 6) or ((packetLen shr 11) and 0x03)).toByte()
            dest[offset + 4] = ((packetLen and 0x7FF) shr 3).toByte()
            dest[offset + 5] = (((packetLen and 0x07) shl 5) or 0x1F).toByte()
            dest[offset + 6] = 0xFC.toByte()
        }
    }

    private var audioRecord: AudioRecord? = null
    private var aacCodec: MediaCodec? = null
    private val isRecording = AtomicBoolean(false)
    private var workerThread: Thread? = null

    fun startCapture(mediaProjection: MediaProjection?, outputStream: OutputStream) {
        startAacCapture(mediaProjection, outputStream)
    }

    @SuppressLint("MissingPermission")
    fun startAacCapture(mediaProjection: MediaProjection?, outputStream: OutputStream) {
        if (isRecording.get()) return

        val minBufferSize = AudioRecord.getMinBufferSize(SAMPLE_RATE, CHANNEL_CONFIG, AUDIO_FORMAT)
        if (minBufferSize <= 0) return
        val bufferSize = maxOf(minBufferSize * 2, 8192)

        val record: AudioRecord = try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q && mediaProjection != null) {
                val playbackConfig = AudioPlaybackCaptureConfiguration.Builder(mediaProjection)
                    .addMatchingUsage(AudioAttributes.USAGE_MEDIA)
                    .addMatchingUsage(AudioAttributes.USAGE_GAME)
                    .addMatchingUsage(AudioAttributes.USAGE_UNKNOWN)
                    .build()

                val audioFormat = AudioFormat.Builder()
                    .setEncoding(AUDIO_FORMAT)
                    .setSampleRate(SAMPLE_RATE)
                    .setChannelMask(CHANNEL_CONFIG)
                    .build()

                AudioRecord.Builder()
                    .setAudioPlaybackCaptureConfig(playbackConfig)
                    .setAudioFormat(audioFormat)
                    .setBufferSizeInBytes(bufferSize)
                    .build()
            } else {
                AudioRecord(
                    MediaRecorder.AudioSource.MIC,
                    SAMPLE_RATE,
                    CHANNEL_CONFIG,
                    AUDIO_FORMAT,
                    bufferSize
                )
            }
        } catch (_: Throwable) {
            return
        }

        startWithAudioRecord(record, outputStream)
    }

    @SuppressLint("MissingPermission")
    fun startRemoteSubmixCapture(shellContext: Context?, outputStream: OutputStream): Boolean {
        if (isRecording.get()) return false

        val minBufferSize = AudioRecord.getMinBufferSize(SAMPLE_RATE, CHANNEL_CONFIG, AUDIO_FORMAT)
        if (minBufferSize <= 0) return false
        val bufferSize = maxOf(minBufferSize * 2, 8192)

        val audioFormat = AudioFormat.Builder()
            .setEncoding(AUDIO_FORMAT)
            .setSampleRate(SAMPLE_RATE)
            .setChannelMask(CHANNEL_CONFIG)
            .build()

        val record: AudioRecord = try {
            val builder = AudioRecord.Builder()
                .setAudioSource(MediaRecorder.AudioSource.REMOTE_SUBMIX)
                .setAudioFormat(audioFormat)
                .setBufferSizeInBytes(bufferSize)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S && shellContext != null) {
                builder.setContext(shellContext)
            }
            builder.build()
        } catch (_: Throwable) {
            return false
        }

        return startWithAudioRecord(record, outputStream)
    }

    private fun startWithAudioRecord(record: AudioRecord, outputStream: OutputStream): Boolean {
        if (record.state != AudioRecord.STATE_INITIALIZED) {
            try { record.release() } catch (_: Exception) {}
            return false
        }

        val codec: MediaCodec = try {
            val format = MediaFormat.createAudioFormat(
                MediaFormat.MIMETYPE_AUDIO_AAC,
                SAMPLE_RATE,
                CHANNEL_COUNT
            ).apply {
                setInteger(MediaFormat.KEY_AAC_PROFILE, AAC_PROFILE_LC)
                setInteger(MediaFormat.KEY_BIT_RATE, AAC_BITRATE_BPS)
                setInteger(MediaFormat.KEY_MAX_INPUT_SIZE, 16384)
            }
            MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_AUDIO_AAC).apply {
                configure(format, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
                start()
            }
        } catch (_: Throwable) {
            try { record.release() } catch (_: Exception) {}
            return false
        }

        audioRecord = record
        aacCodec = codec

        try {
            record.startRecording()
        } catch (_: Throwable) {
            stop()
            return false
        }

        isRecording.set(true)

        workerThread = Thread({
            try {
                android.os.Process.setThreadPriority(android.os.Process.THREAD_PRIORITY_URGENT_AUDIO)
            } catch (_: Throwable) {}
            // 1024 samples * 2 channels * 2 bytes = 4096 bytes (~21.3ms per AAC frame)
            val pcmFrameBytes = 4096
            val pcmBuffer = ByteArray(pcmFrameBytes)
            val bufferInfo = MediaCodec.BufferInfo()
            val startNano = System.nanoTime()

            while (isRecording.get()) {
                val bytesRead = try {
                    record.read(pcmBuffer, 0, pcmFrameBytes)
                } catch (_: Throwable) {
                    -1
                }

                if (bytesRead > 0) {
                    var offset = 0
                    while (offset < bytesRead && isRecording.get()) {
                        val inIndex = try {
                            codec.dequeueInputBuffer(10_000)
                        } catch (_: Throwable) {
                            -1
                        }
                        if (inIndex >= 0) {
                            val inBuffer: ByteBuffer? = try {
                                codec.getInputBuffer(inIndex)
                            } catch (_: Throwable) {
                                null
                            }
                            if (inBuffer != null) {
                                inBuffer.clear()
                                val toWrite = minOf(inBuffer.remaining(), bytesRead - offset)
                                inBuffer.put(pcmBuffer, offset, toWrite)
                                val ptsUs = (System.nanoTime() - startNano) / 1000L
                                try {
                                    codec.queueInputBuffer(inIndex, 0, toWrite, ptsUs, 0)
                                } catch (_: Throwable) {
                                    isRecording.set(false)
                                    break
                                }
                                offset += toWrite
                            } else {
                                try {
                                    codec.queueInputBuffer(inIndex, 0, 0, 0, 0)
                                } catch (_: Throwable) {}
                                break
                            }
                        } else {
                            // Drain output first if input buffers are full
                            if (!drainEncodedFrames(codec, bufferInfo, outputStream)) {
                                isRecording.set(false)
                                break
                            }
                        }
                    }

                    if (!drainEncodedFrames(codec, bufferInfo, outputStream)) {
                        break
                    }
                } else {
                    try { Thread.sleep(10) } catch (_: InterruptedException) { break }
                }
            }
        }, "Suryacast-AudioAacCapture").apply {
            priority = Thread.NORM_PRIORITY
            start()
        }
        return true
    }

    private var adtsPacketBuffer = ByteArray(4096)

    private fun drainEncodedFrames(
        codec: MediaCodec,
        bufferInfo: MediaCodec.BufferInfo,
        outputStream: OutputStream
    ): Boolean {
        var dequeueTimeoutUs = 2_000L
        while (isRecording.get()) {
            val outIndex = try {
                codec.dequeueOutputBuffer(bufferInfo, dequeueTimeoutUs)
            } catch (_: Throwable) {
                return false
            }
            dequeueTimeoutUs = 0L

            if (outIndex < 0) {
                break
            }

            val outBuffer: ByteBuffer? = try {
                codec.getOutputBuffer(outIndex)
            } catch (_: Throwable) {
                null
            }

            val isCodecConfig = (bufferInfo.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG) != 0
            if (outBuffer != null && bufferInfo.size > 0 && !isCodecConfig) {
                outBuffer.position(bufferInfo.offset)
                outBuffer.limit(bufferInfo.offset + bufferInfo.size)

                val totalLen = bufferInfo.size + ADTS_HEADER_SIZE
                if (adtsPacketBuffer.size < totalLen) {
                    adtsPacketBuffer = ByteArray(totalLen)
                }
                writeAdtsHeader(adtsPacketBuffer, 0, bufferInfo.size)
                outBuffer.get(adtsPacketBuffer, ADTS_HEADER_SIZE, bufferInfo.size)

                val pts = System.currentTimeMillis()
                try {
                    synchronized(outputStream) {
                        Protocol.writeHeader(outputStream, Protocol.TYPE_AUDIO_AAC, totalLen, pts)
                        outputStream.write(adtsPacketBuffer, 0, totalLen)
                        outputStream.flush()
                    }
                } catch (_: Exception) {
                    try { codec.releaseOutputBuffer(outIndex, false) } catch (_: Throwable) {}
                    onStreamError?.invoke("Audio connection lost")
                    return false
                }
            }

            try {
                codec.releaseOutputBuffer(outIndex, false)
            } catch (_: Throwable) {
                return false
            }
        }
        return true
    }

    fun stop() {
        isRecording.set(false)
        try {
            audioRecord?.stop()
        } catch (_: Exception) {}
        try {
            workerThread?.interrupt()
            workerThread?.join(500)
        } catch (_: Exception) {}
        workerThread = null

        try {
            audioRecord?.release()
        } catch (_: Exception) {}
        audioRecord = null

        try {
            aacCodec?.stop()
        } catch (_: Exception) {}
        try {
            aacCodec?.release()
        } catch (_: Exception) {}
        aacCodec = null
    }
}
