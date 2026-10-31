package com.suryacast.companion

import org.junit.Assert.*
import org.junit.Test

class ServerDiscoveryTest {

    @Test
    fun testGenerateSubnetCandidatesPrioritizesCommonHosts() {
        val candidates = ServerDiscovery.generateCandidateIPs("192.168.1.45")

        assertTrue(candidates.isNotEmpty())
        // Common router / gateway and typical PC IPs should appear near the top
        val firstFew = candidates.take(10)
        assertTrue(firstFew.contains("192.168.1.1"))
        assertTrue(firstFew.contains("192.168.1.100") || firstFew.contains("192.168.1.2"))

        // The device's own IP should not be probed
        assertFalse(candidates.contains("192.168.1.45"))
    }

    @Test
    fun testUsbLocalhostCandidate() {
        val usbTarget = ServerDiscovery.getUsbLocalhostTarget()
        assertEquals("127.0.0.1", usbTarget.host)
        assertEquals(8888, usbTarget.port)
    }

    @Test
    fun testSubnetGenerationWithInvalidIpFallback() {
        val candidates = ServerDiscovery.generateCandidateIPs(null)
        assertTrue(candidates.isEmpty())
    }
}
