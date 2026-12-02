package com.suryacast.companion

import android.app.Activity
import android.content.Context
import android.content.Intent
import android.media.projection.MediaProjectionConfig
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import android.util.DisplayMetrics
import android.view.View
import android.widget.Button
import android.widget.EditText
import android.widget.ProgressBar
import android.widget.TextView
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.ContextCompat
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch

class MainActivity : AppCompatActivity(), ScreenCaptureService.Companion.StreamStateListener {

    companion object {
        const val EXTRA_AUTO_PROMPT = "extra_auto_prompt"
    }

    private lateinit var txtStatus: TextView
    private lateinit var txtPresetSummary: TextView
    private lateinit var progressBar: ProgressBar
    private lateinit var etManualIp: EditText
    private lateinit var btnConnectIp: Button
    private lateinit var btnFindPc: Button
    private lateinit var btnEnableTouchControl: Button
    private lateinit var btnStartCapture: Button

    private val discovery = ServerDiscovery()
    private var activeTarget: ServerDiscovery.ConnectionTarget? = null
    private var isStreaming = false
    private var isStarting = false
    private var isDiscovering = false

    private val permissionsLauncher = registerForActivityResult(
        ActivityResultContracts.RequestMultiplePermissions()
    ) { _ ->
        // Permissions processed
    }

    private val captureLauncher = registerForActivityResult(
        ActivityResultContracts.StartActivityForResult()
    ) { result ->
        if (result.resultCode == Activity.RESULT_OK && result.data != null) {
            val target = activeTarget
            val host = target?.host ?: "127.0.0.1"
            val port = target?.port ?: Protocol.DEFAULT_PORT
            val audioPort = target?.audioControlPort ?: Protocol.DEFAULT_AUDIO_CONTROL_PORT
            startScreenCaptureService(result.resultCode, result.data!!, host, port, audioPort, target)
        } else {
            isStarting = false
            txtStatus.text = "Screen capture was cancelled."
            syncUiWithStreamingState()
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)

        txtStatus = findViewById(R.id.txtStatus)
        txtPresetSummary = findViewById(R.id.txtPresetSummary)
        progressBar = findViewById(R.id.progressBar)
        etManualIp = findViewById(R.id.etManualIp)
        btnConnectIp = findViewById(R.id.btnConnectIp)
        btnFindPc = findViewById(R.id.btnFindPc)
        btnEnableTouchControl = findViewById(R.id.btnEnableTouchControl)
        btnStartCapture = findViewById(R.id.btnStartCapture)

        ServerDiscovery.getSavedHost(this)?.let { savedIp ->
            etManualIp.setText(savedIp)
        }

        ScreenCaptureService.stateListener = this
        syncUiWithStreamingState()
        updatePresetSummary(activeTarget)

        btnFindPc.setOnClickListener {
            if (isStreaming || ScreenCaptureService.isStreamingActive) {
                txtStatus.text = "Screen mirroring is active. Stop first to re-scan."
                return@setOnClickListener
            }
            startDiscovery()
        }

        btnConnectIp.setOnClickListener {
            if (isStreaming || ScreenCaptureService.isStreamingActive) {
                txtStatus.text = "Screen mirroring is active. Stop first to switch PC."
                return@setOnClickListener
            }
            val manualIp = etManualIp.text?.toString()?.trim().orEmpty()
            if (manualIp.isEmpty()) {
                txtStatus.text = "Enter your Windows PC IP address."
                return@setOnClickListener
            }
            connectManualIp(manualIp)
        }

        btnStartCapture.setOnClickListener {
            if (isStreaming || ScreenCaptureService.isStreamingActive) {
                stopScreenCaptureService()
            } else {
                isStarting = true
                txtStatus.text = "Starting screen capture..."
                requestScreenCapture()
            }
        }

        btnEnableTouchControl.setOnClickListener {
            if (SuryacastAccessibilityService.isEnabled()) {
                txtStatus.text = "PC Mouse Control is already active!"
            } else {
                txtStatus.text = "Enable 'Suryacast Companion' in Accessibility Settings for PC mouse control."
                startActivity(Intent(Settings.ACTION_ACCESSIBILITY_SETTINGS))
            }
        }

        // Request runtime permissions gracefully
        val permissions = mutableListOf(android.Manifest.permission.RECORD_AUDIO)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            permissions.add(android.Manifest.permission.POST_NOTIFICATIONS)
        }
        permissionsLauncher.launch(permissions.toTypedArray())

