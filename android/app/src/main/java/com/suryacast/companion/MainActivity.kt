package com.suryacast.companion

import android.Manifest
import android.annotation.SuppressLint
import android.app.Activity
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.media.projection.MediaProjectionConfig
import android.media.projection.MediaProjectionManager
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.PowerManager
import android.provider.Settings
import android.util.DisplayMetrics
import android.view.View
import android.widget.Button
import android.widget.ProgressBar
import android.widget.TextView
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import androidx.core.app.ActivityCompat
import androidx.core.content.ContextCompat
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch

class MainActivity : AppCompatActivity(), ScreenCaptureService.Companion.StreamStateListener {

    companion object {
        const val EXTRA_AUTO_PROMPT = "extra_auto_prompt"
        private const val PREFS_PERMS = "suryacast_perm_prefs"
        private const val KEY_PERMS_PROMPTED = "runtime_perms_prompted"

        fun computeMissingPermissions(
            sdkInt: Int,
            hasRecordAudio: Boolean,
            hasPostNotifications: Boolean
        ): Array<String> {
            val missing = mutableListOf<String>()
            if (!hasRecordAudio) {
                missing.add(Manifest.permission.RECORD_AUDIO)
            }
            if (sdkInt >= Build.VERSION_CODES.TIRAMISU && !hasPostNotifications) {
                missing.add(Manifest.permission.POST_NOTIFICATIONS)
            }
            return missing.toTypedArray()
        }
    }

    private lateinit var txtStatus: TextView
    private lateinit var txtPresetSummary: TextView
    private lateinit var progressBar: ProgressBar
    private lateinit var btnFindPc: Button
    private lateinit var btnGrantPermissions: Button
    private lateinit var btnBatteryOptimization: Button
    private lateinit var btnEnableTouchControl: Button
    private lateinit var btnStartCapture: Button

    private val discovery = ServerDiscovery()
    private var activeTarget: ServerDiscovery.ConnectionTarget? = null
    private var isStreaming = false
    private var isStarting = false
    private var isDiscovering = false
    private var pendingAutoPromptAfterPerms = false
    private var pendingCastAfterDiscovery = false

    private val permissionsLauncher = registerForActivityResult(
        ActivityResultContracts.RequestMultiplePermissions()
    ) { _ ->
        updatePermissionChecklistUi()
        if (pendingAutoPromptAfterPerms && !isStreaming && !isStarting && !ScreenCaptureService.isStreamingActive) {
            pendingAutoPromptAfterPerms = false
            beginCaptureFlow(bypassDiscoveryIfMissing = true)
        }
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
        btnFindPc = findViewById(R.id.btnFindPc)
        btnGrantPermissions = findViewById(R.id.btnGrantPermissions)
        btnBatteryOptimization = findViewById(R.id.btnBatteryOptimization)
        btnEnableTouchControl = findViewById(R.id.btnEnableTouchControl)
        btnStartCapture = findViewById(R.id.btnStartCapture)

        ScreenCaptureService.stateListener = this
        syncUiWithStreamingState()
        updatePermissionChecklistUi()
        updatePresetSummary(activeTarget)

        btnFindPc.setOnClickListener {
            if (isStreaming || ScreenCaptureService.isStreamingActive) {
                txtStatus.text = "Screen mirroring is active. Stop first to re-scan."
                return@setOnClickListener
            }
            startDiscovery()
        }

        btnStartCapture.setOnClickListener {
            if (isStreaming || ScreenCaptureService.isStreamingActive) {
                stopScreenCaptureService()
            } else {
                beginCaptureFlow(bypassDiscoveryIfMissing = false)
            }
        }

        btnGrantPermissions.setOnClickListener {
            handleGrantPermissionsClick()
        }

        btnBatteryOptimization.setOnClickListener {
            handleBatteryOptimizationClick()
        }

        btnEnableTouchControl.setOnClickListener {
            if (SuryacastAccessibilityService.isEnabled()) {
                txtStatus.text = "PC Mouse Control is already active!"
            } else {
                txtStatus.text = "Enable 'Suryacast Companion' in Accessibility Settings for PC mouse control."
                startActivity(Intent(Settings.ACTION_ACCESSIBILITY_SETTINGS))
            }
        }

        val isAutoPrompt = intent?.getBooleanExtra(EXTRA_AUTO_PROMPT, false) == true
        val missing = getMissingRuntimePermissions()
        if (missing.isNotEmpty()) {
            markPermissionsPrompted()
            pendingAutoPromptAfterPerms = isAutoPrompt
            permissionsLauncher.launch(missing)
        } else {
            handleIncomingIntent(intent)
        }

        if (!isStreaming && activeTarget == null) {
            startDiscovery()
        }
    }

