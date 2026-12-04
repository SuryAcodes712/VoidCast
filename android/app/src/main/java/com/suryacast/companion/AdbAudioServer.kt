package com.suryacast.companion

import android.annotation.SuppressLint
import android.app.Application
import android.app.Instrumentation
import android.content.AttributionSource
import android.content.Context
import android.content.ContextWrapper
import android.content.pm.ApplicationInfo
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
 * Initializes an ActivityThread + ShellFakeContext modeled after scrcpy 5.0.1
 * (`Workarounds` + `FakeContext`) so `REMOTE_SUBMIX` and `AudioPolicy` (`AUDIO_SERVICE`)
 * capture playback and VoIP friend voice cleanly without echoing the local phone mic.
 */
object AdbAudioServer {

    private var activityThreadClass: Class<*>? = null
    private var activityThreadInstance: Any? = null

    @SuppressLint("PrivateApi", "DiscouragedPrivateApi")
    private fun ensureActivityThread(): Pair<Class<*>?, Any?> {
        if (activityThreadInstance != null) return activityThreadClass to activityThreadInstance

        val atClass = try {
            Class.forName("android.app.ActivityThread")
        } catch (t: Throwable) {
            System.err.println("Warning: ActivityThread class lookup failed: ${t.message}")
            return null to null
        }
        activityThreadClass = atClass

        // scrcpy Workarounds pattern: instantiate ActivityThread directly, populate sCurrentActivityThread
        // and mark mSystemThread = true; fall back to systemMain() if restricted.
        var instance: Any? = try {
            val ctor = atClass.getDeclaredConstructor()
            ctor.isAccessible = true
            val at = ctor.newInstance()
            try {
                val currentField = atClass.getDeclaredField("sCurrentActivityThread")
                currentField.isAccessible = true
                currentField.set(null, at)
            } catch (_: Throwable) {}
            try {
                val sysThreadField = atClass.getDeclaredField("mSystemThread")
                sysThreadField.isAccessible = true
                sysThreadField.setBoolean(at, true)
            } catch (_: Throwable) {}
            at
        } catch (_: Throwable) {
            null
        }

        if (instance == null) {
            instance = try {
                atClass.getDeclaredMethod("systemMain").invoke(null)
            } catch (_: Throwable) {
                try {
                    atClass.getDeclaredMethod("currentActivityThread").invoke(null)
                } catch (_: Throwable) {
                    null
                }
            }
        }

        activityThreadInstance = instance
        return atClass to instance
    }

    @SuppressLint("PrivateApi", "DiscouragedPrivateApi")
    private fun applyShellWorkarounds(shellContext: Context) {
        val (atClass, at) = ensureActivityThread()
        if (atClass == null || at == null) return

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            try {
                val configControllerClass = Class.forName("android.app.ConfigurationController")
                val internalClass = Class.forName("android.app.ActivityThreadInternal")
                val ctor = configControllerClass.getDeclaredConstructor(internalClass)
                ctor.isAccessible = true
                val controller = ctor.newInstance(at)
                val field = atClass.getDeclaredField("mConfigurationController")
                field.isAccessible = true
                field.set(at, controller)
            } catch (_: Throwable) {}
        }

        if (!Build.BRAND.equals("ONYX", ignoreCase = true)) {
            try {
                val appBindDataClass = Class.forName("android.app.ActivityThread\$AppBindData")
                val bindDataCtor = appBindDataClass.getDeclaredConstructor()
                bindDataCtor.isAccessible = true
                val bindData = bindDataCtor.newInstance()

                val appInfo = ApplicationInfo().apply {
                    packageName = "com.android.shell"
                    processName = "com.android.shell"
                    uid = Process.myUid()
                }
                val appInfoField = appBindDataClass.getDeclaredField("appInfo")
                appInfoField.isAccessible = true
                appInfoField.set(bindData, appInfo)

                val boundAppField = atClass.getDeclaredField("mBoundApplication")
                boundAppField.isAccessible = true
                boundAppField.set(at, bindData)
            } catch (t: Throwable) {
                System.err.println("Warning: fillAppInfo failed: ${t.javaClass.simpleName}: ${t.message}")
            }
        }