        val handledDeepLink = handleIncomingIntent(intent)
        if (!handledDeepLink && !isStreaming && activeTarget == null) {
            startDiscovery()
        }
    }

    override fun onNewIntent(intent: Intent?) {
        super.onNewIntent(intent)
        setIntent(intent)
        handleIncomingIntent(intent)
    }

    private fun handleIncomingIntent(intent: Intent?): Boolean {
        if (intent == null) return false

        var handledUri = false
        val uriString = intent.dataString
        val deepLinkTarget = ServerDiscovery.parseConnectUri(uriString)
        if (deepLinkTarget != null) {
            handledUri = true
            activeTarget = deepLinkTarget
            ServerDiscovery.saveLastTarget(this, deepLinkTarget)
            if (deepLinkTarget.host != "127.0.0.1") {
                etManualIp.setText(deepLinkTarget.host)
            }
            txtStatus.text = "Connecting via QR / Link (${deepLinkTarget.host})..."
            updatePresetSummary(deepLinkTarget)
            syncPresetFromTargetHost(deepLinkTarget)
        }

        val autoPrompt = intent.getBooleanExtra(EXTRA_AUTO_PROMPT, false)
        if (autoPrompt && !isStreaming && !isStarting && !ScreenCaptureService.isStreamingActive) {
            btnStartCapture.postDelayed({
                if (!isStreaming && !isStarting && !ScreenCaptureService.isStreamingActive) {
                    isStarting = true
                    txtStatus.text = "Starting screen capture..."
                    requestScreenCapture()
                }
            }, 300)
        }

        return handledUri
    }

    private fun syncPresetFromTargetHost(target: ServerDiscovery.ConnectionTarget) {
        progressBar.visibility = View.VISIBLE
        CoroutineScope(Dispatchers.Main).launch {
            val synced = discovery.connectToManualHost(this@MainActivity, target.host, target.port, target.audioControlPort)
            progressBar.visibility = View.GONE
            if (synced != null && !isStreaming && !isStarting) {
                activeTarget = synced
                updatePresetSummary(synced)
                val label = synced.hostName ?: synced.host
                txtStatus.text = "Ready to Cast to $label (${synced.host})"
            }
        }
    }

    private fun connectManualIp(ip: String) {
        progressBar.visibility = View.VISIBLE
        btnConnectIp.isEnabled = false
        btnFindPc.isEnabled = false
        txtStatus.text = "Connecting to $ip..."

        CoroutineScope(Dispatchers.Main).launch {
            val target = discovery.connectToManualHost(this@MainActivity, ip)
            progressBar.visibility = View.GONE
            btnConnectIp.isEnabled = true
            btnFindPc.isEnabled = true

            if (target != null) {
                activeTarget = target
                updatePresetSummary(target)
                val label = target.hostName ?: target.host
                val method = if (target.type == ServerDiscovery.ConnectionType.USB) "USB" else "Wi-Fi"
                txtStatus.text = "Connected to $label via $method (${target.host})!"
            } else {
                txtStatus.text = "Could not reach $ip. Ensure Suryacast is running on PC."
            }
        }
    }

    override fun onResume() {
        super.onResume()
        ScreenCaptureService.stateListener = this
        syncUiWithStreamingState()
        updateTouchControlButtonState()
        if (!isStreaming && !isStarting && !isDiscovering && activeTarget == null) {
            startDiscovery()
        }
    }

    private fun updateTouchControlButtonState() {
        if (SuryacastAccessibilityService.isEnabled()) {
            btnEnableTouchControl.text = "✅ PC Mouse Control Active"
            btnEnableTouchControl.setTextColor(getColor(R.color.accent_green))
        } else {
            btnEnableTouchControl.text = "🖱️ Enable PC Mouse Control"
            btnEnableTouchControl.setTextColor(getColor(R.color.accent_cyan))
        }
    }

    private fun syncUiWithStreamingState() {
        isStreaming = ScreenCaptureService.isStreamingActive
        if (isStreaming) {
            isStarting = false
            btnStartCapture.text = getString(R.string.stop_capture)
            btnStartCapture.setBackgroundColor(getColor(android.R.color.holo_red_dark))
            val host = ScreenCaptureService.connectedHost ?: "PC"
            txtStatus.text = "Mirroring screen live to PC ($host)"
            btnFindPc.isEnabled = false
            btnConnectIp.isEnabled = false
            etManualIp.isEnabled = false
        } else if (!isStarting) {
            btnStartCapture.text = getString(R.string.start_capture)
            btnStartCapture.setBackgroundColor(getColor(R.color.accent_green))
            btnFindPc.isEnabled = true
            btnConnectIp.isEnabled = true
            etManualIp.isEnabled = true
            val target = activeTarget
            if (target != null) {
                val method = if (target.type == ServerDiscovery.ConnectionType.USB) "USB (0ms latency)" else "Wi-Fi"
                val label = target.hostName ?: target.host
                txtStatus.text = "Connected to $label via $method!"
            }
            updatePresetSummary(target)
        }
    }

    private fun updatePresetSummary(target: ServerDiscovery.ConnectionTarget?) {
        val cfg = target?.remoteConfig
        if (cfg != null) {
            val codecName = if (cfg.codec == Protocol.CODEC_HEVC) "HEVC" else "H.264"
            val bitrateLabel = if (cfg.bitrateKbps > 0) " • ${cfg.bitrateKbps / 1000} Mbps" else ""
            val hostLabel = target.hostName?.let { "$it • " } ?: ""
            txtPresetSummary.text = "PC Preset: $hostLabel${cfg.width}×${cfg.height} @ ${cfg.fps} FPS • $codecName$bitrateLabel"
        } else if (target != null) {
            val defaultBitrate = if (target.type == ServerDiscovery.ConnectionType.USB) 24 else 16
            txtPresetSummary.text = "PC Preset: ${target.host} • 1080p60 H.264 • $defaultBitrate Mbps"
        } else {
            txtPresetSummary.text = "PC Preset: Auto (1080p60 H.264 default)"
        }
    }

    override fun onDestroy() {
        if (ScreenCaptureService.stateListener == this) {
            ScreenCaptureService.stateListener = null
        }
        super.onDestroy()
    }

    private fun startDiscovery() {
        if (isStreaming || isStarting || isDiscovering) return
        isDiscovering = true

        progressBar.visibility = View.VISIBLE
        btnFindPc.isEnabled = false
        btnConnectIp.isEnabled = false
        txtStatus.text = "Searching for Windows PC..."

        CoroutineScope(Dispatchers.Main).launch {
            val result = try {
                discovery.discoverServer(this@MainActivity) { statusMsg ->
                    runOnUiThread {
                        if (!isStreaming && !isStarting) {
                            txtStatus.text = statusMsg
                        }
                    }
                }
            } finally {
                isDiscovering = false
            }

            progressBar.visibility = View.GONE
            btnFindPc.isEnabled = !isStreaming
            btnConnectIp.isEnabled = !isStreaming
            btnStartCapture.isEnabled = true

            if (!isStreaming && !isStarting) {
                if (result != null) {
                    activeTarget = result
                    if (result.type == ServerDiscovery.ConnectionType.WIFI && result.host != "127.0.0.1") {
                        etManualIp.setText(result.host)
                    }
                    val method = if (result.type == ServerDiscovery.ConnectionType.USB) "USB (0ms latency)" else "Wi-Fi"
                    val label = result.hostName ?: result.host
                    txtStatus.text = "Connected to $label via $method!"
                    updatePresetSummary(result)
                } else {
                    txtStatus.text = "Ready to Stream! (USB / Wi-Fi / Manual IP)"
                    updatePresetSummary(null)
                }
            }
        }
    }

    private fun requestScreenCapture() {
        val projectionManager = getSystemService(Context.MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
        val intent = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
            projectionManager.createScreenCaptureIntent(
                MediaProjectionConfig.createConfigForUserChoice()
            )
        } else {
            projectionManager.createScreenCaptureIntent()
        }
        captureLauncher.launch(intent)
    }

    private fun startScreenCaptureService(
        resultCode: Int,
        data: Intent,
        host: String,
        port: Int,
        audioPort: Int,
        target: ServerDiscovery.ConnectionTarget?
    ) {
        try {
            val (screenWidth, screenHeight, screenDpi) = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                val windowMetrics = windowManager.currentWindowMetrics
                val bounds = windowMetrics.bounds
                val density = resources.configuration.densityDpi
                Triple(bounds.width(), bounds.height(), density)
            } else {
                val metrics = DisplayMetrics()
                @Suppress("DEPRECATION")
                windowManager.defaultDisplay.getRealMetrics(metrics)
                Triple(metrics.widthPixels, metrics.heightPixels, metrics.densityDpi)
            }

            val remoteCfg = target?.remoteConfig
            val requestedMax = if (remoteCfg != null && remoteCfg.width > 0 && remoteCfg.height > 0) {
                maxOf(remoteCfg.width, remoteCfg.height)
            } else {
                1920
            }

            val isLandscape = screenWidth >= screenHeight
            val (alignedWidth, alignedHeight) = VideoEncoder.computeAlignedDimensions(
                physW = screenWidth,
                physH = screenHeight,
                requestedMaxEdge = requestedMax,
                isLandscape = isLandscape
            )

            val targetFps = if (remoteCfg != null && remoteCfg.fps > 0) remoteCfg.fps else 60
            val targetCodec = remoteCfg?.codec ?: Protocol.CODEC_H264
            val targetBitrateKbps = when {
                remoteCfg != null && remoteCfg.bitrateKbps > 0 -> remoteCfg.bitrateKbps
                target?.type == ServerDiscovery.ConnectionType.USB -> 24000
                else -> 16000
            }

            val serviceIntent = Intent(this, ScreenCaptureService::class.java).apply {
                action = ScreenCaptureService.ACTION_START
                putExtra(ScreenCaptureService.EXTRA_RESULT_CODE, resultCode)
                putExtra(ScreenCaptureService.EXTRA_DATA_INTENT, data)
                putExtra(ScreenCaptureService.EXTRA_HOST, host)
                putExtra(ScreenCaptureService.EXTRA_PORT, port)
                putExtra(ScreenCaptureService.EXTRA_AUDIO_PORT, audioPort)
                putExtra(ScreenCaptureService.EXTRA_WIDTH, alignedWidth)
                putExtra(ScreenCaptureService.EXTRA_HEIGHT, alignedHeight)
                putExtra(ScreenCaptureService.EXTRA_DPI, screenDpi)
                putExtra(ScreenCaptureService.EXTRA_FPS, targetFps)
                putExtra(ScreenCaptureService.EXTRA_CODEC, targetCodec)
                putExtra(ScreenCaptureService.EXTRA_BITRATE_KBPS, targetBitrateKbps)
            }

            ContextCompat.startForegroundService(this, serviceIntent)
            txtStatus.text = "Connecting to Windows PC..."
        } catch (e: Exception) {
            isStarting = false
            txtStatus.text = "Failed to start capture: ${e.message}"
        }
    }

    private fun stopScreenCaptureService() {
        val serviceIntent = Intent(this, ScreenCaptureService::class.java).apply {
            action = ScreenCaptureService.ACTION_STOP
        }
        startService(serviceIntent)
        onStreamingStopped("Stopped by user")
    }

    // ScreenCaptureService.StreamStateListener Implementation
    override fun onStreamingStarted(host: String, port: Int) {
        runOnUiThread {
            isStarting = false
            isStreaming = true
            btnStartCapture.text = getString(R.string.stop_capture)
            btnStartCapture.setBackgroundColor(getColor(android.R.color.holo_red_dark))
            btnFindPc.isEnabled = false
            btnConnectIp.isEnabled = false
            etManualIp.isEnabled = false
            txtStatus.text = "Mirroring screen live to PC ($host)"
        }
    }

    override fun onStreamingStopped(reason: String?) {
        runOnUiThread {
            isStarting = false
            isStreaming = false
            btnStartCapture.text = getString(R.string.start_capture)
            btnStartCapture.setBackgroundColor(getColor(R.color.accent_green))
            btnFindPc.isEnabled = true
            btnConnectIp.isEnabled = true
            etManualIp.isEnabled = true
            txtStatus.text = if (reason != null) "Streaming stopped: $reason" else "Ready to Stream!"
        }
    }

    override fun onStreamingError(error: String) {
        runOnUiThread {
            isStarting = false
            isStreaming = false
            btnStartCapture.text = getString(R.string.start_capture)
            btnStartCapture.setBackgroundColor(getColor(R.color.accent_green))
            btnFindPc.isEnabled = true
            btnConnectIp.isEnabled = true
            etManualIp.isEnabled = true
            txtStatus.text = error
        }
    }
}
