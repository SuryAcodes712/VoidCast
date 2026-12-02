package com.suryacast.companion

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.hardware.display.DisplayManager
import android.hardware.display.VirtualDisplay
import android.media.projection.MediaProjection
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.util.DisplayMetrics
import android.view.Display
import android.view.Surface
import androidx.core.app.NotificationCompat
import java.io.InputStream
import java.io.OutputStream
import java.net.InetSocketAddress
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

        interface StreamStateListener {
            fun onStreamingStarted(host: String, port: Int)
            fun onStreamingStopped(reason: String?)
            fun onStreamingError(error: String)
        }

        var stateListener: StreamStateListener? = null

        @Volatile
        var isStreamingActive: Boolean = false
            private set

        @Volatile
        var connectedHost: String? = null
            private set
    }

    private var mediaProjection: MediaProjection? = null
    private var virtualDisplay: VirtualDisplay? = null
    private var videoEncoder: VideoEncoder? = null
    private var audioEngine: AudioCaptureEngine? = null

    private var socket: Socket? = null
    private val isRunning = AtomicBoolean(false)
    private var controlThread: Thread? = null

    private var currentWidth: Int = 1920
    private var currentHeight: Int = 1080
    private var currentDpi: Int = 320
    private var currentFps: Int = 60
    private var currentCodec: Byte = Protocol.CODEC_H264
    private var currentRotation: Int = -1

    private var displayManager: DisplayManager? = null
    private var displayListener: DisplayManager.DisplayListener? = null
    private val reconfigLock = Any()

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        createNotificationChannel()
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (intent == null) return START_NOT_STICKY

        when (intent.action) {
            ACTION_STOP -> {
                stopStreaming("Stopped by user")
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
                    var fgsType = android.content.pm.ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                        try {
                            fgsType = fgsType or android.content.pm.ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE
                        } catch (_: Exception) {}
                    }
                    startForeground(NOTIFICATION_ID, notification, fgsType)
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

        currentWidth = width
        currentHeight = height
        currentDpi = dpi
        currentFps = fps
        currentCodec = codec

        val dm = getSystemService(Context.DISPLAY_SERVICE) as? DisplayManager
        displayManager = dm
        val defaultDisplay = dm?.getDisplay(Display.DEFAULT_DISPLAY)
        currentRotation = defaultDisplay?.rotation ?: Surface.ROTATION_0

        Thread {
            try {
                // Compute subnet PC fallback automatically
                val deviceIp = ServerDiscovery.getLocalDeviceIp()
                val subnetPcIp = if (deviceIp != null && deviceIp.contains(".")) {
                    val p = deviceIp.split(".")
                    if (p.size == 4) "${p[0]}.${p[1]}.${p[2]}.8" else null
                } else null

                // Try discovered target, USB localhost (127.0.0.1), subnet fallback, and default PC IP
                val candidateHosts = listOfNotNull(
                    if (host != "127.0.0.1") host else null,
                    "127.0.0.1",
                    subnetPcIp,
                    "192.168.1.8"
                ).distinct()

                var clientSocket: Socket? = null
                var resolvedHost = host

                for (target in candidateHosts) {
                    try {
                        val s = Socket()
                        s.connect(InetSocketAddress(target, port), 1200)
                        s.tcpNoDelay = true
                        s.sendBufferSize = 256 * 1024 // 256KB low-latency socket buffer (prevents bufferbloat queueing)
                        clientSocket = s
                        resolvedHost = target
                        break
                    } catch (_: Exception) {}
                }

                if (clientSocket == null) {
                    val errMsg = "Cannot connect to PC. Make sure Suryacast is running on PC!"
                    stateListener?.onStreamingError(errMsg)
                    stopStreaming("Connection refused")
                    return@Thread
                }
                socket = clientSocket

                val outputStream: OutputStream = clientSocket.getOutputStream()
                val inputStream: InputStream = clientSocket.getInputStream()

                // Send Config Info Header & Payload
                val configPayload = Protocol.serializeConfigInfo(width, height, dpi, currentRotation, codec, fps)
                synchronized(outputStream) {
                    Protocol.writeHeader(outputStream, Protocol.TYPE_CONFIG_INFO, configPayload.size, System.currentTimeMillis())
                    outputStream.write(configPayload)
                    outputStream.flush()
                }

                // Prepare MediaProjection
                val projectionManager = getSystemService(Context.MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
                val projection = projectionManager.getMediaProjection(resultCode, dataIntent)
                mediaProjection = projection

                // Register callback for Android 14+ compliance on main looper
                projection.registerCallback(object : MediaProjection.Callback() {
                    override fun onStop() {
                        stopStreaming("User stopped projection")
                    }

                    override fun onCapturedContentResize(width: Int, height: Int) {
                        checkAndHandleDisplayRotation()
                    }
                }, Handler(Looper.getMainLooper()))

                // Prepare Video Encoder
                val encoder = VideoEncoder(
                    width = width,
                    height = height,
                    fps = fps,
                    useHevc = codec == Protocol.CODEC_HEVC,
                    onStreamError = { errorReason ->
                        stopStreaming(errorReason)
                    }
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

                // Start Video Streaming & request initial keyframe
                encoder.startStreaming(outputStream)
                encoder.requestKeyframe()

                isStreamingActive = true
                connectedHost = resolvedHost
                stateListener?.onStreamingStarted(resolvedHost, port)

                // Register display listener to detect screen rotation automatically
                displayListener = object : DisplayManager.DisplayListener {
                    override fun onDisplayAdded(displayId: Int) {}
                    override fun onDisplayRemoved(displayId: Int) {}
                    override fun onDisplayChanged(displayId: Int) {
                        if (displayId == Display.DEFAULT_DISPLAY) {
                            checkAndHandleDisplayRotation()
                        }
                    }
                }
                dm?.registerDisplayListener(displayListener, Handler(Looper.getMainLooper()))

                // Start Audio Capture safely
                try {
                    val audio = AudioCaptureEngine(
                        onStreamError = { errorReason ->
                            stopStreaming(errorReason)
                        }
                    )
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
                                if (newConfig != null) {
                                    val isLandscape = (currentRotation == Surface.ROTATION_90 || currentRotation == Surface.ROTATION_270)
                                    val reqW = if (isLandscape) maxOf(newConfig.width, newConfig.height) else minOf(newConfig.width, newConfig.height)
                                    val reqH = if (isLandscape) minOf(newConfig.width, newConfig.height) else maxOf(newConfig.width, newConfig.height)
                                    currentFps = newConfig.fps
                                    currentCodec = newConfig.codec
                                    Thread {
                                        reconfigureDisplay(reqW, reqH, currentDpi, currentRotation)
                                    }.start()
                                }
                            }
                        }
                    } catch (e: Exception) {
                        // Socket closed
                    } finally {
                        stopStreaming("Remote disconnected")
                    }
                }.apply { start() }

            } catch (e: Exception) {
                stateListener?.onStreamingError("Streaming error: ${e.localizedMessage}")
                stopStreaming(e.message)
            }
        }.start()
    }

    private fun checkAndHandleDisplayRotation() {
        if (!isRunning.get()) return

        val dm = displayManager ?: return
        val defaultDisplay = dm.getDisplay(Display.DEFAULT_DISPLAY) ?: return
        val rotation = defaultDisplay.rotation

        if (rotation == currentRotation) return

        Thread {
            try {
                Thread.sleep(80) // Allow system orientation transition animation to finish
            } catch (_: InterruptedException) {}
            reconfigureDisplay(currentWidth, currentHeight, currentDpi, rotation)
        }.start()
    }

    private fun reconfigureDisplay(targetW: Int = -1, targetH: Int = -1, targetDpi: Int = -1, targetRotation: Int = -1) {
        synchronized(reconfigLock) {
            if (!isRunning.get()) return

            val dm = displayManager ?: return
            val defaultDisplay = dm.getDisplay(Display.DEFAULT_DISPLAY) ?: return
            val rotation = if (targetRotation >= 0) targetRotation else defaultDisplay.rotation

            val metrics = DisplayMetrics()
            @Suppress("DEPRECATION")
            defaultDisplay.getRealMetrics(metrics)

            val physW = metrics.widthPixels
            val physH = metrics.heightPixels
            val newDpi = if (targetDpi > 0) targetDpi else metrics.densityDpi

            val isLandscape = (rotation == Surface.ROTATION_90 || rotation == Surface.ROTATION_270)
            val nativeMajor = maxOf(physW, physH)
            val nativeMinor = minOf(physW, physH)

            // Calculate max dimension from request (e.g. 1920 for 1080p, 2560 for 1440p, 3840 for 4K)
            val requestedMax = if (targetW > 0 && targetH > 0) maxOf(targetW, targetH) else nativeMajor
            val targetMajor = minOf(nativeMajor, requestedMax)
            val targetMinor = (nativeMinor * targetMajor) / nativeMajor

            // Align dimensions to 16 for hardware encoder compliance
            val alignedMajor = maxOf(16, ((targetMajor + 8) / 16) * 16)
            val alignedMinor = maxOf(16, ((targetMinor + 8) / 16) * 16)

            val alignedW = if (isLandscape) alignedMajor else alignedMinor
            val alignedH = if (isLandscape) alignedMinor else alignedMajor

            if (alignedW == currentWidth && alignedH == currentHeight && rotation == currentRotation) {
                return
            }

            val clientSocket = socket ?: return
            if (clientSocket.isClosed) return
            val out = try {
                clientSocket.getOutputStream()
            } catch (_: Exception) {
                return
            }

            try {
                // 1. Prepare new video encoder with new dimensions
                val newEncoder = VideoEncoder(
                    width = alignedW,
                    height = alignedH,
                    fps = currentFps,
                    useHevc = (currentCodec == Protocol.CODEC_HEVC),
                    onStreamError = { errorReason ->
                        stopStreaming(errorReason)
                    }
                )
                val newSurface = newEncoder.prepare()

                // 2. Point existing virtual display to new surface & resize
                virtualDisplay?.resize(alignedW, alignedH, newDpi)
                virtualDisplay?.surface = newSurface

                // 3. Stop old video encoder
                val oldEncoder = videoEncoder
                oldEncoder?.stop()

                // 4. Update state variables
                videoEncoder = newEncoder
                currentWidth = alignedW
                currentHeight = alignedH
                currentDpi = newDpi
                currentRotation = rotation

                // 5. Send updated config info header & payload to PC so receiver updates buffer immediately
                val configPayload = Protocol.serializeConfigInfo(alignedW, alignedH, newDpi, rotation, currentCodec, currentFps)
                synchronized(out) {
                    Protocol.writeHeader(out, Protocol.TYPE_CONFIG_INFO, configPayload.size, System.currentTimeMillis())
                    out.write(configPayload)
                    out.flush()
                }

                // 6. Start streaming frames from the new encoder & request initial keyframe
                newEncoder.startStreaming(out)
                newEncoder.requestKeyframe()

            } catch (e: Exception) {
                // Ignore transient rotation reconfig error
            }
        }
    }

    private fun stopStreaming(reason: String? = null) {
        if (!isRunning.compareAndSet(true, false)) return
        isStreamingActive = false
        connectedHost = null

        try {
            if (displayListener != null && displayManager != null) {
                displayManager?.unregisterDisplayListener(displayListener)
            }
        } catch (ignored: Exception) {}
        displayListener = null
        displayManager = null

        try {
            audioEngine?.stop()
        } catch (ignored: Exception) {}
        try {
            videoEncoder?.stop()
        } catch (ignored: Exception) {}
        try {
            virtualDisplay?.release()
        } catch (ignored: Exception) {}
        try {
            mediaProjection?.stop()
        } catch (ignored: Exception) {}
        try {
            socket?.close()
        } catch (ignored: Exception) {}

        audioEngine = null
        videoEncoder = null
        virtualDisplay = null
        mediaProjection = null
        socket = null

        try {
            stopForeground(STOP_FOREGROUND_REMOVE)
        } catch (ignored: Exception) {}
        stopSelf()

        stateListener?.onStreamingStopped(reason)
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
        val stopIntent = Intent(this, ScreenCaptureService::class.java).apply {
            action = ACTION_STOP
        }
        val stopPendingIntent = PendingIntent.getService(
            this,
            0,
            stopIntent,
            PendingIntent.FLAG_UPDATE_CURRENT or (if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) PendingIntent.FLAG_IMMUTABLE else 0)
        )

        val openIntent = Intent(this, MainActivity::class.java).apply {
            flags = Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
        }
        val openPendingIntent = PendingIntent.getActivity(
            this,
            0,
            openIntent,
            PendingIntent.FLAG_UPDATE_CURRENT or (if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) PendingIntent.FLAG_IMMUTABLE else 0)
        )

        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setContentTitle("Suryacast 4K Active")
            .setContentText(text)
            .setSmallIcon(android.R.drawable.presence_video_online)
            .setContentIntent(openPendingIntent)
            .addAction(android.R.drawable.ic_menu_close_clear_cancel, "Stop Mirroring", stopPendingIntent)
            .setOngoing(true)
            .setPriority(NotificationCompat.PRIORITY_LOW)
            .build()
    }

    override fun onDestroy() {
        stopStreaming()
        super.onDestroy()
    }
}
