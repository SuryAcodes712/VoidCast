package com.suryacast.companion

import org.junit.Assert.*
import org.junit.Test

class EncoderAndAudioHelpersTest {

    @Test
    fun testComputeAlignedDimensionsAllowsAbove1920For1440pAnd4K() {
        // 2712x1220 phone (landscape), 1440p preset (requestedMaxEdge = 2560)
        val (w1440, h1440) = VideoEncoder.computeAlignedDimensions(2712, 1220, 2560, isLandscape = true)
        assertEquals(2560, w1440)
        assertTrue(h1440 % 16 == 0)
        assertTrue(w1440 > 1920)

        // 3840x2160 phone (landscape), 4K preset (requestedMaxEdge = 3840)
        val (w4k, h4k) = VideoEncoder.computeAlignedDimensions(3840, 2160, 3840, isLandscape = true)
        assertEquals(3840, w4k)
        assertEquals(2160, h4k)

        // Portrait preserves minor x major with 16-px alignment
        val (wPort, hPort) = VideoEncoder.computeAlignedDimensions(1440, 3200, 3840, isLandscape = false)
        assertEquals(1440, wPort)
        assertEquals(3200, hPort)
        assertEquals(0, wPort % 16)
        assertEquals(0, hPort % 16)
    }

    @Test
    fun testWriteAdtsHeaderEncodesMpeg4AacLc48kHzStereoAndFrameLength() {
        val rawAacLen = 250
        val packet = ByteArray(AudioCaptureEngine.ADTS_HEADER_SIZE + rawAacLen)
        AudioCaptureEngine.writeAdtsHeader(packet, offset = 0, aacFrameLength = rawAacLen)

        // Syncword 0xFFF, ID=0 (MPEG-4), layer=0, protection_absent=1 -> 0xFF, 0xF1
        assertEquals(0xFF.toByte(), packet[0])
        assertEquals(0xF1.toByte(), packet[1])
        // Profile=AAC-LC (1 -> 01b), freqIdx=3 (48kHz -> 0011b), chanCfg=2 (010b) -> 0x4C
        assertEquals(0x4C.toByte(), packet[2])

        val decodedLen = ((packet[3].toInt() and 0x03) shl 11) or
            ((packet[4].toInt() and 0xFF) shl 3) or
            ((packet[5].toInt() and 0xE0) ushr 5)
        assertEquals(257, decodedLen)
        assertEquals(0xFC.toByte(), packet[6])
    }
}
