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

class AudioCaptureEngine {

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
            val audioBuffer = ByteArray(bufferSize)
            while (isRecording.get()) {
                val bytesRead = record.read(audioBuffer, 0, audioBuffer.size)
                if (bytesRead > 0) {
                    val pts = System.currentTimeMillis()
                    try {
                        synchronized(outputStream) {
                            Protocol.writeHeader(outputStream, Protocol.TYPE_AUDIO_DATA, bytesRead, pts)
                            outputStream.write(audioBuffer, 0, bytesRead)
                            outputStream.flush()
                        }
                    } catch (e: Exception) {
                        break
                    }
                }
            }
        }, "Suryacast-AudioCapture").apply {
            priority = Thread.NORM_PRIORITY + 1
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
