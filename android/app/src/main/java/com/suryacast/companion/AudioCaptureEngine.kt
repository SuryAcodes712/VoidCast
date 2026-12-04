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
         * Exact 13 AudioAttributes usage constants from scrcpy 5.0.1 AudioPlaybackCapture,
         * covering alarm, accessibility, navigation, sonification, assistant (16), game,
         * media, notifications, ringtone, unknown, voice communication, and signalling.
         */
        val SCRCPY_PLAYBACK_USAGES = intArrayOf(
            AudioAttributes.USAGE_ALARM,                          // 4
            AudioAttributes.USAGE_ASSISTANCE_ACCESSIBILITY,       // 11
            AudioAttributes.USAGE_ASSISTANCE_NAVIGATION_GUIDANCE, // 12
            AudioAttributes.USAGE_ASSISTANCE_SONIFICATION,        // 13
            16,                                                   // USAGE_ASSISTANT
            AudioAttributes.USAGE_GAME,                           // 14
            AudioAttributes.USAGE_MEDIA,                          // 1
            AudioAttributes.USAGE_NOTIFICATION,                   // 5
            AudioAttributes.USAGE_NOTIFICATION_EVENT,             // 10
            AudioAttributes.USAGE_NOTIFICATION_RINGTONE,          // 6
            AudioAttributes.USAGE_UNKNOWN,                        // 0
            AudioAttributes.USAGE_VOICE_COMMUNICATION,            // 2
            AudioAttributes.USAGE_VOICE_COMMUNICATION_SIGNALLING  // 3
        )

        val VOICE_COMM_PLAYBACK_USAGES = intArrayOf(
            AudioAttributes.USAGE_VOICE_COMMUNICATION,
            AudioAttributes.USAGE_VOICE_COMMUNICATION_SIGNALLING
        )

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

    private data class AudioPolicyCaptureHandle(
        val record: AudioRecord,
        val cleanup: () -> Unit
    )

    /**
     * Builds and registers an AudioPolicy loopback mix matching scrcpy 5.0.1 `AudioPlaybackCapture`:
     * sets `MIX_ROLE_PLAYERS`, adds each usage via `addMixRule` (with `addRule` fallback),
     * enables `voiceCommunicationCaptureAllowed(true)`, configures 48kHz stereo PCM16 format,
     * registers via `AudioManager.registerAudioPolicyStatic` (with `registerAudioPolicy` fallback),
     * and returns the created `AudioRecord` sink plus an unregistration handle.
     */
    @SuppressLint("PrivateApi", "DiscouragedPrivateApi")
    private fun openAudioPolicyLoopbackCapture(
        shellContext: Context,
        usages: IntArray,
        voiceCommAllowed: Boolean
    ): AudioPolicyCaptureHandle? {
        var audioManagerObj: Any? = null
        var registeredPolicy: Any? = null
        var policyClass: Class<*>? = null

        fun cleanupPolicy() {
            val am = audioManagerObj ?: return
            val pol = registeredPolicy ?: return
            val pCls = policyClass ?: return
            audioManagerObj = null
            registeredPolicy = null
            try {
                am.javaClass.getMethod("unregisterAudioPolicy", pCls).invoke(am, pol)
            } catch (_: Throwable) {
                try {
                    am.javaClass.getMethod("unregisterAudioPolicyAsync", pCls).invoke(am, pol)
                } catch (_: Throwable) {}
            }
        }

        return try {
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
            try {
                val mixRolePlayers = mixingRuleClass.getField("MIX_ROLE_PLAYERS").getInt(null)
                mixingRuleBuilderClass.getMethod("setTargetMixRole", Int::class.javaPrimitiveType)
                    .invoke(ruleBuilder, mixRolePlayers)
            } catch (_: Throwable) {}

            val addMixRuleMethod = try {
                mixingRuleBuilderClass.getMethod("addMixRule", Int::class.javaPrimitiveType, Any::class.java)
            } catch (_: Throwable) {
                null
            }
            val addRuleMethod = if (addMixRuleMethod == null) {
                mixingRuleBuilderClass.getMethod("addRule", AudioAttributes::class.java, Int::class.javaPrimitiveType)
            } else {
                null
            }

            for (usage in usages) {
                val attr = AudioAttributes.Builder().setUsage(usage).build()
                if (addMixRuleMethod != null) {
                    addMixRuleMethod.invoke(ruleBuilder, ruleMatchUsage, attr)
                } else {
                    addRuleMethod!!.invoke(ruleBuilder, attr, ruleMatchUsage)
                }
            }

            if (voiceCommAllowed) {
                try {
                    mixingRuleBuilderClass
                        .getMethod("voiceCommunicationCaptureAllowed", Boolean::class.javaPrimitiveType)
                        .invoke(ruleBuilder, true)
                } catch (_: Throwable) {}
            }

            val mixingRule = mixingRuleBuilderClass.getMethod("build").invoke(ruleBuilder)

            val outFormat = AudioFormat.Builder()
                .setEncoding(AUDIO_FORMAT)
                .setSampleRate(SAMPLE_RATE)
                .setChannelMask(CHANNEL_CONFIG) // 12 == stereo mask used by scrcpy AudioConfig
                .build()

            val mixBuilder = mixBuilderClass.getConstructor(mixingRuleClass).newInstance(mixingRule)
            mixBuilderClass.getMethod("setFormat", AudioFormat::class.java).invoke(mixBuilder, outFormat)
            mixBuilderClass.getMethod("setRouteFlags", Int::class.javaPrimitiveType).invoke(mixBuilder, routeFlagLoopBack)
            val audioMix = mixBuilderClass.getMethod("build").invoke(mixBuilder)

            val policyBuilder = policyBuilderClass.getConstructor(Context::class.java).newInstance(shellContext)
            policyBuilderClass.getMethod("addMix", mixClass).invoke(policyBuilder, audioMix)
            val audioPolicy = policyBuilderClass.getMethod("build").invoke(policyBuilder)!!

            val am = shellContext.getSystemService(Context.AUDIO_SERVICE)
                ?: throw IllegalStateException("Context.getSystemService(AUDIO_SERVICE) returned null")
            audioManagerObj = am

            val regResult = try {
                val staticRegMethod = AudioManager::class.java.getDeclaredMethod("registerAudioPolicyStatic", pCls)
                staticRegMethod.isAccessible = true
                staticRegMethod.invoke(null, audioPolicy) as Int
            } catch (_: NoSuchMethodException) {
                am.javaClass.getMethod("registerAudioPolicy", pCls).invoke(am, audioPolicy) as Int
            }
            if (regResult != 0) {
                throw IllegalStateException("registerAudioPolicyStatic/registerAudioPolicy returned $regResult")
            }
            registeredPolicy = audioPolicy

            val record = pCls.getMethod("createAudioRecordSink", mixClass)
                .invoke(audioPolicy, audioMix) as? AudioRecord
                ?: throw IllegalStateException("createAudioRecordSink returned null")
            if (record.state != AudioRecord.STATE_INITIALIZED) {
                try { record.release() } catch (_: Exception) {}
                cleanupPolicy()
                return null
            }

            AudioPolicyCaptureHandle(record, ::cleanupPolicy)
        } catch (t: Throwable) {
            System.err.println("AudioPolicy loopback setup failed: ${t.javaClass.simpleName}: ${t.message}")
            cleanupPolicy()
            null
        }
    }

    /**
     * Captures device playback audio via Android's hidden AudioPolicy loopback API (`ROUTE_FLAG_LOOP_BACK`),
     * matching `scrcpy --audio-source=playback`: redirects media/game/VoIP playback to the returned sink
     * and keeps the phone speaker silent. Requires shell (`uid=2000`) with MODIFY_AUDIO_ROUTING.
     */
    fun startAudioPolicyPlaybackCapture(shellContext: Context, outputStream: OutputStream): Boolean {
        if (isRecording.get()) return false
        val handle = openAudioPolicyLoopbackCapture(
            shellContext = shellContext,
            usages = SCRCPY_PLAYBACK_USAGES,
            voiceCommAllowed = true
        ) ?: return false

        val started = startWithAudioRecord(
            record = handle.record,
            outputStream = outputStream,
            extraCleanup = handle.cleanup
        )
        if (!started) {
            handle.cleanup()
        }
        return started
    }

    @SuppressLint("MissingPermission", "PrivateApi", "DiscouragedPrivateApi")
    private fun createAudioRecordWorkaround(
        audioSource: Int,
        sampleRate: Int,
        channelConfig: Int,
        channelCount: Int,
        channelMask: Int,
        encoding: Int,
        shellContext: Context?
    ): AudioRecord? {
        return try {
            val arClass = AudioRecord::class.java
            val ctor = arClass.getDeclaredConstructor(Long::class.javaPrimitiveType)
            ctor.isAccessible = true
            val record = ctor.newInstance(0L)

            val recordingStateField = arClass.getDeclaredField("mRecordingState")
            recordingStateField.isAccessible = true
            recordingStateField.set(record, AudioRecord.RECORDSTATE_STOPPED)

            val looper = android.os.Looper.myLooper() ?: android.os.Looper.getMainLooper()
            val looperField = arClass.getDeclaredField("mInitializationLooper")
            looperField.isAccessible = true
            looperField.set(record, looper)

            val attrBuilder = AudioAttributes.Builder()
            val presetMethod = AudioAttributes.Builder::class.java.getMethod("setInternalCapturePreset", Int::class.javaPrimitiveType)
            presetMethod.invoke(attrBuilder, audioSource)
            val attrs = attrBuilder.build()
            val attrField = arClass.getDeclaredField("mAudioAttributes")
            attrField.isAccessible = true
            attrField.set(record, attrs)

            val paramCheck = arClass.getDeclaredMethod(
                "audioParamCheck",
                Int::class.javaPrimitiveType,
                Int::class.javaPrimitiveType,
                Int::class.javaPrimitiveType
            )
            paramCheck.isAccessible = true
            paramCheck.invoke(record, audioSource, sampleRate, encoding)

            val chanCountField = arClass.getDeclaredField("mChannelCount")
            chanCountField.isAccessible = true
            chanCountField.set(record, channelCount)

            val chanMaskField = arClass.getDeclaredField("mChannelMask")
            chanMaskField.isAccessible = true
            chanMaskField.set(record, channelMask)

            val minBuf = AudioRecord.getMinBufferSize(sampleRate, channelConfig, encoding)
            val buffSize = if (minBuf > 0) minBuf * 8 else 32768
            val buffCheck = arClass.getDeclaredMethod("audioBuffSizeCheck", Int::class.javaPrimitiveType)
            buffCheck.isAccessible = true
            buffCheck.invoke(record, buffSize)

            val sampleRateOut = intArrayOf(sampleRate)
            val sessionOut = intArrayOf(0)
            val intArrClass = IntArray::class.java
            var scopedParcelState: AutoCloseable? = null
            val status: Int = try {
                if (Build.VERSION.SDK_INT < Build.VERSION_CODES.S) {
                    val nativeSetup = arClass.getDeclaredMethod(
                        "native_setup",
                        Any::class.java,
                        Any::class.java,
                        intArrClass,
                        Int::class.javaPrimitiveType,
                        Int::class.javaPrimitiveType,
                        Int::class.javaPrimitiveType,
                        Int::class.javaPrimitiveType,
                        intArrClass,
                        String::class.java,
                        Long::class.javaPrimitiveType
                    )
                    nativeSetup.isAccessible = true
                    nativeSetup.invoke(
                        record,
                        java.lang.ref.WeakReference(record),
                        attrs,
                        sampleRateOut,
                        channelMask,
                        0,
                        record.audioFormat,
                        buffSize,
                        sessionOut,
                        shellContext?.opPackageName ?: "com.android.shell",
                        0L
                    ) as Int
                } else {
                    val attrSource = shellContext?.attributionSource
                        ?: android.content.AttributionSource.Builder(android.os.Process.myUid())
                            .setPackageName("com.android.shell")
                            .build()
                    val scopedMethod = android.content.AttributionSource::class.java.getDeclaredMethod("asScopedParcelState")
                    scopedMethod.isAccessible = true
                    val scoped = scopedMethod.invoke(attrSource) as AutoCloseable
                    scopedParcelState = scoped
                    val getParcelMethod = scoped.javaClass.getDeclaredMethod("getParcel")
                    val parcel = getParcelMethod.invoke(scoped) as android.os.Parcel

                    if (Build.VERSION.SDK_INT < 34) {
                        val nativeSetup = arClass.getDeclaredMethod(
                            "native_setup",
                            Any::class.java,
                            Any::class.java,
                            intArrClass,
                            Int::class.javaPrimitiveType,
                            Int::class.javaPrimitiveType,
                            Int::class.javaPrimitiveType,
                            Int::class.javaPrimitiveType,
                            intArrClass,
                            android.os.Parcel::class.java,
                            Long::class.javaPrimitiveType,
                            Int::class.javaPrimitiveType
                        )
                        nativeSetup.isAccessible = true
                        nativeSetup.invoke(
                            record,
                            java.lang.ref.WeakReference(record),
                            attrs,
                            sampleRateOut,
                            channelMask,
                            0,
                            record.audioFormat,
                            buffSize,
                            sessionOut,
                            parcel,
                            0L,
                            0
                        ) as Int
                    } else {
                        val nativeSetup = arClass.getDeclaredMethod(
                            "native_setup",
                            Any::class.java,
                            Any::class.java,
                            intArrClass,
                            Int::class.javaPrimitiveType,
                            Int::class.javaPrimitiveType,
                            Int::class.javaPrimitiveType,
                            Int::class.javaPrimitiveType,
                            intArrClass,
                            android.os.Parcel::class.java,
                            Long::class.javaPrimitiveType,
                            Int::class.javaPrimitiveType,
                            Int::class.javaPrimitiveType
                        )
                        nativeSetup.isAccessible = true
                        nativeSetup.invoke(
                            record,
                            java.lang.ref.WeakReference(record),
                            attrs,
                            sampleRateOut,
                            channelMask,
                            0,
                            record.audioFormat,
                            buffSize,
                            sessionOut,
                            parcel,
                            0L,
                            0,
                            0
                        ) as Int
                    }
                }
            } finally {
                try { scopedParcelState?.close() } catch (_: Throwable) {}
            }

            if (status != 0) {
                System.err.println("Workarounds.createAudioRecord native_setup error=$status")
                return null
            }

            arClass.getDeclaredField("mSampleRate").apply { isAccessible = true; set(record, sampleRateOut[0]) }
            arClass.getDeclaredField("mSessionId").apply { isAccessible = true; set(record, sessionOut[0]) }
            arClass.getDeclaredField("mState").apply { isAccessible = true; set(record, AudioRecord.STATE_INITIALIZED) }
            record
        } catch (t: Throwable) {
            System.err.println("Workarounds.createAudioRecord failed: ${t.javaClass.simpleName}: ${t.message}")
            null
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
        val bufferSize = maxOf(minBufferSize * 8, 8192)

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
        } catch (npe: NullPointerException) {
            // scrcpy Android 11/12 quirk workaround when AudioRecord.Builder hits null ActivityThread fields
            createAudioRecordWorkaround(
                audioSource = MediaRecorder.AudioSource.REMOTE_SUBMIX,
                sampleRate = SAMPLE_RATE,
                channelConfig = CHANNEL_CONFIG,
                channelCount = CHANNEL_COUNT,
                channelMask = CHANNEL_CONFIG,
                encoding = AUDIO_FORMAT,
                shellContext = shellContext
            ) ?: return false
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
            // Capture only remote party downlink audio; never loop local mic back into PC earphones.
            startAuxAudioSource(MediaRecorder.AudioSource.VOICE_DOWNLINK, shellContext)?.let {
                activeCallSources.add(it)
            }
        } else {
            // VoIP / in-game voice chat (MODE_IN_COMMUNICATION):
            // Capture remote friend's playback audio via scrcpy-style AudioPolicy (or VOICE_DOWNLINK fallback)
            // without looping the user's own local microphone back into their PC earphones.
            val commPolicy = startAuxVoiceCommPolicySource(shellContext)
            if (commPolicy != null) {
                activeCallSources.add(commPolicy)
            } else {
                startAuxAudioSource(MediaRecorder.AudioSource.VOICE_DOWNLINK, shellContext)?.let {
                    activeCallSources.add(it)
                }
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
        val handle = openAudioPolicyLoopbackCapture(
            shellContext = shellContext,
            usages = VOICE_COMM_PLAYBACK_USAGES,
            voiceCommAllowed = true
        ) ?: return null

        val aux = AuxPcmSource(handle.record, is16kMono = false, onCleanup = handle.cleanup)
        if (!aux.start()) {
            aux.stop()
            return null
        }
        return aux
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
