package com.suryacast.companion

import android.app.Activity
import android.content.Context
import android.content.Intent
import android.media.projection.MediaProjectionConfig
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Bundle
import android.util.DisplayMetrics
import android.view.View
import android.widget.Button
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
    private lateinit var progressBar: ProgressBar
    private lateinit var btnFindPc: Button
    private lateinit var btnStartCapture: Button

    private val discovery = ServerDiscovery()
    private var activeTarget: ServerDiscovery.ConnectionTarget? = null
    private var isStreaming = false
    private var isStarting = false

    private val permissionsLauncher = registerForActivityResult(
        ActivityResultContracts.RequestMultiplePermissions()
    ) { _ ->
        // Permissions processed
    }

    private val captureLauncher = registerForActivityResult(
        ActivityResultContracts.StartActivityForResult()
    ) { result ->
        if (result.resultCode == Activity.RESULT_OK && result.data != null) {
            val host = activeTarget?.host ?: "127.0.0.1"
            val port = activeTarget?.port ?: 8888
            startScreenCaptureService(result.resultCode, result.data!!, host, port)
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
        progressBar = findViewById(R.id.progressBar)
        btnFindPc = findViewById(R.id.btnFindPc)
        btnStartCapture = findViewById(R.id.btnStartCapture)

        ScreenCaptureService.stateListener = this
        syncUiWithStreamingState()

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
                isStarting = true
                txtStatus.text = "Starting screen capture..."
                requestScreenCapture()
            }
        }

        // Request runtime permissions gracefully
        val permissions = mutableListOf(android.Manifest.permission.RECORD_AUDIO)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            permissions.add(android.Manifest.permission.POST_NOTIFICATIONS)
        }
        permissionsLauncher.launch(permissions.toTypedArray())

        // Auto-run discovery on startup
        if (!isStreaming && activeTarget == null) {
            startDiscovery()
        }

        handleAutoPrompt(intent)
    }

    override fun onNewIntent(intent: Intent?) {
        super.onNewIntent(intent)
        setIntent(intent)
        handleAutoPrompt(intent)
    }

    private fun handleAutoPrompt(intent: Intent?) {
        if (intent == null) return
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
    }

    override fun onResume() {
        super.onResume()
        ScreenCaptureService.stateListener = this
        syncUiWithStreamingState()
        if (!isStreaming && !isStarting && activeTarget == null) {
            startDiscovery()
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
            if (activeTarget != null) {
                val method = if (activeTarget!!.type == ServerDiscovery.ConnectionType.USB) "USB (0ms latency)" else "Wi-Fi"
                txtStatus.text = "Connected to Windows PC via $method!"
            }
        }
    }

    override fun onDestroy() {
        if (ScreenCaptureService.stateListener == this) {
            ScreenCaptureService.stateListener = null
        }
        super.onDestroy()
    }

    private fun startDiscovery() {
        if (isStreaming || isStarting) return

        progressBar.visibility = View.VISIBLE
        btnFindPc.isEnabled = false
        txtStatus.text = "Searching for Windows PC..."

        CoroutineScope(Dispatchers.Main).launch {
            val result = discovery.discoverServer(this@MainActivity) { statusMsg ->
                runOnUiThread {
                    if (!isStreaming && !isStarting) {
                        txtStatus.text = statusMsg
                    }
                }
            }

            progressBar.visibility = View.GONE
            btnFindPc.isEnabled = true
            btnStartCapture.isEnabled = true

            if (!isStreaming && !isStarting) {
                if (result != null) {
                    activeTarget = result
                    val method = if (result.type == ServerDiscovery.ConnectionType.USB) "USB (0ms latency)" else "Wi-Fi"
                    txtStatus.text = "Connected to Windows PC via $method!"
                } else {
                    txtStatus.text = "Ready to Stream! (USB / Wi-Fi auto-detect)"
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

    private fun startScreenCaptureService(resultCode: Int, data: Intent, host: String, port: Int) {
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

            // Hardware encoders strictly require dimensions within mobile VPU limits (max 1920 on long edge) and aligned to 16
            // Clamping the long edge prevents hardware encoder rejection and software fallback (which causes frame drops & lag)
            val major = maxOf(screenWidth, screenHeight)
            val minor = minOf(screenWidth, screenHeight)
            val targetMajor = minOf(major, 1920)
            val targetMinor = (minor * targetMajor) / major

            val alignedMajor = maxOf(16, ((targetMajor + 8) / 16) * 16)
            val alignedMinor = maxOf(16, ((targetMinor + 8) / 16) * 16)

            val alignedWidth = if (screenWidth >= screenHeight) alignedMajor else alignedMinor
            val alignedHeight = if (screenWidth >= screenHeight) alignedMinor else alignedMajor

            // 60 FPS is the optimal, low-latency sweet spot for mobile hardware encoders
            // It prevents encoder queueing, maintains double the bit-budget per frame, and eliminates text compression blur
            val targetFps = 60

            val serviceIntent = Intent(this, ScreenCaptureService::class.java).apply {
                action = ScreenCaptureService.ACTION_START
                putExtra(ScreenCaptureService.EXTRA_RESULT_CODE, resultCode)
                putExtra(ScreenCaptureService.EXTRA_DATA_INTENT, data)
                putExtra(ScreenCaptureService.EXTRA_HOST, host)
                putExtra(ScreenCaptureService.EXTRA_PORT, port)
                putExtra(ScreenCaptureService.EXTRA_WIDTH, alignedWidth)
                putExtra(ScreenCaptureService.EXTRA_HEIGHT, alignedHeight)
                putExtra(ScreenCaptureService.EXTRA_DPI, screenDpi)
                putExtra(ScreenCaptureService.EXTRA_FPS, targetFps)
                putExtra(ScreenCaptureService.EXTRA_CODEC, Protocol.CODEC_H264)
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