    override fun onNewIntent(intent: Intent?) {
        super.onNewIntent(intent)
        setIntent(intent)
        handleIncomingIntent(intent)
    }

    private fun handleIncomingIntent(intent: Intent?) {
        if (intent == null) return

        val autoPrompt = intent.getBooleanExtra(EXTRA_AUTO_PROMPT, false)
        if (autoPrompt && !isStreaming && !isStarting && !ScreenCaptureService.isStreamingActive) {
            val missing = getMissingRuntimePermissions()
            if (missing.isNotEmpty()) {
                pendingAutoPromptAfterPerms = true
                markPermissionsPrompted()
                permissionsLauncher.launch(missing)
                return
            }
            btnStartCapture.postDelayed({
                if (!isStreaming && !isStarting && !ScreenCaptureService.isStreamingActive) {
                    beginCaptureFlow(bypassDiscoveryIfMissing = true)
                }
            }, 250)
        }
    }

    override fun onResume() {
        super.onResume()
        ScreenCaptureService.stateListener = this
        syncUiWithStreamingState()
        updatePermissionChecklistUi()
        if (!isStreaming && !isStarting && !isDiscovering && activeTarget == null) {
            startDiscovery()
        }
    }

    private fun getMissingRuntimePermissions(): Array<String> {
        val hasAudio = ContextCompat.checkSelfPermission(
            this,
            Manifest.permission.RECORD_AUDIO
        ) == PackageManager.PERMISSION_GRANTED
        val hasNotify = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            ContextCompat.checkSelfPermission(
                this,
                Manifest.permission.POST_NOTIFICATIONS
            ) == PackageManager.PERMISSION_GRANTED
        } else {
            true
        }
        return computeMissingPermissions(Build.VERSION.SDK_INT, hasAudio, hasNotify)
    }

    private fun markPermissionsPrompted() {
        getSharedPreferences(PREFS_PERMS, Context.MODE_PRIVATE)
            .edit()
            .putBoolean(KEY_PERMS_PROMPTED, true)
            .apply()
    }

    private fun wasPermissionsPromptedBefore(): Boolean {
        return getSharedPreferences(PREFS_PERMS, Context.MODE_PRIVATE)
            .getBoolean(KEY_PERMS_PROMPTED, false)
    }

    private fun isIgnoringBatteryOptimizations(): Boolean {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.M) return true
        val pm = getSystemService(Context.POWER_SERVICE) as? PowerManager ?: return true
        return pm.isIgnoringBatteryOptimizations(packageName)
    }

    private fun handleGrantPermissionsClick() {
        val missing = getMissingRuntimePermissions()
        if (missing.isEmpty()) {
            txtStatus.text = "Notifications & Audio permissions are already granted!"
            updatePermissionChecklistUi()
            return
        }

        val anyCanShowRationale = missing.any { ActivityCompat.shouldShowRequestPermissionRationale(this, it) }
        if (!wasPermissionsPromptedBefore() || anyCanShowRationale) {
            markPermissionsPrompted()
            permissionsLauncher.launch(missing)
        } else {
            txtStatus.text = "Enable Notifications & Microphone in App Info > Permissions."
            val appSettings = Intent(
                Settings.ACTION_APPLICATION_DETAILS_SETTINGS,
                Uri.fromParts("package", packageName, null)
            )
            startActivity(appSettings)
        }
    }

    @SuppressLint("BatteryLife")
    private fun handleBatteryOptimizationClick() {
        if (isIgnoringBatteryOptimizations()) {
            txtStatus.text = "Background battery is already unrestricted!"
            updatePermissionChecklistUi()
            return
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) {
            try {
                val reqIntent = Intent(
                    Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS,
                    Uri.parse("package:$packageName")
                )
                startActivity(reqIntent)
            } catch (_: Exception) {
                try {
                    startActivity(Intent(Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS))
                } catch (_: Exception) {}
            }
        }
    }

    private fun beginCaptureFlow(bypassDiscoveryIfMissing: Boolean) {
        if (isStreaming || isStarting || ScreenCaptureService.isStreamingActive) return

        // If user has never connected or found a PC yet, discover first so we don't waste Screen Cast prompt
        if (activeTarget == null && !bypassDiscoveryIfMissing) {
            if (isDiscovering) {
                pendingCastAfterDiscovery = true
                txtStatus.text = "Finding Windows PC before starting cast..."
            } else {
                pendingCastAfterDiscovery = true
                startDiscovery()
            }
            return
        }

        isStarting = true
        txtStatus.text = "Confirm Screen Cast prompt..."
        requestScreenCapture()
    }

    private fun updatePermissionChecklistUi() {
        val missing = getMissingRuntimePermissions()
        if (missing.isEmpty()) {
            btnGrantPermissions.text = "✅ Notifications & Audio Granted"
            btnGrantPermissions.setTextColor(getColor(R.color.accent_green))
        } else {
            btnGrantPermissions.text = "⚠️ Tap to Allow Notifications & Audio"
            btnGrantPermissions.setTextColor(getColor(R.color.accent_cyan))
        }

        if (isIgnoringBatteryOptimizations()) {
            btnBatteryOptimization.text = "✅ Background Battery Unrestricted"
            btnBatteryOptimization.setTextColor(getColor(R.color.accent_green))
        } else {
            btnBatteryOptimization.text = "🔋 Allow Background Mirroring (Recommended)"
            btnBatteryOptimization.setTextColor(getColor(R.color.accent_cyan))
        }

        updateTouchControlButtonState()
    }

    private fun updateTouchControlButtonState() {
        if (SuryacastAccessibilityService.isEnabled()) {
            btnEnableTouchControl.text = "✅ PC Mouse Control Active"
            btnEnableTouchControl.setTextColor(getColor(R.color.accent_green))
        } else {
            btnEnableTouchControl.text = "🖱️ Enable PC Mouse Control (Optional)"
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
        } else if (!isStarting) {
            btnStartCapture.text = getString(R.string.start_capture)
            btnStartCapture.setBackgroundColor(getColor(R.color.accent_green))
            btnFindPc.isEnabled = true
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
            btnStartCapture.isEnabled = true

            if (!isStreaming && !isStarting) {
                val shouldAutoCast = pendingCastAfterDiscovery
                pendingCastAfterDiscovery = false
                if (result != null) {
                    activeTarget = result
                    val method = if (result.type == ServerDiscovery.ConnectionType.USB) "USB (0ms latency)" else "Wi-Fi"
                    val label = result.hostName ?: result.host
                    txtStatus.text = "Connected to $label via $method!"
                    updatePresetSummary(result)
                    if (shouldAutoCast) {
                        isStarting = true
                        txtStatus.text = "Confirm Screen Cast prompt..."
                        requestScreenCapture()
                    }
                } else {
                    txtStatus.text = if (shouldAutoCast) {
                        "PC not found. Open Suryacast on Windows and tap Start Screen Cast."
                    } else {
                        "Ready to Stream! Open Suryacast on Windows PC."
                    }
                    updatePresetSummary(null)
                }
            } else {
                pendingCastAfterDiscovery = false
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
            txtStatus.text = error
        }
    }
}
