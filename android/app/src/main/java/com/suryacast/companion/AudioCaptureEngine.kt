package com.suryacast.companion

import android.annotation.SuppressLint
import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioPlaybackCaptureConfiguration
import android.media.AudioRecord
import android.media.projection.MediaProjection
import android.os.Build
import java.io.OutputStream
import java.util.concurrent.atomic.AtomicBoolean

class AudioCaptureEngine(
    private val onStreamError: ((String) -> Unit)? = null
) {

    companion object {
        const val SAMPLE_RATE = 48000
        const val CHANNEL_CONFIG = AudioFormat.CHANNEL_IN_STEREO
        const val AUDIO_FORMAT = AudioFormat.ENCODING_PCM_16BIT
    }

    private var audioRecord: AudioRecord? = null
    private val isRecording = AtomicBoolean(false)
    private var workerThread: Thread? = null

    @SuppressLint("MissingPermission")
    fun startCapture(mediaProjection: MediaProjection?, outputStream: OutputStream) {
        val minBufferSize = AudioRecord.getMinBufferSize(SAMPLE_RATE, CHANNEL_CONFIG, AUDIO_FORMAT)
        val bufferSize = maxOf(minBufferSize * 2, 4096)

        val record: AudioRecord = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q && mediaProjection != null) {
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
                android.media.MediaRecorder.AudioSource.MIC,
                SAMPLE_RATE,
                CHANNEL_CONFIG,
                AUDIO_FORMAT,
                bufferSize
            )
        }

        if (record.state != AudioRecord.STATE_INITIALIZED) {
            return
        }

        audioRecord = record
        record.startRecording()
        isRecording.set(true)

        workerThread = Thread({
            // 20ms chunk size for 48kHz 16-bit stereo PCM: 48000 * 2 channels * 2 bytes * 0.02s = 3840 bytes
            // Universal standard for real-time audio; halves socket packet overhead vs 10ms
            val lowLatencyChunkSize = 3840
            val audioBuffer = ByteArray(lowLatencyChunkSize)

            while (isRecording.get()) {
                val bytesRead = record.read(audioBuffer, 0, lowLatencyChunkSize)
                if (bytesRead > 0) {
                    val pts = System.currentTimeMillis()
                    try {
                        synchronized(outputStream) {
                            Protocol.writeHeader(outputStream, Protocol.TYPE_AUDIO_DATA, bytesRead, pts)
                            outputStream.write(audioBuffer, 0, bytesRead)
                            outputStream.flush()
                        }
                    } catch (e: Exception) {
                        onStreamError?.invoke("Audio connection lost")
                        break
                    }
                } else {
                    try { Thread.sleep(10) } catch (_: Exception) {}
                }
            }
        }, "Suryacast-AudioCapture").apply {
            priority = Thread.NORM_PRIORITY
            start()
        }
    }

    fun stop() {
        isRecording.set(false)
        try {
            workerThread?.interrupt()
            workerThread?.join(500)
        } catch (ignored: Exception) {}

        try {
            audioRecord?.stop()
            audioRecord?.release()
        } catch (ignored: Exception) {}

        audioRecord = null
    }
}
