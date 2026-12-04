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
    private var onStopCleanup: (() -> Unit)? = null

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

    /**
     * Captures device playback audio via Android's hidden AudioPolicy loopback API (`ROUTE_FLAG_LOOP_BACK`),
     * matching `scrcpy --audio-source=playback`: redirects media/game audio to the returned sink
     * and keeps the phone speaker silent. Requires shell (`uid=2000`) with MODIFY_AUDIO_ROUTING.
     */
    fun startAudioPolicyPlaybackCapture(shellContext: Context, outputStream: OutputStream): Boolean {
        if (isRecording.get()) return false

        var registeredAudioManager: Any? = null
        var registeredPolicy: Any? = null
        var policyClass: Class<*>? = null

        fun cleanupPolicy() {
            val am = registeredAudioManager ?: return
            val pol = registeredPolicy ?: return
            val pCls = policyClass ?: return
            registeredAudioManager = null
            registeredPolicy = null
            try {
                am.javaClass.getMethod("unregisterAudioPolicy", pCls).invoke(am, pol)
            } catch (_: Throwable) {
                try {
                    am.javaClass.getMethod("unregisterAudioPolicyAsync", pCls).invoke(am, pol)
                } catch (_: Throwable) {}
            }
        }

        try {
            val mixingRuleClass = Class.forName("android.media.audiopolicy.AudioMixingRule")
            val mixingRuleBuilderClass = Class.forName("android.media.audiopolicy.AudioMixingRule\$Builder")
            val mixClass = Class.forName("android.media.audiopolicy.AudioMix")
            val mixBuilderClass = Class.forName("android.media.audiopolicy.AudioMix\$Builder")
            val pCls = Class.forName("android.media.audiopolicy.AudioPolicy")
            val policyBuilderClass = Class.forName("android.media.audiopolicy.AudioPolicy\$Builder")
            policyClass = pCls

            val ruleMatchUsage = mixingRuleClass.getField("RULE_MATCH_ATTRIBUTE_USAGE").getInt(null)
            val routeFlagLoopBack = mixClass.getField("ROUTE_FLAG_LOOP_BACK").getInt(null)

            val ruleBuilder = mixingRuleBuilderClass.getConstructor().newInstance()
            val addRuleMethod = mixingRuleBuilderClass.getMethod("addRule", AudioAttributes::class.java, Int::class.javaPrimitiveType)
            for (usage in intArrayOf(
                AudioAttributes.USAGE_MEDIA,
                AudioAttributes.USAGE_GAME,
                AudioAttributes.USAGE_UNKNOWN
            )) {
                val attr = AudioAttributes.Builder().setUsage(usage).build()
                addRuleMethod.invoke(ruleBuilder, attr, ruleMatchUsage)
            }
            val mixingRule = mixingRuleBuilderClass.getMethod("build").invoke(ruleBuilder)

            val outFormat = AudioFormat.Builder()
                .setEncoding(AUDIO_FORMAT)
                .setSampleRate(SAMPLE_RATE)
                .setChannelMask(AudioFormat.CHANNEL_OUT_STEREO)
                .build()

            val mixBuilder = mixBuilderClass.getConstructor(mixingRuleClass).newInstance(mixingRule)
            mixBuilderClass.getMethod("setFormat", AudioFormat::class.java).invoke(mixBuilder, outFormat)
            mixBuilderClass.getMethod("setRouteFlags", Int::class.javaPrimitiveType).invoke(mixBuilder, routeFlagLoopBack)
            val audioMix = mixBuilderClass.getMethod("build").invoke(mixBuilder)

            val policyBuilder = policyBuilderClass.getConstructor(Context::class.java).newInstance(shellContext)
            policyBuilderClass.getMethod("addMix", mixClass).invoke(policyBuilder, audioMix)
            val audioPolicy = policyBuilderClass.getMethod("build").invoke(policyBuilder)!!

            val audioManager = shellContext.getSystemService(Context.AUDIO_SERVICE)
                ?: throw IllegalStateException("Context.getSystemService(AUDIO_SERVICE) returned null")

            val regResult = audioManager.javaClass
                .getMethod("registerAudioPolicy", pCls)
                .invoke(audioManager, audioPolicy) as Int
            if (regResult != 0) {
                throw IllegalStateException("registerAudioPolicy returned error code $regResult")
            }

            registeredAudioManager = audioManager
            registeredPolicy = audioPolicy

            val record = pCls.getMethod("createAudioRecordSink", mixClass)
                .invoke(audioPolicy, audioMix) as? AudioRecord
                ?: throw IllegalStateException("createAudioRecordSink returned null")

            val started = startWithAudioRecord(record, outputStream) {
                cleanupPolicy()
            }
            if (!started) {
                cleanupPolicy()
            }
            return started
        } catch (t: Throwable) {
            System.err.println("AudioPolicy playback capture failed: ${t.javaClass.simpleName}: ${t.message}")
            t.printStackTrace(System.err)
            cleanupPolicy()
            return false
        }
    }

    @SuppressLint("MissingPermission")
    fun startRemoteSubmixCapture(shellContext: Context?, outputStream: OutputStream): Boolean {
        if (isRecording.get()) return false

        val minBufferSize = AudioRecord.getMinBufferSize(SAMPLE_RATE, CHANNEL_CONFIG, AUDIO_FORMAT)
        if (minBufferSize <= 0) {
            System.err.println("REMOTE_SUBMIX getMinBufferSize returned $minBufferSize")
            return false
        }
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
        } catch (t: Throwable) {
            System.err.println("REMOTE_SUBMIX AudioRecord.Builder failed: ${t.javaClass.simpleName}: ${t.message}")
            t.printStackTrace(System.err)
            return false
        }

        return startWithAudioRecord(record, outputStream)
    }

    private fun startWithAudioRecord(
        record: AudioRecord,
        outputStream: OutputStream,
        extraCleanup: (() -> Unit)? = null
    ): Boolean {
        if (record.state != AudioRecord.STATE_INITIALIZED) {
            System.err.println("AudioRecord not initialized (state=${record.state})")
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
        } catch (t: Throwable) {
            System.err.println("AAC MediaCodec init failed: ${t.javaClass.simpleName}: ${t.message}")
            t.printStackTrace(System.err)
            try { record.release() } catch (_: Exception) {}
            return false
        }

        audioRecord = record
        aacCodec = codec
        onStopCleanup = extraCleanup

        try {
            record.startRecording()
        } catch (t: Throwable) {
            System.err.println("AudioRecord.startRecording failed: ${t.javaClass.simpleName}: ${t.message}")
            t.printStackTrace(System.err)
            onStopCleanup = null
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

        val extraCleanup = onStopCleanup
        onStopCleanup = null
        try {
            extraCleanup?.invoke()
        } catch (_: Throwable) {}
    }
}
