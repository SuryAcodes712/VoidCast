package com.suryacast.companion

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.Service
import android.content.Context
import android.content.Intent
import android.hardware.display.DisplayManager
import android.hardware.display.VirtualDisplay
import android.media.projection.MediaProjection
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.IBinder
import androidx.core.app.NotificationCompat
import java.io.InputStream
import java.io.OutputStream
import java.net.Socket
import java.util.concurrent.atomic.AtomicBoolean

class ScreenCaptureService : Service() {

    companion object {
        const val CHANNEL_ID = "suryacast_stream_channel"
        const val NOTIFICATION_ID = 1001

        const val ACTION_START = "com.suryacast.companion.action.START"
        const val ACTION_STOP = "com.suryacast.companion.action.STOP"

        const val EXTRA_RESULT_CODE = "extra_result_code"
        const val EXTRA_DATA_INTENT = "extra_data_intent"
        const val EXTRA_HOST = "extra_host"
        const val EXTRA_PORT = "extra_port"
        const val EXTRA_WIDTH = "extra_width"
        const val EXTRA_HEIGHT = "extra_height"
        const val EXTRA_DPI = "extra_dpi"
        const val EXTRA_FPS = "extra_fps"
        const val EXTRA_CODEC = "extra_codec"
    }

    private var mediaProjection: MediaProjection? = null
    private var virtualDisplay: VirtualDisplay? = null
    private var videoEncoder: VideoEncoder? = null
    private var audioEngine: AudioCaptureEngine? = null

    private var socket: Socket? = null
    private val isRunning = AtomicBoolean(false)
    private var controlThread: Thread? = null

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        createNotificationChannel()
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (intent == null) return START_NOT_STICKY

        when (intent.action) {
            ACTION_STOP -> {
                stopStreaming()
                stopForeground(STOP_FOREGROUND_REMOVE)
                stopSelf()
            }
            ACTION_START -> {
                val resultCode = intent.getIntExtra(EXTRA_RESULT_CODE, 0)
                val dataIntent: Intent? = intent.getParcelableExtra(EXTRA_DATA_INTENT)
                val host = intent.getStringExtra(EXTRA_HOST) ?: "127.0.0.1"
                val port = intent.getIntExtra(EXTRA_PORT, Protocol.DEFAULT_PORT)
                val width = intent.getIntExtra(EXTRA_WIDTH, 1920)
                val height = intent.getIntExtra(EXTRA_HEIGHT, 1080)
                val dpi = intent.getIntExtra(EXTRA_DPI, 320)
                val fps = intent.getIntExtra(EXTRA_FPS, 60)
                val codec = intent.getByteExtra(EXTRA_CODEC, Protocol.CODEC_H264)

                val notification = buildNotification("Streaming to $host:$port")
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                    startForeground(NOTIFICATION_ID, notification, android.content.pm.ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION)
                } else {
                    startForeground(NOTIFICATION_ID, notification)
                }

                startStreaming(resultCode, dataIntent, host, port, width, height, dpi, fps, codec)
            }
        }

        return START_NOT_STICKY
    }

    private fun startStreaming(
        resultCode: Int,
        dataIntent: Intent?,
        host: String,
        port: Int,
        width: Int,
        height: Int,
        dpi: Int,
        fps: Int,
        codec: Byte
    ) {
        if (isRunning.get() || dataIntent == null) return
        isRunning.set(true)

        Thread {
            try {
                val clientSocket = Socket(host, port).apply {
                    tcpNoDelay = true
                    sendBufferSize = 4 * 1024 * 1024
                }
                socket = clientSocket

                val outputStream: OutputStream = clientSocket.getOutputStream()
                val inputStream: InputStream = clientSocket.getInputStream()

                // Send Config Info Header & Payload
                val configPayload = Protocol.serializeConfigInfo(width, height, dpi, 0, codec, fps)
                synchronized(outputStream) {
                    Protocol.writeHeader(outputStream, Protocol.TYPE_CONFIG_INFO, configPayload.size, System.currentTimeMillis())
                    outputStream.write(configPayload)
                    outputStream.flush()
                }

                // Prepare MediaProjection
                val projectionManager = getSystemService(Context.MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
                val projection = projectionManager.getMediaProjection(resultCode, dataIntent)
                mediaProjection = projection

                // Register callback for Android 14+ compliance
                projection.registerCallback(object : MediaProjection.Callback() {
                    override fun onStop() {
                        stopStreaming()
                    }
                }, null)

                // Prepare Video Encoder
                val encoder = VideoEncoder(
                    width = width,
                    height = height,
                    fps = fps,
                    useHevc = codec == Protocol.CODEC_HEVC
                )
                val surface = encoder.prepare()
                videoEncoder = encoder

                // Create Virtual Display
                virtualDisplay = projection.createVirtualDisplay(
                    "Suryacast4K",
                    width,
                    height,
                    dpi,
                    DisplayManager.VIRTUAL_DISPLAY_FLAG_AUTO_MIRROR,
                    surface,
                    null,
                    null
                )

                // Start Video Streaming
                encoder.startStreaming(outputStream)

                // Start Audio Capture safely
                try {
                    val audio = AudioCaptureEngine()
                    audio.startCapture(projection, outputStream)
                    audioEngine = audio
                } catch (e: Throwable) {
                    // Audio playback capture not supported or permitted; continue video stream
                }

                // Start Control Listening Loop
                controlThread = Thread {
                    try {
                        while (isRunning.get() && !clientSocket.isClosed) {
                            val header = Protocol.readHeader(inputStream) ?: break
                            val payload = ByteArray(header.payloadLength)
                            var read = 0
                            while (read < header.payloadLength) {
                                val r = inputStream.read(payload, read, header.payloadLength - read)
                                if (r <= 0) break
                                read += r
                            }

                            if (header.type == Protocol.TYPE_CONFIG_REQUEST) {
                                val newConfig = Protocol.parseConfigInfo(payload)
                                // Dynamic reconfig if requested by PC
                            }
                        }
                    } catch (e: Exception) {
                        // Socket closed
                    } finally {
                        stopStreaming()
                    }
                }.apply { start() }

            } catch (e: Exception) {
                stopStreaming()
            }
        }.start()
    }

    private fun stopStreaming() {
        if (!isRunning.compareAndSet(true, false)) return

        try {
            audioEngine?.stop()
            videoEncoder?.stop()
            virtualDisplay?.release()
            mediaProjection?.stop()
            socket?.close()
        } catch (ignored: Exception) {}

        audioEngine = null
        videoEncoder = null
        virtualDisplay = null
        mediaProjection = null
        socket = null
    }

    private fun createNotificationChannel() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val channel = NotificationChannel(
                CHANNEL_ID,
                getString(R.string.channel_name),
                NotificationManager.IMPORTANCE_LOW
            ).apply {
                description = getString(R.string.channel_desc)
            }
            val manager = getSystemService(NotificationManager::class.java)
            manager?.createNotificationChannel(channel)
        }
    }

    private fun buildNotification(text: String): Notification {
        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setContentTitle("Suryacast 4K Active")
            .setContentText(text)
            .setSmallIcon(android.R.drawable.presence_video_online)
            .setOngoing(true)
            .build()
    }

    override fun onDestroy() {
        stopStreaming()
        super.onDestroy()
    }
}
