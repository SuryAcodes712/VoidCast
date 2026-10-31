package com.suryacast.companion

import android.app.Activity
import android.content.Context
import android.content.Intent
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

class MainActivity : AppCompatActivity() {

    private lateinit var txtStatus: TextView
    private lateinit var progressBar: ProgressBar
    private lateinit var btnFindPc: Button
    private lateinit var btnStartCapture: Button

    private val discovery = ServerDiscovery()
    private var activeTarget: ServerDiscovery.ConnectionTarget? =
        ServerDiscovery.ConnectionTarget("127.0.0.1", 8888, ServerDiscovery.ConnectionType.USB)
    private var isStreaming = false

    private val captureLauncher = registerForActivityResult(
        ActivityResultContracts.StartActivityForResult()
    ) { result ->
        if (result.resultCode == Activity.RESULT_OK && result.data != null) {
            val target = activeTarget ?: ServerDiscovery.ConnectionTarget("127.0.0.1", 8888, ServerDiscovery.ConnectionType.USB)
            startScreenCaptureService(result.resultCode, result.data!!, target.host, target.port)
        } else {
            txtStatus.text = "Screen capture permission was cancelled or denied."
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)

        txtStatus = findViewById(R.id.txtStatus)
        progressBar = findViewById(R.id.progressBar)
        btnFindPc = findViewById(R.id.btnFindPc)
        btnStartCapture = findViewById(R.id.btnStartCapture)

        btnFindPc.setOnClickListener {
            startDiscovery()
        }

        btnStartCapture.setOnClickListener {
            if (isStreaming) {
                stopScreenCaptureService()
            } else {
                requestScreenCapture()
            }
        }

        // Auto-run discovery on startup
        startDiscovery()
    }

    override fun onResume() {
        super.onResume()
        if (!isStreaming) {
            startDiscovery()
        }
    }

    private fun startDiscovery() {
        progressBar.visibility = View.VISIBLE
        btnFindPc.isEnabled = false
        txtStatus.text = getString(R.string.searching)

        CoroutineScope(Dispatchers.Main).launch {
            val result = discovery.discoverServer(this@MainActivity) { statusMsg ->
                txtStatus.text = statusMsg
            }

            progressBar.visibility = View.GONE
            btnFindPc.isEnabled = true
            btnStartCapture.isEnabled = true

            if (result != null) {
                activeTarget = result
                val method = if (result.type == ServerDiscovery.ConnectionType.USB) "USB" else "Wi-Fi"
                txtStatus.text = "Connected to Windows PC via $method (${result.host}:${result.port})!"
            } else {
                txtStatus.text = "Ready to Stream! (USB / Wi-Fi listening on port 8888)"
            }
        }
    }

    private fun requestScreenCapture() {
        val projectionManager = getSystemService(Context.MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
        // Shows Android system prompt: "Share a single app" or "Entire screen"
        captureLauncher.launch(projectionManager.createScreenCaptureIntent())
    }

    private fun startScreenCaptureService(resultCode: Int, data: Intent, host: String, port: Int) {
        val metrics = DisplayMetrics()
        windowManager.defaultDisplay.getRealMetrics(metrics)

        val serviceIntent = Intent(this, ScreenCaptureService::class.java).apply {
            action = ScreenCaptureService.ACTION_START
            putExtra(ScreenCaptureService.EXTRA_RESULT_CODE, resultCode)
            putExtra(ScreenCaptureService.EXTRA_DATA_INTENT, data)
            putExtra(ScreenCaptureService.EXTRA_HOST, host)
            putExtra(ScreenCaptureService.EXTRA_PORT, port)
            putExtra(ScreenCaptureService.EXTRA_WIDTH, metrics.widthPixels)
            putExtra(ScreenCaptureService.EXTRA_HEIGHT, metrics.heightPixels)
            putExtra(ScreenCaptureService.EXTRA_DPI, metrics.densityDpi)
            putExtra(ScreenCaptureService.EXTRA_FPS, 60)
            putExtra(ScreenCaptureService.EXTRA_CODEC, Protocol.CODEC_H264)
        }

        ContextCompat.startForegroundService(this, serviceIntent)

        isStreaming = true
        btnStartCapture.text = getString(R.string.stop_capture)
        btnStartCapture.setBackgroundColor(getColor(android.R.color.holo_red_dark))
        txtStatus.text = "Streaming live to $host:$port (Low Latency)"
    }

    private fun stopScreenCaptureService() {
        val serviceIntent = Intent(this, ScreenCaptureService::class.java).apply {
            action = ScreenCaptureService.ACTION_STOP
        }
        startService(serviceIntent)

        isStreaming = false
        btnStartCapture.text = getString(R.string.start_capture)
        btnStartCapture.setBackgroundColor(getColor(R.color.accent_green))
        txtStatus.text = "Streaming stopped."
    }
}
