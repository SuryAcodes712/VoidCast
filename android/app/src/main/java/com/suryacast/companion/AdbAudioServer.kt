package com.suryacast.companion

import android.content.AttributionSource
import android.content.Context
import android.content.ContextWrapper
import android.os.Build
import android.os.Looper
import android.os.Process
import androidx.annotation.RequiresApi
import java.io.OutputStream
import java.net.InetSocketAddress
import java.net.Socket
import java.util.concurrent.CountDownLatch

/**
 * Shell-privileged (`app_process`, uid=2000) audio capture daemon executed via ADB.
 * Uses MediaRecorder.AudioSource.REMOTE_SUBMIX so Android redirects playback audio away
 * from the phone speaker directly to the PC over the USB tunnel (like `scrcpy --audio-source=output`).
 */
object AdbAudioServer {

    private class ShellFakeContext : ContextWrapper(null) {
        private val shellAttributionSource: Any? =
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
                AttributionSource.Builder(Process.myUid())
                    .setPackageName("com.android.shell")
                    .build()
            } else {
                null
            }

        override fun getPackageName(): String = "com.android.shell"

        override fun getOpPackageName(): String = "com.android.shell"

        override fun getApplicationContext(): Context = this

        @RequiresApi(Build.VERSION_CODES.S)
        override fun getAttributionSource(): AttributionSource {
            return shellAttributionSource as AttributionSource
        }
    }

    @JvmStatic
    fun main(args: Array<String>) {
        val host = args.getOrNull(0)?.takeIf { it.isNotBlank() } ?: "127.0.0.1"
        val port = args.getOrNull(1)?.toIntOrNull() ?: 7002

        if (Looper.getMainLooper() == null) {
            @Suppress("DEPRECATION")
            Looper.prepareMainLooper()
        }

        val doneLatch = CountDownLatch(1)
        var socket: Socket? = null
        var engine: AudioCaptureEngine? = null

        Runtime.getRuntime().addShutdownHook(Thread {
            try { engine?.stop() } catch (_: Throwable) {}
            try { socket?.close() } catch (_: Throwable) {}
            doneLatch.countDown()
        })

        // Exit immediately if PC closes the ADB shell stdin pipe (even while AudioRecord is idle)
        Thread({
            try {
                while (System.`in`.read() >= 0) {
                    // Wait for EOF or close
                }
            } catch (_: Throwable) {
            } finally {
                doneLatch.countDown()
            }
        }, "Suryacast-AdbStdinWatch").apply {
            isDaemon = true
            start()
        }

        try {
            val s = Socket()
            s.connect(InetSocketAddress(host, port), 2500)
            s.tcpNoDelay = true
            s.sendBufferSize = 64 * 1024
            socket = s

            val out: OutputStream = s.getOutputStream()
            val shellContext = ShellFakeContext()
            val captureEngine = AudioCaptureEngine(
                onStreamError = { _ ->
                    doneLatch.countDown()
                }
            )
            engine = captureEngine

            var started = captureEngine.startRemoteSubmixCapture(shellContext, out)
            if (!started && Build.VERSION.SDK_INT == Build.VERSION_CODES.R) {
                // Android 11 foreground shell workaround before retrying REMOTE_SUBMIX
                try {
                    Runtime.getRuntime()
                        .exec(arrayOf("am", "start", "-n", "com.android.shell/.HeapDumpActivity", "--activity-no-history"))
                        .waitFor()
                    Thread.sleep(200)
                } catch (_: Throwable) {}
                started = captureEngine.startRemoteSubmixCapture(shellContext, out)
            }

            if (!started) {
                System.err.println("ERROR: Failed to initialize REMOTE_SUBMIX AudioRecord under shell uid=${Process.myUid()} on SDK=${Build.VERSION.SDK_INT}")
                try { s.close() } catch (_: Throwable) {}
                System.exit(2)
                return
            }

            println("READY: AdbAudioServer streaming REMOTE_SUBMIX AAC-LC 256kbps to $host:$port")
            System.out.flush()
            doneLatch.await()
        } catch (t: Throwable) {
            System.err.println("ERROR: AdbAudioServer failed: ${t.javaClass.simpleName}: ${t.message}")
            System.err.flush()
            System.exit(1)
        } finally {
            try { engine?.stop() } catch (_: Throwable) {}
            try { socket?.close() } catch (_: Throwable) {}
        }
    }
}