        try {
            val app = Instrumentation.newApplication(Application::class.java, shellContext)
            val initAppField = atClass.getDeclaredField("mInitialApplication")
            initAppField.isAccessible = true
            initAppField.set(at, app)
        } catch (_: Throwable) {}
    }

    private fun getSystemContextBase(): Context? {
        val (atClass, at) = ensureActivityThread()
        if (atClass == null || at == null) return null
        return try {
            atClass.getDeclaredMethod("getSystemContext").invoke(at) as? Context
        } catch (t: Throwable) {
            System.err.println("Warning: getSystemContext failed: ${t.javaClass.simpleName}: ${t.message}")
            null
        }
    }

    private class ShellFakeContext(base: Context?) : ContextWrapper(base) {
        private val shellAttributionSource: Any? =
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
                val uid = Process.myUid().takeIf { it > 0 } ?: 2000
                AttributionSource.Builder(uid)
                    .setPackageName("com.android.shell")
                    .build()
            } else {
                null
            }

        override fun getPackageName(): String = "com.android.shell"

        override fun getOpPackageName(): String = "com.android.shell"

        override fun getApplicationContext(): Context = this

        override fun createPackageContext(packageName: String?, flags: Int): Context = this

        override fun getDeviceId(): Int = 0

        @RequiresApi(Build.VERSION_CODES.S)
        override fun getAttributionSource(): AttributionSource {
            return shellAttributionSource as AttributionSource
        }

        override fun getSystemService(name: String): Any? {
            val service = super.getSystemService(name) ?: return null
            if (name == "clipboard" || name == "semclipboard" || name == "activity") {
                try {
                    val mContextField = service.javaClass.getDeclaredField("mContext")
                    mContextField.isAccessible = true
                    mContextField.set(service, this)
                } catch (_: Throwable) {}
            }
            return service
        }
    }

    @JvmStatic
    fun main(args: Array<String>) {
        if (Looper.getMainLooper() == null) {
            @Suppress("DEPRECATION")
            Looper.prepareMainLooper()
        }

        val host = args.getOrNull(0)?.takeIf { it.isNotBlank() } ?: "127.0.0.1"
        val port = args.getOrNull(1)?.toIntOrNull() ?: 7002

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
            val shellContext = ShellFakeContext(getSystemContextBase())
            applyShellWorkarounds(shellContext)
            val captureEngine = AudioCaptureEngine(
                onStreamError = { _ ->
                    doneLatch.countDown()
                }
            )
            engine = captureEngine

            var methodLabel = ""
            var started = false

            // 1. On Android 13+ (SDK 33+), prefer scrcpy AudioPlaybackCapture (ROUTE_FLAG_LOOP_BACK across all
            // 13 usages incl. MEDIA, GAME, VOICE_COMMUNICATION). Unlike REMOTE_SUBMIX, AudioPolicy overrides
            // game setSpeakerphoneOn(true) in MODE_IN_COMMUNICATION so game + friend voice don't leak to speaker.
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                methodLabel = "AudioPolicy"
                started = captureEngine.startAudioPolicyPlaybackCapture(shellContext, out)
            }

            // 2. REMOTE_SUBMIX (primary on Android 10-12, fallback on 13+)
            if (!started) {
                methodLabel = "REMOTE_SUBMIX"
                started = captureEngine.startRemoteSubmixCapture(shellContext, out)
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
            }

            // 3. Final fallback to AudioPolicy on pre-13 if REMOTE_SUBMIX failed
            if (!started && Build.VERSION.SDK_INT < Build.VERSION_CODES.TIRAMISU) {
                methodLabel = "AudioPolicy"
                started = captureEngine.startAudioPolicyPlaybackCapture(shellContext, out)
            }

            if (!started) {
                System.err.println("ERROR: Failed to start ADB playback/submix capture under shell uid=${Process.myUid()} on SDK=${Build.VERSION.SDK_INT}")
                try { s.close() } catch (_: Throwable) {}
                System.exit(2)
                return
            }

            println("READY: AdbAudioServer streaming $methodLabel AAC-LC 256kbps to $host:$port")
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
