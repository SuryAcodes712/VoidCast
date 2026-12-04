package com.suryacast.companion

import android.annotation.SuppressLint
import android.content.Context
import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioManager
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

        /**
         * Saturating PCM16 little-endian addition: mixes `aux` into `target` in place without wrapping distortion.
         */
        fun mixPcm16InPlace(target: ByteArray, aux: ByteArray, byteCount: Int) {
            val limit = minOf(byteCount, target.size, aux.size) and 1.inv()
            var i = 0
            while (i < limit) {
                val s1 = (target[i].toInt() and 0xFF) or (target[i + 1].toInt() shl 8)
                val s2 = (aux[i].toInt() and 0xFF) or (aux[i + 1].toInt() shl 8)
                val mixed = (s1 + s2).coerceIn(-32768, 32767)
                target[i] = (mixed and 0xFF).toByte()
                target[i + 1] = ((mixed ushr 8) and 0xFF).toByte()
                i += 2
            }
        }

        /**
         * Upsamples 16 kHz mono 16-bit PCM to 48 kHz stereo 16-bit PCM (3x frames * 2 channels = 6x bytes).
         */
        fun upsample16kMonoTo48kStereo(src: ByteArray, srcBytes: Int, dst: ByteArray): Int {
            val sampleCount = (minOf(srcBytes, src.size) and 1.inv()) / 2
            var outOffset = 0
            for (s in 0 until sampleCount) {
                if (outOffset + 12 > dst.size) break
                val lo = src[s * 2]
                val hi = src[s * 2 + 1]
                for (rep in 0 until 3) {
                    dst[outOffset++] = lo
                    dst[outOffset++] = hi
                    dst[outOffset++] = lo
                    dst[outOffset++] = hi
                }
            }
            return outOffset
        }
    }

    private var audioRecord: AudioRecord? = null
    private var aacCodec: MediaCodec? = null
    private val isRecording = AtomicBoolean(false)
    private var workerThread: Thread? = null
    private var onStopCleanup: (() -> Unit)? = null
    private val activeCallSources = mutableListOf<AuxPcmSource>()
    private var activeCallMode: Int = AudioManager.MODE_NORMAL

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

        return startWithAudioRecord(record, outputStream, callContext = shellContext)
    }

    private fun startWithAudioRecord(
        record: AudioRecord,
        outputStream: OutputStream,
        callContext: Context? = null,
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

        val audioManager = callContext?.let {
            try { it.getSystemService(Context.AUDIO_SERVICE) as? AudioManager } catch (_: Throwable) { null }
        }

        workerThread = Thread({
            try {
                android.os.Process.setThreadPriority(android.os.Process.THREAD_PRIORITY_URGENT_AUDIO)
            } catch (_: Throwable) {}
            // 1024 samples * 2 channels * 2 bytes = 4096 bytes (~21.3ms per AAC frame)
            val pcmFrameBytes = 4096
            val pcmBuffer = ByteArray(pcmFrameBytes)
            val auxScratch = ByteArray(pcmFrameBytes)
            val bufferInfo = MediaCodec.BufferInfo()
            val startNano = System.nanoTime()
            var modePollCounter = 0

            while (isRecording.get()) {
                if (audioManager != null && callContext != null && (modePollCounter++ % 12 == 0)) {
                    val mode = try { audioManager.mode } catch (_: Throwable) { AudioManager.MODE_NORMAL }
                    syncCallAuxSources(mode, callContext)
                }

                val bytesRead = try {
                    record.read(pcmBuffer, 0, pcmFrameBytes)
                } catch (_: Throwable) {
                    -1
                }

                if (bytesRead > 0) {
                    if (activeCallSources.isNotEmpty()) {
                        for (src in activeCallSources) {
                            val auxBytes = src.readAvailable(auxScratch, bytesRead)
                            if (auxBytes > 0) {
                                mixPcm16InPlace(pcmBuffer, auxScratch, auxBytes)
                            }
                        }
                    }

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

        stopCallAuxSources()
    }

    private fun syncCallAuxSources(mode: Int, shellContext: Context) {
        val wantCall = (mode == AudioManager.MODE_IN_CALL || mode == AudioManager.MODE_IN_COMMUNICATION)
        val normalizedMode = if (wantCall) mode else AudioManager.MODE_NORMAL
        if (normalizedMode == activeCallMode) return

        stopCallAuxSources()
        activeCallMode = normalizedMode
        if (!wantCall) return

        if (normalizedMode == AudioManager.MODE_IN_CALL) {
            // Cellular call: VOICE_CALL captures uplink + downlink where permitted; fall back to VOICE_DOWNLINK + MIC.
            val voiceCall = startAuxAudioSource(MediaRecorder.AudioSource.VOICE_CALL, shellContext)
            if (voiceCall != null) {
                activeCallSources.add(voiceCall)
            } else {
                startAuxAudioSource(MediaRecorder.AudioSource.VOICE_DOWNLINK, shellContext)?.let { activeCallSources.add(it) }
                startAuxMicSource(shellContext)?.let { activeCallSources.add(it) }
            }
        } else {
            // VoIP / in-game voice chat (MODE_IN_COMMUNICATION):
            // 1) Local user's mic (VOICE_RECOGNITION avoids disturbing active AEC, with MIC fallback)
            startAuxMicSource(shellContext)?.let { activeCallSources.add(it) }
            // 2) Remote caller voice: try Voice Comm AudioPolicy (16kHz mono where supported by HAL) or VOICE_DOWNLINK
            val commPolicy = startAuxVoiceCommPolicySource(shellContext)
            if (commPolicy != null) {
                activeCallSources.add(commPolicy)
            } else {
                startAuxAudioSource(MediaRecorder.AudioSource.VOICE_DOWNLINK, shellContext)?.let { activeCallSources.add(it) }
            }
        }
    }

    private fun stopCallAuxSources() {
        for (src in activeCallSources) {
            try { src.stop() } catch (_: Throwable) {}
        }
        activeCallSources.clear()
        activeCallMode = AudioManager.MODE_NORMAL
    }

    private fun startAuxMicSource(shellContext: Context): AuxPcmSource? {
        return startAuxAudioSource(MediaRecorder.AudioSource.VOICE_RECOGNITION, shellContext)
            ?: startAuxAudioSource(MediaRecorder.AudioSource.MIC, shellContext)
    }

    @SuppressLint("MissingPermission")
    private fun startAuxAudioSource(audioSource: Int, shellContext: Context): AuxPcmSource? {
        return try {
            val minBuf = AudioRecord.getMinBufferSize(SAMPLE_RATE, CHANNEL_CONFIG, AUDIO_FORMAT)
            if (minBuf <= 0) return null
            val bufferSize = maxOf(minBuf * 2, 8192)
            val audioFormat = AudioFormat.Builder()
                .setEncoding(AUDIO_FORMAT)
                .setSampleRate(SAMPLE_RATE)
                .setChannelMask(CHANNEL_CONFIG)
                .build()
            val builder = AudioRecord.Builder()
                .setAudioSource(audioSource)
                .setAudioFormat(audioFormat)
                .setBufferSizeInBytes(bufferSize)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
                builder.setContext(shellContext)
            }
            val rec = builder.build()
            if (rec.state != AudioRecord.STATE_INITIALIZED) {
                try { rec.release() } catch (_: Exception) {}
                return null
            }
            val aux = AuxPcmSource(rec, is16kMono = false, onCleanup = null)
            if (!aux.start()) {
                aux.stop()
                return null
            }
            aux
        } catch (_: Throwable) {
            null
        }
    }

    private fun startAuxVoiceCommPolicySource(shellContext: Context): AuxPcmSource? {
        var amObj: Any? = null
        var polObj: Any? = null
        var polClass: Class<*>? = null

        fun cleanup() {
            val am = amObj ?: return
            val pol = polObj ?: return
            val cls = polClass ?: return
            amObj = null
            polObj = null
            try { am.javaClass.getMethod("unregisterAudioPolicy", cls).invoke(am, pol) } catch (_: Throwable) {}
        }

        return try {
            val mixingRuleClass = Class.forName("android.media.audiopolicy.AudioMixingRule")
            val ruleBuilderClass = Class.forName("android.media.audiopolicy.AudioMixingRule\$Builder")
            val mixClass = Class.forName("android.media.audiopolicy.AudioMix")
            val mixBuilderClass = Class.forName("android.media.audiopolicy.AudioMix\$Builder")
            val pCls = Class.forName("android.media.audiopolicy.AudioPolicy")
            val policyBuilderClass = Class.forName("android.media.audiopolicy.AudioPolicy\$Builder")
            polClass = pCls

            val ruleMatchUsage = mixingRuleClass.getField("RULE_MATCH_ATTRIBUTE_USAGE").getInt(null)
            val routeFlagLoopBack = mixClass.getField("ROUTE_FLAG_LOOP_BACK").getInt(null)
            val rb = ruleBuilderClass.getConstructor().newInstance()
            try { ruleBuilderClass.getMethod("allowPrivilegedPlaybackCapture", Boolean::class.javaPrimitiveType).invoke(rb, true) } catch (_: Throwable) {}
            try { ruleBuilderClass.getMethod("voiceCommunicationCaptureAllowed", Boolean::class.javaPrimitiveType).invoke(rb, true) } catch (_: Throwable) {}
            val attr = AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_VOICE_COMMUNICATION).build()
            ruleBuilderClass.getMethod("addRule", AudioAttributes::class.java, Int::class.javaPrimitiveType)
                .invoke(rb, attr, ruleMatchUsage)
            val rule = ruleBuilderClass.getMethod("build").invoke(rb)

            val outFmt = AudioFormat.Builder()
                .setEncoding(AUDIO_FORMAT)
                .setSampleRate(16000)
                .setChannelMask(AudioFormat.CHANNEL_OUT_MONO)
                .build()
            val mb = mixBuilderClass.getConstructor(mixingRuleClass).newInstance(rule)
            mixBuilderClass.getMethod("setFormat", AudioFormat::class.java).invoke(mb, outFmt)
            mixBuilderClass.getMethod("setRouteFlags", Int::class.javaPrimitiveType).invoke(mb, routeFlagLoopBack)
            val mix = mixBuilderClass.getMethod("build").invoke(mb)

            val pb = policyBuilderClass.getConstructor(Context::class.java).newInstance(shellContext)
            policyBuilderClass.getMethod("addMix", mixClass).invoke(pb, mix)
            val policy = policyBuilderClass.getMethod("build").invoke(pb)!!

            val am = shellContext.getSystemService(Context.AUDIO_SERVICE) ?: return null
            val reg = am.javaClass.getMethod("registerAudioPolicy", pCls).invoke(am, policy) as Int
            if (reg != 0) return null
            amObj = am
            polObj = policy

            val rec = pCls.getMethod("createAudioRecordSink", mixClass).invoke(policy, mix) as? AudioRecord
            if (rec == null || rec.state != AudioRecord.STATE_INITIALIZED) {
                try { rec?.release() } catch (_: Exception) {}
                cleanup()
                return null
            }
            val aux = AuxPcmSource(rec, is16kMono = true, onCleanup = ::cleanup)
            if (!aux.start()) {
                aux.stop()
                return null
            }
            aux
        } catch (_: Throwable) {
            cleanup()
            null
        }
    }

    private class AuxPcmSource(
        private val record: AudioRecord,
        private val is16kMono: Boolean,
        private val onCleanup: (() -> Unit)?
    ) {
        private val running = AtomicBoolean(false)
        private val ringLock = Any()
        private val ring = ByteArray(8192) // ~42ms cap at 48kHz stereo
        private var ringHead = 0
        private var ringCount = 0
        private var thread: Thread? = null

        fun start(): Boolean {
            try {
                record.startRecording()
            } catch (_: Throwable) {
                return false
            }
            running.set(true)
            thread = Thread({
                try { android.os.Process.setThreadPriority(android.os.Process.THREAD_PRIORITY_AUDIO) } catch (_: Throwable) {}
                val readBuf = ByteArray(if (is16kMono) 640 else 4096)
                val upBuf = if (is16kMono) ByteArray(readBuf.size * 6) else readBuf
                while (running.get()) {
                    val n = try {
                        record.read(readBuf, 0, readBuf.size)
                    } catch (_: Throwable) {
                        -1
                    }
                    if (n > 0) {
                        val stereoBytes = if (is16kMono) {
                            upsample16kMonoTo48kStereo(readBuf, n, upBuf)
                        } else {
                            n and 3.inv()
                        }
                        if (stereoBytes > 0) {
                            pushBytes(upBuf, stereoBytes)
                        }
                    } else if (n < 0) {
                        break
                    } else {
                        try { Thread.sleep(5) } catch (_: InterruptedException) { break }
                    }
                }
            }, "Suryacast-AuxAudio").apply {
                isDaemon = true
                start()
            }
            return true
        }

        private fun pushBytes(src: ByteArray, len: Int) {
            val count = minOf(len, ring.size) and 3.inv()
            if (count <= 0) return
            synchronized(ringLock) {
                // Keep only most recent ~42ms to prevent call mix latency drift
                val overflow = (ringCount + count) - ring.size
                if (overflow > 0) {
                    val drop = overflow and 3.inv()
                    val actualDrop = minOf(drop, ringCount)
                    ringHead = (ringHead + actualDrop) % ring.size
                    ringCount -= actualDrop
                }
                val tail = (ringHead + ringCount) % ring.size
                val first = minOf(count, ring.size - tail)
                System.arraycopy(src, 0, ring, tail, first)
                if (first < count) {
                    System.arraycopy(src, first, ring, 0, count - first)
                }
                ringCount += count
            }
        }

        fun readAvailable(dst: ByteArray, maxBytes: Int): Int {
            synchronized(ringLock) {
                val n = minOf(maxBytes, ringCount, dst.size) and 3.inv()
                if (n <= 0) return 0
                val first = minOf(n, ring.size - ringHead)
                System.arraycopy(ring, ringHead, dst, 0, first)
                if (first < n) {
                    System.arraycopy(ring, 0, dst, first, n - first)
                }
                ringHead = (ringHead + n) % ring.size
                ringCount -= n
                return n
            }
        }

        fun stop() {
            running.set(false)
            try { record.stop() } catch (_: Exception) {}
            try { thread?.interrupt() } catch (_: Exception) {}
            try { thread?.join(300) } catch (_: Exception) {}
            thread = null
            try { record.release() } catch (_: Exception) {}
            try { onCleanup?.invoke() } catch (_: Throwable) {}
        }
    }
}
