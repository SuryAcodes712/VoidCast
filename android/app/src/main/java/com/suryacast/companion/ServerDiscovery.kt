package com.suryacast.companion

import android.content.Context
import android.net.wifi.WifiManager
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import java.net.InetSocketAddress
import java.net.Socket
import java.util.Locale

class ServerDiscovery {

    enum class ConnectionType {
        USB,
        WIFI
    }

    data class ConnectionTarget(
        val host: String,
        val port: Int,
        val type: ConnectionType
    )

    companion object {
        private const val DEFAULT_PORT = 8888
        private const val USB_PROBE_TIMEOUT_MS = 600
        private const val WIFI_PROBE_TIMEOUT_MS = 400

        fun getUsbLocalhostTarget(): ConnectionTarget {
            return ConnectionTarget("127.0.0.1", DEFAULT_PORT, ConnectionType.USB)
        }

        fun generateCandidateIPs(deviceIp: String?): List<String> {
            if (deviceIp == null || !deviceIp.contains(".")) return emptyList()

            val parts = deviceIp.split(".")
            if (parts.size != 4) return emptyList()

            val prefix = "${parts[0]}.${parts[1]}.${parts[2]}"
            val selfHost = parts[3].toIntOrNull() ?: -1

            val candidates = mutableListOf<String>()

            // Priority 1: Common router/gateway and typical developer PC IPs
            val prioritizedHosts = intArrayOf(1, 2, 100, 101, 102, 103, 104, 105, 50, 10, 20)
            for (h in prioritizedHosts) {
                if (h != selfHost) {
                    candidates.add("$prefix.$h")
                }
            }

            // Priority 2: Rest of subnet (1..254)
            for (h in 1..254) {
                if (h != selfHost && !prioritizedHosts.contains(h)) {
                    candidates.add("$prefix.$h")
                }
            }

            return candidates
        }

        fun probePort(host: String, port: Int, timeoutMs: Int): Boolean {
            return try {
                Socket().use { socket ->
                    socket.connect(InetSocketAddress(host, port), timeoutMs)
                    true
                }
            } catch (e: Exception) {
                false
            }
        }
    }

    suspend fun discoverServer(
        context: Context?,
        onProgress: suspend (String) -> Unit
    ): ConnectionTarget? = withContext(Dispatchers.IO) {
        suspend fun report(msg: String) {
            withContext(Dispatchers.Main) {
                try { onProgress(msg) } catch (_: Exception) {}
            }
        }

        // Step 1: Probe USB localhost first (fastest)
        report("Checking USB connection (127.0.0.1:$DEFAULT_PORT)...")
        if (probePort("127.0.0.1", DEFAULT_PORT, USB_PROBE_TIMEOUT_MS)) {
            report("Found Windows PC via USB!")
            return@withContext getUsbLocalhostTarget()
        }

        // Step 2: Wi-Fi Subnet Scanning
        report("Scanning local Wi-Fi network for Windows PC...")
        val localIp = getLocalWifiIpAddress(context)
        if (localIp != null) {
            val candidates = generateCandidateIPs(localIp)
            for ((index, candidate) in candidates.withIndex()) {
                if (index < 12 || index % 20 == 0) {
                    report("Scanning: $candidate:$DEFAULT_PORT...")
                }

                if (probePort(candidate, DEFAULT_PORT, WIFI_PROBE_TIMEOUT_MS)) {
                    report("Found Windows PC via Wi-Fi: $candidate")
                    return@withContext ConnectionTarget(candidate, DEFAULT_PORT, ConnectionType.WIFI)
                }
            }
        }

        report("Windows PC not found. Ensure Suryacast receiver is running and port $DEFAULT_PORT is open.")
        return@withContext null
    }

    private fun getLocalWifiIpAddress(context: Context?): String? {
        if (context == null) return null
        return try {
            val wifiManager = context.applicationContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager
            val ipInt = wifiManager?.connectionInfo?.ipAddress ?: 0
            if (ipInt == 0) return null

            String.format(
                Locale.US,
                "%d.%d.%d.%d",
                ipInt and 0xff,
                ipInt shr 8 and 0xff,
                ipInt shr 16 and 0xff,
                ipInt shr 24 and 0xff
            )
        } catch (e: Exception) {
            null
        }
    }
}
