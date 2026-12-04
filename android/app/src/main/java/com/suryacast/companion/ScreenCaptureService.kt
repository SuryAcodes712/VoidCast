package com.suryacast.companion

import android.Manifest
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.content.res.Configuration
import android.hardware.display.DisplayManager
import android.hardware.display.VirtualDisplay
import android.media.projection.MediaProjection
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.util.DisplayMetrics
import android.util.Log
import android.view.Display
import android.view.Surface
import androidx.core.app.NotificationCompat
import androidx.core.content.ContextCompat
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
        const val EXTRA_AUDIO_PORT = "extra_audio_port"
        const val EXTRA_WIDTH = "extra_width"
        const val EXTRA_HEIGHT = "extra_height"
        const val EXTRA_DPI = "extra_dpi"
        const val EXTRA_FPS = "extra_fps"
        const val EXTRA_CODEC = "extra_codec"
        const val EXTRA_BITRATE_KBPS = "extra_bitrate_kbps"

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

        fun buildCandidateHosts(primaryHost: String?, savedHost: String?): List<String> {
            return listOfNotNull(
                primaryHost?.trim()?.takeIf { it.isNotEmpty() },
                savedHost?.trim()?.takeIf { it.isNotEmpty() },
                "127.0.0.1"
            ).distinct()
        }

        fun computeIsLandscape(rotation: Int, physW: Int, physH: Int): Boolean {
            if (rotation == Surface.ROTATION_90 || rotation == Surface.ROTATION_270) {
                return true
            }
            return physW > physH
        }
    }

    private var mediaProjection: MediaProjection? = null
    private var virtualDisplay: VirtualDisplay? = null
    private var videoEncoder: VideoEncoder? = null
    private var audioEngine: AudioCaptureEngine? = null
    private val adbAudioOverride = AtomicBoolean(false)

    private var socket: Socket? = null
    private var audioControlSocket: Socket? = null
    private val isRunning = AtomicBoolean(false)
    private var controlThread: Thread? = null
    private var audioControlThread: Thread? = null

    private var currentWidth: Int = 1920
    private var currentHeight: Int = 1080
    private var currentDpi: Int = 320
    private var currentFps: Int = 60
    private var currentCodec: Byte = Protocol.CODEC_H264
    private var currentBitrateKbps: Int = 24000
    private var currentRotation: Int = -1
    private var currentIsLandscape: Boolean = false
    private var requestedMaxEdge: Int = 1920

    private var displayManager: DisplayManager? = null
    private var displayListener: DisplayManager.DisplayListener? = null
    private val mainHandler = Handler(Looper.getMainLooper())
    private var pendingRotationRunnable: Runnable? = null
    private var orientationWatchdogRunnable: Runnable? = null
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
                @Suppress("DEPRECATION")
                val dataIntent: Intent? = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                    intent.getParcelableExtra(EXTRA_DATA_INTENT, Intent::class.java)
                } else {
                    intent.getParcelableExtra(EXTRA_DATA_INTENT)
                }
                val host = intent.getStringExtra(EXTRA_HOST) ?: "127.0.0.1"
                val port = intent.getIntExtra(EXTRA_PORT, Protocol.DEFAULT_PORT)
                val defaultAudioPort = if (port > 2) port - 2 else Protocol.DEFAULT_AUDIO_CONTROL_PORT
                val audioPort = intent.getIntExtra(EXTRA_AUDIO_PORT, defaultAudioPort)
                val width = intent.getIntExtra(EXTRA_WIDTH, 1920)
                val height = intent.getIntExtra(EXTRA_HEIGHT, 1080)
                val dpi = intent.getIntExtra(EXTRA_DPI, 320)
                val fps = intent.getIntExtra(EXTRA_FPS, 60)
                val codec = intent.getByteExtra(EXTRA_CODEC, Protocol.CODEC_H264)
                val bitrateKbps = intent.getIntExtra(EXTRA_BITRATE_KBPS, 24000)

                val notification = buildNotification("Streaming to $host:$port")
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                    var fgsType = android.content.pm.ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION
                    val hasRecordAudio = ContextCompat.checkSelfPermission(
                        this,
                        Manifest.permission.RECORD_AUDIO
                    ) == PackageManager.PERMISSION_GRANTED
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R && hasRecordAudio) {
                        try {
                            fgsType = fgsType or android.content.pm.ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE
                        } catch (_: Exception) {}
                    }
                    startForeground(NOTIFICATION_ID, notification, fgsType)
                } else {
                    startForeground(NOTIFICATION_ID, notification)
                }

                startStreaming(resultCode, dataIntent, host, port, audioPort, width, height, dpi, fps, codec, bitrateKbps)
            }
        }

        return START_NOT_STICKY
    }

    private fun startStreaming(
        resultCode: Int,
        dataIntent: Intent?,
        host: String,
        port: Int,
        audioPort: Int,
        width: Int,
        height: Int,
        dpi: Int,
        fps: Int,
        codec: Byte,
        bitrateKbps: Int
    ) {
        if (isRunning.get() || dataIntent == null) return
        isRunning.set(true)
        adbAudioOverride.set(false)

        currentWidth = width
        currentHeight = height
        currentDpi = dpi
        currentFps = fps
        currentCodec = codec
        currentBitrateKbps = if (bitrateKbps > 0) bitrateKbps else 24000
        requestedMaxEdge = maxOf(width, height).coerceAtLeast(16)

        val dm = getSystemService(Context.DISPLAY_SERVICE) as? DisplayManager
        displayManager = dm
        val defaultDisplay = dm?.getDisplay(Display.DEFAULT_DISPLAY)
        currentRotation = defaultDisplay?.rotation ?: Surface.ROTATION_0
        currentIsLandscape = (currentRotation == Surface.ROTATION_90 || currentRotation == Surface.ROTATION_270) || (width > height)

        Thread {
            try {
                val savedHost = ServerDiscovery.getSavedHost(this)
                val candidateHosts = buildCandidateHosts(host, savedHost)

                var clientSocket: Socket? = null
                var resolvedHost = host

                for (target in candidateHosts) {
                    try {
                        val s = Socket()
                        s.connect(InetSocketAddress(target, port), 1200)
                        s.tcpNoDelay = true
                        s.sendBufferSize = 64 * 1024 // 64KB low-latency socket buffer (prevents Wi-Fi bufferbloat queueing)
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

                // Connect dedicated audio & control socket (port 8886) with clean fallback to video socket
                var dedicatedAudioSocket: Socket? = null
                if (audioPort in 1..65535) {
                    try {
                        val asock = Socket()
                        asock.connect(InetSocketAddress(resolvedHost, audioPort), 800)
                        asock.tcpNoDelay = true
                        asock.sendBufferSize = 64 * 1024
                        dedicatedAudioSocket = asock
                    } catch (_: Exception) {
                        dedicatedAudioSocket = null
                    }
                }
                audioControlSocket = dedicatedAudioSocket

                if (resolvedHost != "127.0.0.1") {
                    ServerDiscovery.saveLastTarget(
                        this,
                        ServerDiscovery.ConnectionTarget(
                            host = resolvedHost,
                            port = port,
                            type = ServerDiscovery.ConnectionType.WIFI,
                            audioControlPort = audioPort
                        )
                    )
                }

                val outputStream: OutputStream = clientSocket.getOutputStream()

                // Send Config Info Header & Payload (25-byte extended header with bitrateKbps)
                val configPayload = Protocol.serializeConfigInfo(
                    width, height, dpi, currentRotation, codec, fps, currentBitrateKbps
                )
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
                        scheduleOrientationCheck(delayMs = 120L)
                    }
                }, mainHandler)

                // Prepare Video Encoder
                val encoder = VideoEncoder(
                    width = width,
                    height = height,
                    fps = fps,
                    bitrate = currentBitrateKbps * 1000,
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

                // Register display listener + periodic orientation watchdog to catch all rotation transitions
                displayListener = object : DisplayManager.DisplayListener {
                    override fun onDisplayAdded(displayId: Int) {}
                    override fun onDisplayRemoved(displayId: Int) {}
                    override fun onDisplayChanged(displayId: Int) {
                        if (displayId == Display.DEFAULT_DISPLAY) {
                            scheduleOrientationCheck(delayMs = 120L)
                        }
                    }
                }
                dm?.registerDisplayListener(displayListener, mainHandler)
                startOrientationWatchdog()
                // Also immediately align VirtualDisplay if rotation changed between consent dialog and startup
                scheduleOrientationCheck(delayMs = 150L)

                // Start AAC-LC Audio Capture safely on dedicated audio socket if RECORD_AUDIO is granted
                val canCaptureCompanionAudio = ContextCompat.checkSelfPermission(
                    this,
                    Manifest.permission.RECORD_AUDIO
                ) == PackageManager.PERMISSION_GRANTED
                if (!adbAudioOverride.get() && canCaptureCompanionAudio) {
                    startCompanionAudioCapture(projection, dedicatedAudioSocket, outputStream)
                }

                // Listen for control frames (TYPE_KEYFRAME_REQUEST, TYPE_CONFIG_REQUEST, touch) on both sockets
                controlThread = startControlLoop(clientSocket, isMainSocket = true, threadName = "Suryacast-MainControl")
                if (dedicatedAudioSocket != null) {
                    audioControlThread = startControlLoop(dedicatedAudioSocket, isMainSocket = false, threadName = "Suryacast-AudioControl")
                }

            } catch (e: Exception) {
                stateListener?.onStreamingError("Streaming error: ${e.localizedMessage}")
                stopStreaming(e.message)
            }
        }.start()
    }

    private fun startControlLoop(targetSocket: Socket, isMainSocket: Boolean, threadName: String): Thread {
        return Thread({
            try {
                val stream: InputStream = targetSocket.getInputStream()
                while (isRunning.get() && !targetSocket.isClosed) {
                    val header = Protocol.readHeader(stream) ?: break
                    if (!Protocol.isValidPayloadLength(header.payloadLength)) break

                    val payload = if (header.payloadLength > 0) {
                        val buf = ByteArray(header.payloadLength)
                        var read = 0
                        while (read < header.payloadLength) {
                            val r = stream.read(buf, read, header.payloadLength - read)
                            if (r <= 0) break
                            read += r
                        }
                        if (read < header.payloadLength) break
                        buf
                    } else {
                        ByteArray(0)
                    }

                    when (header.type) {
                        Protocol.TYPE_KEYFRAME_REQUEST -> {
                            videoEncoder?.requestKeyframe()
                        }
                        Protocol.TYPE_CONFIG_REQUEST -> {
                            val newConfig = Protocol.parseConfigInfo(payload)
                            if (newConfig != null) {
                                val reqMax = maxOf(newConfig.width, newConfig.height).takeIf { it > 0 }
                                val reqFps = newConfig.fps.takeIf { it > 0 }
                                val reqBitrateKbps = newConfig.bitrateKbps.takeIf { it > 0 }
                                Thread {
                                    reconfigureDisplay(
                                        requestedMax = reqMax,
                                        requestedFps = reqFps,
                                        requestedCodec = newConfig.codec,
                                        requestedBitrateKbps = reqBitrateKbps,
                                        forceReconfig = true
                                    )
                                }.start()
                            }
                        }
                        Protocol.TYPE_CONTROL_TOUCH, Protocol.TYPE_CONTROL_KEY -> {
                            handleRemoteControlFrame(header.type, payload)
                        }
                        Protocol.TYPE_AUDIO_MODE -> {
                            val useAdbAudio = payload.isNotEmpty() && payload[0] != 0.toByte()
                            adbAudioOverride.set(useAdbAudio)
                            if (useAdbAudio) {
                                try { audioEngine?.stop() } catch (_: Throwable) {}
                                audioEngine = null
                            } else {
                                val proj = mediaProjection
                                val fallbackOut = try { socket?.getOutputStream() } catch (_: Exception) { null }
                                val audioOut = audioControlSocket ?: null
                                if (proj != null && audioEngine == null && fallbackOut != null) {
                                    startCompanionAudioCapture(proj, audioOut, fallbackOut)
                                }
                            }
                        }
                    }
                }
            } catch (_: Exception) {
                // Socket closed
            } finally {
                if (isMainSocket) {
                    stopStreaming("Remote disconnected")
                }
            }
        }, threadName).apply { start() }
    }

    private fun handleRemoteControlFrame(type: Byte, payload: ByteArray) {
        when (type) {
            Protocol.TYPE_CONTROL_TOUCH -> {
                val touch = Protocol.parseTouchEvent(payload) ?: return
                SuryacastAccessibilityService.dispatchTouch(touch.action, touch.x, touch.y)
            }
            Protocol.TYPE_CONTROL_KEY -> {
                if (payload.size >= 5) {
                    val keyCode = ((payload[1].toInt() and 0xFF) shl 24) or
                        ((payload[2].toInt() and 0xFF) shl 16) or
                        ((payload[3].toInt() and 0xFF) shl 8) or
                        (payload[4].toInt() and 0xFF)
                    if (payload[0] == 0.toByte()) {
                        SuryacastAccessibilityService.performNavKey(keyCode)
                    }
                }
            }
        }
    }

    override fun onConfigurationChanged(newConfig: Configuration) {
        super.onConfigurationChanged(newConfig)
        if (isRunning.get()) {
            scheduleOrientationCheck(delayMs = 120L)
        }
    }

    private fun resolveDisplayLandscape(display: Display, metrics: DisplayMetrics): Boolean {
        return computeIsLandscape(display.rotation, metrics.widthPixels, metrics.heightPixels)
    }

    private fun scheduleOrientationCheck(delayMs: Long = 120L) {
        if (!isRunning.get()) return
        mainHandler.post {
            if (!isRunning.get()) return@post
            pendingRotationRunnable?.let { mainHandler.removeCallbacks(it) }
            val runnable = Runnable {
                Thread {
                    checkAndHandleDisplayRotation()
                }.start()
            }
            pendingRotationRunnable = runnable
            mainHandler.postDelayed(runnable, delayMs)
        }
    }

    private fun startOrientationWatchdog() {
        mainHandler.post {
            if (!isRunning.get()) return@post
            orientationWatchdogRunnable?.let { mainHandler.removeCallbacks(it) }
            val watchdog = object : Runnable {
                override fun run() {
                    if (!isRunning.get()) return
                    Thread {
                        checkAndHandleDisplayRotation()
                    }.start()
                    mainHandler.postDelayed(this, 450L)
                }
            }
            orientationWatchdogRunnable = watchdog
            mainHandler.postDelayed(watchdog, 450L)
        }
    }

    private fun checkAndHandleDisplayRotation() {
        if (!isRunning.get()) return

        val dm = displayManager ?: return
        val defaultDisplay = dm.getDisplay(Display.DEFAULT_DISPLAY) ?: return
        val rotation = defaultDisplay.rotation
        val metrics = DisplayMetrics()
        @Suppress("DEPRECATION")
        defaultDisplay.getRealMetrics(metrics)
        val isLandscape = resolveDisplayLandscape(defaultDisplay, metrics)

        val rotationChanged = rotation != currentRotation
        val orientationChanged = isLandscape != (currentWidth > currentHeight)

        if (!rotationChanged && !orientationChanged) return

        reconfigureDisplay()
    }

    private fun reconfigureDisplay(
        requestedMax: Int? = null,
        requestedFps: Int? = null,
        requestedCodec: Byte? = null,
        requestedBitrateKbps: Int? = null,
        forceReconfig: Boolean = false
    ) {
        synchronized(reconfigLock) {
            if (!isRunning.get()) return

            val dm = displayManager ?: return
            val defaultDisplay = dm.getDisplay(Display.DEFAULT_DISPLAY) ?: return
            val rotation = defaultDisplay.rotation

            val metrics = DisplayMetrics()
            @Suppress("DEPRECATION")
            defaultDisplay.getRealMetrics(metrics)

            val physW = metrics.widthPixels
            val physH = metrics.heightPixels
            val newDpi = if (currentDpi > 0) currentDpi else metrics.densityDpi

            val effectiveMax = requestedMax ?: requestedMaxEdge
            val effectiveFps = requestedFps ?: currentFps
            val effectiveCodec = requestedCodec ?: currentCodec
            val effectiveBitrateKbps = requestedBitrateKbps ?: currentBitrateKbps

            val isLandscape = resolveDisplayLandscape(defaultDisplay, metrics)
            val (alignedW, alignedH) = VideoEncoder.computeAlignedDimensions(
                physW = physW,
                physH = physH,
                requestedMaxEdge = effectiveMax,
                isLandscape = isLandscape
            )

            val orientationMismatch = isLandscape != (currentWidth > currentHeight)
            if (!forceReconfig &&
                !orientationMismatch &&
                alignedW == currentWidth &&
                alignedH == currentHeight &&
                effectiveFps == currentFps &&
                effectiveCodec == currentCodec &&
                effectiveBitrateKbps == currentBitrateKbps
            ) {
                currentRotation = rotation
                currentIsLandscape = isLandscape
                return
            }

            Log.i("SuryacastCapture", "Reconfiguring display: rot=$rotation phys=${physW}x${physH} -> ${alignedW}x${alignedH} (was ${currentWidth}x${currentHeight})")

            val clientSocket = socket ?: return
            if (clientSocket.isClosed) return
            val out = try {
                clientSocket.getOutputStream()
            } catch (_: Exception) {
                return
            }

            var newEncoder: VideoEncoder? = null
            var surfaceSwapped = false
            val oldEncoder = videoEncoder

            try {
                // 1. Prepare new video encoder with new dimensions / preset
                newEncoder = VideoEncoder(
                    width = alignedW,
                    height = alignedH,
                    fps = effectiveFps,
                    bitrate = effectiveBitrateKbps * 1000,
                    useHevc = (effectiveCodec == Protocol.CODEC_HEVC),
                    onStreamError = { errorReason ->
                        stopStreaming(errorReason)
                    }
                )
                val newSurface = newEncoder.prepare()

                // 2. Point existing virtual display to new surface & resize
                virtualDisplay?.surface = newSurface
                virtualDisplay?.resize(alignedW, alignedH, newDpi)
                surfaceSwapped = true

                // 3. Stop old encoder cleanly before emitting new config so stale frames never trail it
                oldEncoder?.stop()
                surfaceSwapped = false

                // 4. Update state variables atomically under reconfigLock
                videoEncoder = newEncoder
                requestedMaxEdge = effectiveMax
                currentWidth = alignedW
                currentHeight = alignedH
                currentDpi = newDpi
                currentFps = effectiveFps
                currentCodec = effectiveCodec
                currentBitrateKbps = effectiveBitrateKbps
                currentRotation = rotation
                currentIsLandscape = isLandscape

                // 5. Notify PC of new dimensions before streaming frames from the new encoder
                val configPayload = Protocol.serializeConfigInfo(
                    alignedW, alignedH, newDpi, rotation, effectiveCodec, effectiveFps, effectiveBitrateKbps
                )
                synchronized(out) {
                    Protocol.writeHeader(out, Protocol.TYPE_CONFIG_INFO, configPayload.size, System.currentTimeMillis())
                    out.write(configPayload)
                    out.flush()
                }

                // 6. Start streaming frames from the new encoder & request initial keyframe
                newEncoder.startStreaming(out)
                newEncoder.requestKeyframe()
            } catch (e: Exception) {
                Log.w("SuryacastCapture", "reconfigureDisplay failed: ${e.message}", e)
                if (newEncoder != null && videoEncoder !== newEncoder) {
                    if (surfaceSwapped) {
                        try {
                            oldEncoder?.getInputSurface()?.let { oldSurface ->
                                virtualDisplay?.surface = oldSurface
                                virtualDisplay?.resize(currentWidth, currentHeight, currentDpi)
                            }
                        } catch (_: Exception) {}
                    }
                    try { newEncoder.stop() } catch (_: Exception) {}
                }
            }
        }
    }

    private fun stopStreaming(reason: String? = null) {
        if (!isRunning.compareAndSet(true, false)) return
        isStreamingActive = false
        connectedHost = null

        try {
            pendingRotationRunnable?.let { mainHandler.removeCallbacks(it) }
            orientationWatchdogRunnable?.let { mainHandler.removeCallbacks(it) }
            if (displayListener != null && displayManager != null) {
                displayManager?.unregisterDisplayListener(displayListener)
            }
        } catch (_: Exception) {}
        pendingRotationRunnable = null
        orientationWatchdogRunnable = null
        displayListener = null
        displayManager = null

        try { audioEngine?.stop() } catch (_: Exception) {}
        try { videoEncoder?.stop() } catch (_: Exception) {}
        try { virtualDisplay?.release() } catch (_: Exception) {}
        try { mediaProjection?.stop() } catch (_: Exception) {}
        try { audioControlSocket?.close() } catch (_: Exception) {}
        try { socket?.close() } catch (_: Exception) {}

        audioEngine = null
        adbAudioOverride.set(false)
        videoEncoder = null
        virtualDisplay = null
        mediaProjection = null
        audioControlSocket = null
        socket = null
        controlThread = null
        audioControlThread = null

        try {
            stopForeground(STOP_FOREGROUND_REMOVE)
        } catch (_: Exception) {}
        stopSelf()

        stateListener?.onStreamingStopped(reason)
    }

    private fun startCompanionAudioCapture(
        projection: MediaProjection,
        dedicatedAudioSocket: Socket?,
        fallbackStream: OutputStream
    ) {
        try {
            val audioStream = try {
                if (dedicatedAudioSocket != null && !dedicatedAudioSocket.isClosed) {
                    dedicatedAudioSocket.getOutputStream()
                } else {
                    fallbackStream
                }
            } catch (_: Exception) {
                fallbackStream
            }
            val audio = AudioCaptureEngine(
                onStreamError = { _ ->
                    // Audio channel loss must never interrupt video streaming
                }
            )
            audio.startAacCapture(projection, audioStream)
            audioEngine = audio
        } catch (_: Throwable) {
            // Audio playback capture blocked or unsupported; continue video stream
        }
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
