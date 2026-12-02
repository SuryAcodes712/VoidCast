package com.suryacast.companion

import org.junit.Assert.*
import org.junit.Test
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.nio.charset.StandardCharsets

class ServerDiscoveryTest {

    @Test
    fun testGenerateSubnetCandidatesPrioritizesCommonHosts() {
        val candidates = ServerDiscovery.generateCandidateIPs("192.168.1.45")

        assertTrue(candidates.isNotEmpty())
        val firstFew = candidates.take(10)
        assertTrue(firstFew.contains("192.168.1.1"))
        assertTrue(firstFew.contains("192.168.1.100") || firstFew.contains("192.168.1.2"))
        assertFalse(candidates.contains("192.168.1.45"))
    }

    @Test
    fun testUsbLocalhostCandidate() {
        val usbTarget = ServerDiscovery.getUsbLocalhostTarget()
        assertEquals("127.0.0.1", usbTarget.host)
        assertEquals(8888, usbTarget.port)
        assertEquals(8886, usbTarget.audioControlPort)
        assertEquals(ServerDiscovery.ConnectionType.USB, usbTarget.type)
    }

    @Test
    fun testSubnetGenerationWithInvalidIpFallback() {
        val candidates = ServerDiscovery.generateCandidateIPs(null)
        assertTrue(candidates.isEmpty())
    }

    @Test
    fun testParseDiscoveryReplyExtractsPortsAndHevcPreset() {
        val reply = "SURYACAST_HOST=DEV-RIG;ip=192.168.1.42;videoPort=8888;audioPort=8886;width=3840;height=2160;fps=120;codec=HEVC;bitrateKbps=45000"
        val target = ServerDiscovery.parseDiscoveryReply(reply, senderIp = "192.168.1.99")

        assertNotNull(target)
        assertEquals("192.168.1.42", target!!.host)
        assertEquals(8888, target.port)
        assertEquals(8886, target.audioControlPort)
        assertEquals("DEV-RIG", target.hostName)
        assertEquals(ServerDiscovery.ConnectionType.WIFI, target.type)

        val cfg = target.remoteConfig
        assertNotNull(cfg)
        assertEquals(3840, cfg!!.width)
        assertEquals(2160, cfg.height)
        assertEquals(120, cfg.fps)
        assertEquals(Protocol.CODEC_HEVC, cfg.codec)
        assertEquals(45000, cfg.bitrateKbps)
    }

    @Test
    fun testParseDiscoveryReplyFallsBackToSenderIpWhenReplyIpIsLoopback() {
        val reply = "SURYACAST_HOST=LAPTOP;ip=127.0.0.1;videoPort=8888;audioPort=8886;width=1920;height=1080;fps=60;codec=H264;bitrateKbps=16000"
        val target = ServerDiscovery.parseDiscoveryReply(reply, senderIp = "192.168.50.12")

        assertNotNull(target)
        assertEquals("192.168.50.12", target!!.host)
        assertEquals(Protocol.CODEC_H264, target.remoteConfig!!.codec)
        assertEquals(16000, target.remoteConfig!!.bitrateKbps)
    }

    @Test
    fun testParseDiscoveryReplyRejectsNoise() {
        assertNull(ServerDiscovery.parseDiscoveryReply("HELLO_WORLD", "192.168.1.2"))
        assertNull(ServerDiscovery.parseDiscoveryReply("", null))
        assertNull(ServerDiscovery.parseDiscoveryReply("SURYACAST_HOST=PC;videoPort=8888", null))
    }

    @Test
    fun testParseConnectDeepLinkUri() {
        val target = ServerDiscovery.parseConnectUri("suryacast://connect?host=192.168.1.42&port=8888&audioPort=8886")
        assertNotNull(target)
        assertEquals("192.168.1.42", target!!.host)
        assertEquals(8888, target.port)
        assertEquals(8886, target.audioControlPort)
        assertEquals(ServerDiscovery.ConnectionType.WIFI, target.type)

        assertNull(ServerDiscovery.parseConnectUri("https://example.com/connect?host=1.2.3.4"))
        assertNull(ServerDiscovery.parseConnectUri("suryacast://connect?port=8888"))
    }

    @Test
    fun testComputeSubnetBroadcast() {
        assertEquals("192.168.1.255", ServerDiscovery.computeSubnetBroadcast("192.168.1.45"))
        assertEquals("10.0.0.255", ServerDiscovery.computeSubnetBroadcast("10.0.0.5"))
        assertNull(ServerDiscovery.computeSubnetBroadcast("invalid"))
        assertNull(ServerDiscovery.computeSubnetBroadcast(null))
    }

    @Test
    fun testProbeUdpTargetsRoundTripWithLocalResponder() {
        val serverSocket = DatagramSocket(0, InetAddress.getByName("127.0.0.1"))
        val port = serverSocket.localPort
        val responderThread = Thread {
            try {
                val buf = ByteArray(256)
                val pkt = DatagramPacket(buf, buf.size)
                serverSocket.receive(pkt)
                val msg = String(pkt.data, pkt.offset, pkt.length, StandardCharsets.UTF_8)
                if (msg == ServerDiscovery.DISCOVERY_PROBE) {
                    val reply = "SURYACAST_HOST=TESTPC;ip=192.168.1.77;videoPort=8888;audioPort=8886;width=2560;height=1440;fps=60;codec=HEVC;bitrateKbps=24000"
                        .toByteArray(StandardCharsets.UTF_8)
                    val resp = DatagramPacket(reply, reply.size, pkt.address, pkt.port)
                    serverSocket.send(resp)
                }
            } catch (_: Exception) {
            } finally {
                serverSocket.close()
            }
        }.apply { start() }

        try {
            val found = ServerDiscovery.probeUdpTargets(
                targets = listOf("127.0.0.1"),
                discoveryPort = port,
                timeoutMs = 500,
                attempts = 1
            )
            assertNotNull(found)
            assertEquals("192.168.1.77", found!!.host)
            assertEquals("TESTPC", found.hostName)
            assertEquals(2560, found.remoteConfig!!.width)
            assertEquals(24000, found.remoteConfig!!.bitrateKbps)
        } finally {
            responderThread.join(1000)
        }
    }

    @Test
    fun testBuildCandidateHostsKeepsPrimaryUsbBeforeSavedWifiIp() {
        val usbFirst = ScreenCaptureService.buildCandidateHosts("127.0.0.1", "192.168.1.42")
        assertEquals(listOf("127.0.0.1", "192.168.1.42"), usbFirst)

        val wifiFirst = ScreenCaptureService.buildCandidateHosts("192.168.1.99", "192.168.1.42")
        assertEquals(listOf("192.168.1.99", "192.168.1.42", "127.0.0.1"), wifiFirst)

        val deduped = ScreenCaptureService.buildCandidateHosts("192.168.1.42", "192.168.1.42")
        assertEquals(listOf("192.168.1.42", "127.0.0.1"), deduped)
    }
}
