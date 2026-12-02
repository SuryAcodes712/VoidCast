package com.suryacast.companion

import android.content.Context
import android.net.wifi.WifiManager
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.NetworkInterface
import java.net.Socket
import java.net.SocketTimeoutException
import java.net.URI
import java.net.URLDecoder
import java.nio.charset.StandardCharsets
import java.util.Locale

class ServerDiscovery {

    enum class ConnectionType {
        USB,
        WIFI
    }

    data class ConnectionTarget(
        val host: String,
        val port: Int,
        val type: ConnectionType,
        val audioControlPort: Int = Protocol.DEFAULT_AUDIO_CONTROL_PORT,
        val hostName: String? = null,
        val remoteConfig: Protocol.Config? = null
    )

    companion object {
        const val DEFAULT_PORT = Protocol.DEFAULT_PORT
        const val DISCOVERY_PORT = Protocol.DEFAULT_DISCOVERY_PORT
        const val DISCOVERY_PROBE = "SURYACAST_DISCOVER"

        private const val PREFS_NAME = "suryacast_prefs"
        private const val KEY_LAST_HOST = "last_pc_host"
        private const val KEY_LAST_PORT = "last_pc_port"
        private const val KEY_LAST_AUDIO_PORT = "last_pc_audio_port"

        private const val USB_PROBE_TIMEOUT_MS = 180
        private const val UDP_ATTEMPT_TIMEOUT_MS = 140
        private const val UDP_ATTEMPTS = 2
        private const val SAVED_TCP_PROBE_TIMEOUT_MS = 350

        fun getUsbLocalhostTarget(remoteConfig: Protocol.Config? = null): ConnectionTarget {
            return ConnectionTarget(
                host = "127.0.0.1",
                port = DEFAULT_PORT,
                type = ConnectionType.USB,
                audioControlPort = Protocol.DEFAULT_AUDIO_CONTROL_PORT,
                hostName = "USB",
                remoteConfig = remoteConfig
            )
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

        fun computeSubnetBroadcast(ip: String?): String? {
            if (ip.isNullOrBlank()) return null
            val parts = ip.trim().split(".")
            if (parts.size != 4) return null
            val octets = parts.map { it.toIntOrNull() }
            if (octets.any { it == null || it !in 0..255 }) return null
            return "${octets[0]}.${octets[1]}.${octets[2]}.255"
        }

        fun getBroadcastAddresses(localIp: String? = null): List<String> {
            val addresses = LinkedHashSet<String>()
            try {
                val interfaces = NetworkInterface.getNetworkInterfaces()
                if (interfaces != null) {
                    for (iface in interfaces) {
                        if (iface.isLoopback || !iface.isUp) continue
                        for (ifaceAddr in iface.interfaceAddresses) {
                            val addr = ifaceAddr.address
                            val broadcast = ifaceAddr.broadcast
                            if (addr is Inet4Address && broadcast is Inet4Address) {
                                val bcastIp = broadcast.hostAddress
                                if (!bcastIp.isNullOrBlank()) {
                                    addresses.add(bcastIp)
                                }
                            }
                        }
                    }
                }
            } catch (_: Exception) {}

            computeSubnetBroadcast(localIp)?.let { addresses.add(it) }
            addresses.add("255.255.255.255")
            return addresses.toList()
        }

        fun generateCandidateIPs(deviceIp: String?): List<String> {
            if (deviceIp == null || !deviceIp.contains(".")) return emptyList()

            val parts = deviceIp.split(".")
            if (parts.size != 4) return emptyList()
            if (parts.any { it.toIntOrNull() !in 0..255 }) return emptyList()

            val prefix = "${parts[0]}.${parts[1]}.${parts[2]}"
            val selfHost = parts[3].toIntOrNull() ?: -1

            val candidates = mutableListOf<String>()

            // Priority 1: Router/gateway and common DHCP assignments
            val prioritizedHosts = intArrayOf(1, 2, 3, 4, 5, 7, 8, 10, 20, 50, 100, 101, 102, 103, 104, 105)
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

        /**
         * Parses Windows UdpDiscoveryResponder reply:
         * SURYACAST_HOST=<machineName>;ip=<lanIp>;videoPort=<videoPort>;audioPort=<audioControlPort>;width=<width>;height=<height>;fps=<fps>;codec=<H264|HEVC>;bitrateKbps=<bitrateKbps>
         */
        fun parseDiscoveryReply(reply: String, senderIp: String? = null): ConnectionTarget? {
            val cleaned = reply.trim('\u0000', '\r', '\n', ' ', '\t')
            if (cleaned.isEmpty()) return null

            val fields = HashMap<String, String>()
            for (token in cleaned.split(';')) {
                val idx = token.indexOf('=')
                if (idx <= 0) continue
                val key = token.substring(0, idx).trim()
                val value = token.substring(idx + 1).trim()
                fields[key] = value
            }

            val hostName = fields["SURYACAST_HOST"] ?: return null
            val replyIp = fields["ip"]?.takeIf {
                it.isNotBlank() && it != "0.0.0.0" && (it != "127.0.0.1" || senderIp.isNullOrBlank())
            }
            val cleanSender = senderIp?.trim()?.takeIf { it.isNotBlank() && it != "0.0.0.0" }
            val resolvedIp = replyIp ?: cleanSender ?: return null

            val videoPort = fields["videoPort"]?.toIntOrNull()?.takeIf { it in 1..65535 } ?: DEFAULT_PORT
            val audioPort = fields["audioPort"]?.toIntOrNull()?.takeIf { it in 1..65535 }
                ?: Protocol.DEFAULT_AUDIO_CONTROL_PORT

            val width = fields["width"]?.toIntOrNull() ?: 0
            val height = fields["height"]?.toIntOrNull() ?: 0
            val fps = fields["fps"]?.toIntOrNull()?.takeIf { it > 0 } ?: 60
            val bitrateKbps = fields["bitrateKbps"]?.toIntOrNull()?.takeIf { it >= 0 } ?: 0
            val codecStr = fields["codec"]
            val codec = if (codecStr.equals("HEVC", ignoreCase = true) || codecStr.equals("H265", ignoreCase = true)) {
                Protocol.CODEC_HEVC
            } else {
                Protocol.CODEC_H264
            }

            val remoteConfig = if (width > 0 && height > 0) {
                Protocol.Config(
                    width = width,
                    height = height,
                    dpi = 320,
                    rotation = 0,
                    codec = codec,
                    fps = fps,
                    bitrateKbps = bitrateKbps
                )
            } else {
                null
            }

            val type = if (resolvedIp == "127.0.0.1") ConnectionType.USB else ConnectionType.WIFI
            return ConnectionTarget(
                host = resolvedIp,
                port = videoPort,
                type = type,
                audioControlPort = audioPort,
                hostName = hostName.ifBlank { null },
                remoteConfig = remoteConfig
            )
        }

        /**
         * Parses `suryacast://connect?host=<ip>&port=<videoPort>&audioPort=<audioControlPort>`
         */
        fun parseConnectUri(uriString: String?): ConnectionTarget? {
            if (uriString.isNullOrBlank()) return null
            return try {
                val uri = URI(uriString.trim())
                if (!uri.scheme.equals("suryacast", ignoreCase = true)) return null
                if (!uri.host.equals("connect", ignoreCase = true)) return null

                val params = HashMap<String, String>()
                val rawQuery = uri.rawQuery ?: return null
                for (pair in rawQuery.split('&')) {
                    if (pair.isEmpty()) continue
                    val idx = pair.indexOf('=')
                    val key = if (idx >= 0) pair.substring(0, idx) else pair
                    val value = if (idx >= 0) pair.substring(idx + 1) else ""
                    val decodedKey = URLDecoder.decode(key, StandardCharsets.UTF_8.name())
                    val decodedValue = URLDecoder.decode(value, StandardCharsets.UTF_8.name())
                    params[decodedKey] = decodedValue
                }

                val host = params["host"]?.trim()?.takeIf { it.isNotEmpty() } ?: return null
                val videoPort = params["port"]?.toIntOrNull()?.takeIf { it in 1..65535 } ?: DEFAULT_PORT
                val audioPort = params["audioPort"]?.toIntOrNull()?.takeIf { it in 1..65535 }
                    ?: Protocol.DEFAULT_AUDIO_CONTROL_PORT

                val type = if (host == "127.0.0.1" || host.equals("localhost", ignoreCase = true)) {
                    ConnectionType.USB
                } else {
                    ConnectionType.WIFI
                }

                ConnectionTarget(
                    host = host,
                    port = videoPort,
                    type = type,
                    audioControlPort = audioPort
                )
            } catch (_: Exception) {
                null
            }
        }

        fun probePort(host: String, port: Int, timeoutMs: Int): Boolean {
            return try {
                Socket().use { socket ->
                    socket.connect(InetSocketAddress(host, port), timeoutMs)
                    true
                }
            } catch (_: Exception) {
                false
            }
        }

        fun probeUdpTargets(
            targets: List<String>,
            discoveryPort: Int = DISCOVERY_PORT,
            timeoutMs: Int = UDP_ATTEMPT_TIMEOUT_MS,
            attempts: Int = UDP_ATTEMPTS
        ): ConnectionTarget? {
            if (targets.isEmpty()) return null
            val probeBytes = DISCOVERY_PROBE.toByteArray(StandardCharsets.UTF_8)
            var socket: DatagramSocket? = null
            try {
                socket = DatagramSocket().apply {
                    broadcast = true
                    soTimeout = timeoutMs
                }

                val recvBuf = ByteArray(1024)
                for (attempt in 0 until attempts) {
                    for (dest in targets) {
                        try {
                            val addr = InetAddress.getByName(dest)
                            val packet = DatagramPacket(probeBytes, probeBytes.size, addr, discoveryPort)
                            socket.send(packet)
                        } catch (_: Exception) {}
                    }

                    val deadline = System.currentTimeMillis() + timeoutMs
                    while (true) {
                        val remaining = (deadline - System.currentTimeMillis()).toInt()
                        if (remaining <= 0) break
                        try {
                            socket.soTimeout = remaining
                            val recvPacket = DatagramPacket(recvBuf, recvBuf.size)
                            socket.receive(recvPacket)
                            val reply = String(recvPacket.data, recvPacket.offset, recvPacket.length, StandardCharsets.UTF_8)
                            val parsed = parseDiscoveryReply(reply, recvPacket.address?.hostAddress)
                            if (parsed != null) {
                                return parsed
                            }
                        } catch (_: SocketTimeoutException) {
                            break
                        } catch (_: Exception) {
                            break
                        }
                    }
                }
            } catch (_: Exception) {
            } finally {
                try { socket?.close() } catch (_: Exception) {}
            }
            return null
        }

        fun saveLastTarget(context: Context?, target: ConnectionTarget) {
            if (context == null || target.host.isBlank()) return
            if (target.host == "127.0.0.1") return
            try {
                context.applicationContext
                    .getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
                    .edit()
                    .putString(KEY_LAST_HOST, target.host)
                    .putInt(KEY_LAST_PORT, target.port)
                    .putInt(KEY_LAST_AUDIO_PORT, target.audioControlPort)
                    .apply()
            } catch (_: Exception) {}
        }

        fun getSavedHost(context: Context?): String? {
            if (context == null) return null
            return try {
                context.applicationContext
                    .getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
                    .getString(KEY_LAST_HOST, null)
                    ?.trim()
                    ?.takeIf { it.isNotEmpty() }
            } catch (_: Exception) {
                null
            }
        }

        fun getSavedTarget(context: Context?): ConnectionTarget? {
            if (context == null) return null
            return try {
                val prefs = context.applicationContext.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
                val host = prefs.getString(KEY_LAST_HOST, null)?.trim()?.takeIf { it.isNotEmpty() } ?: return null
                val port = prefs.getInt(KEY_LAST_PORT, DEFAULT_PORT).takeIf { it in 1..65535 } ?: DEFAULT_PORT
                val audioPort = prefs.getInt(KEY_LAST_AUDIO_PORT, Protocol.DEFAULT_AUDIO_CONTROL_PORT)
                    .takeIf { it in 1..65535 } ?: Protocol.DEFAULT_AUDIO_CONTROL_PORT
                ConnectionTarget(host, port, ConnectionType.WIFI, audioPort)
            } catch (_: Exception) {
                null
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

        val localIp = getLocalDeviceIp() ?: getLocalWifiIpAddress(context)
        val savedTarget = getSavedTarget(context)

        // Step 1: Fast USB localhost check (returns ECONNREFUSED in <2ms if USB tunnel is absent)
        report("Checking USB connection (127.0.0.1:$DEFAULT_PORT)...")
        if (probePort("127.0.0.1", DEFAULT_PORT, USB_PROBE_TIMEOUT_MS)) {
            // Optionally grab active Windows preset metadata via quick 120ms UDP probe if Wi-Fi is also available
            val udpTargets = buildList {
                addAll(getBroadcastAddresses(localIp))
                savedTarget?.host?.let { add(it) }
            }.distinct()
            val udpInfo = probeUdpTargets(udpTargets, DISCOVERY_PORT, timeoutMs = 120, attempts = 1)
            val usbTarget = getUsbLocalhostTarget(remoteConfig = udpInfo?.remoteConfig).copy(
                hostName = udpInfo?.hostName ?: "USB"
            )
            report("Found Windows PC via USB!")
            return@withContext usbTarget
        }

        // Step 2: Instant UDP Broadcast Discovery (port 8887) + saved PC IP unicast
        report("Broadcasting discovery probe (UDP $DISCOVERY_PORT)...")
        val udpTargets = buildList {
            addAll(getBroadcastAddresses(localIp))
            savedTarget?.host?.let { add(it) }
        }.distinct()

        val udpMatch = probeUdpTargets(
            targets = udpTargets,
            discoveryPort = DISCOVERY_PORT,
            timeoutMs = UDP_ATTEMPT_TIMEOUT_MS,
            attempts = UDP_ATTEMPTS
        )
        if (udpMatch != null) {
            saveLastTarget(context, udpMatch)
            val label = udpMatch.hostName ?: udpMatch.host
            report("Found $label (${udpMatch.host}) via Wi-Fi!")
            return@withContext udpMatch
        }

        // Step 3: Fallback to saved PC IP TCP probe (if UDP broadcast is blocked by router AP isolation)
        if (savedTarget != null) {
            report("Checking last PC IP (${savedTarget.host})...")
            if (probePort(savedTarget.host, savedTarget.port, SAVED_TCP_PROBE_TIMEOUT_MS)) {
                report("Connected to saved PC: ${savedTarget.host}")
                return@withContext savedTarget
            }
        }

        report("Windows PC not found. Enter PC IP or ensure Suryacast is running.")
        return@withContext null
    }

    suspend fun connectToManualHost(
        context: Context?,
        hostInput: String,
        port: Int = DEFAULT_PORT,
        audioPort: Int = Protocol.DEFAULT_AUDIO_CONTROL_PORT
    ): ConnectionTarget? = withContext(Dispatchers.IO) {
        val cleanHost = hostInput.trim()
        if (cleanHost.isEmpty()) return@withContext null

        // Try UDP probe first to pull Windows preset & exact ports
        val udpMatch = probeUdpTargets(listOf(cleanHost), DISCOVERY_PORT, timeoutMs = 250, attempts = 2)
        if (udpMatch != null) {
            saveLastTarget(context, udpMatch)
            return@withContext udpMatch
        }

        // Fallback to direct TCP port check
        if (probePort(cleanHost, port, 800)) {
            val type = if (cleanHost == "127.0.0.1" || cleanHost.equals("localhost", ignoreCase = true)) {
                ConnectionType.USB
            } else {
                ConnectionType.WIFI
            }
            val target = ConnectionTarget(
                host = cleanHost,
                port = port,
                type = type,
                audioControlPort = audioPort
            )
            saveLastTarget(context, target)
            return@withContext target
        }

        return@withContext null
    }

    private fun getLocalWifiIpAddress(context: Context?): String? {
        if (context == null) return null
        return try {
            val wifiManager = context.applicationContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager
            @Suppress("DEPRECATION")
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
        } catch (_: Exception) {
            null
        }
    }
}
