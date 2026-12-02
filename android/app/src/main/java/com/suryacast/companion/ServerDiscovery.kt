package com.suryacast.companion

import android.content.Context
import android.net.wifi.WifiManager
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.withContext
import java.net.Inet4Address
import java.net.InetSocketAddress
import java.net.NetworkInterface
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
        const val DEFAULT_PORT = 8888
        private const val USB_PROBE_TIMEOUT_MS = 300
        private const val WIFI_PROBE_TIMEOUT_MS = 350

        fun getUsbLocalhostTarget(): ConnectionTarget {
            return ConnectionTarget("127.0.0.1", DEFAULT_PORT, ConnectionType.USB)
        }

        fun getLocalDeviceIp(): String? {
            try {
                val interfaces = NetworkInterface.getNetworkInterfaces() ?: return null
                for (iface in interfaces) {
                    if (iface.isLoopback || !iface.isUp) continue
                    for (addr in iface.inetAddresses) {
                        if (!addr.isLoopbackAddress && addr is Inet4Address) {
                            val ip = addr.hostAddress
                            if (ip != null && !ip.startsWith("127.")) {
                                return ip
                            }
                        }
                    }
                }
            } catch (_: Exception) {}
            return null
        }

        fun generateCandidateIPs(deviceIp: String?): List<String> {
            if (deviceIp == null || !deviceIp.contains(".")) return listOf("192.168.1.8", "192.168.1.1")

            val parts = deviceIp.split(".")
            if (parts.size != 4) return listOf("192.168.1.8")

            val prefix = "${parts[0]}.${parts[1]}.${parts[2]}"
            val selfHost = parts[3].toIntOrNull() ?: -1

            val candidates = mutableListOf<String>()

            // Priority 1: Known PC IP (8), router/gateway (1) and common DHCP assignments
            val prioritizedHosts = intArrayOf(8, 1, 2, 3, 4, 5, 7, 10, 20, 50, 100, 101, 102, 103, 104, 105)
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

        // Step 1: Probe USB localhost first (fastest, 0ms latency)
        report("Checking USB connection (127.0.0.1:$DEFAULT_PORT)...")
        if (probePort("127.0.0.1", DEFAULT_PORT, USB_PROBE_TIMEOUT_MS)) {
            report("Found Windows PC via USB!")
            return@withContext getUsbLocalhostTarget()
        }

        // Step 2: Wi-Fi Subnet Scanning
        report("Scanning local Wi-Fi network for Windows PC...")
        val localIp = getLocalDeviceIp() ?: getLocalWifiIpAddress(context)
        if (localIp != null) {
            val candidates = generateCandidateIPs(localIp)

            // Probe priority hosts first
            val priorityGroup = candidates.take(16)
            for (host in priorityGroup) {
                if (probePort(host, DEFAULT_PORT, WIFI_PROBE_TIMEOUT_MS)) {
                    report("Found Windows PC via Wi-Fi: $host")
                    return@withContext ConnectionTarget(host, DEFAULT_PORT, ConnectionType.WIFI)
                }
            }

            // Probe remaining candidates in fast parallel batches of 20
            val remaining = candidates.drop(16)
            for (chunk in remaining.chunked(20)) {
                report("Scanning local network for PC...")
                val found = coroutineScope {
                    chunk.map { ip ->
                        async(Dispatchers.IO) {
                            if (probePort(ip, DEFAULT_PORT, WIFI_PROBE_TIMEOUT_MS)) ip else null
                        }
                    }.awaitAll().firstOrNull { it != null }
                }

                if (found != null) {
                    report("Found Windows PC via Wi-Fi: $found")
                    return@withContext ConnectionTarget(found, DEFAULT_PORT, ConnectionType.WIFI)
                }
            }
        }

        report("Windows PC not found. Ensure Suryacast receiver is running on PC.")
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
