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

    @Test
    fun testMixPcm16InPlaceAddsAndSaturatesCleanly() {
        // Little-endian PCM16 samples: [1000, 30000, -30000] + [2000, 10000, -10000] = [3000, 32767, -32768]
        val target = byteArrayOf(
            0xE8.toByte(), 0x03, // 1000
            0x30, 0x75,          // 30000
            0xD0.toByte(), 0x8A.toByte() // -30000
        )
        val aux = byteArrayOf(
            0xD0.toByte(), 0x07, // 2000
            0x10, 0x27,          // 10000
            0xF0.toByte(), 0xD8.toByte() // -10000
        )

        AudioCaptureEngine.mixPcm16InPlace(target, aux, target.size)

        val s0 = ((target[0].toInt() and 0xFF) or (target[1].toInt() shl 8)).toShort().toInt()
        val s1 = ((target[2].toInt() and 0xFF) or (target[3].toInt() shl 8)).toShort().toInt()
        val s2 = ((target[4].toInt() and 0xFF) or (target[5].toInt() shl 8)).toShort().toInt()
        assertEquals(3000, s0)
        assertEquals(32767, s1)
        assertEquals(-32768, s2)
    }

    @Test
    fun testUpsample16kMonoTo48kStereoProducesExact6xBytes() {
        val src = byteArrayOf(0x34, 0x12, 0x78, 0x56) // 2 mono 16k samples
        val dst = ByteArray(24)

        val outBytes = AudioCaptureEngine.upsample16kMonoTo48kStereo(src, src.size, dst)

        assertEquals(24, outBytes)
        // First 3 stereo frames (12 bytes) duplicate sample 0 (0x34, 0x12) into L & R
        for (i in 0 until 12 step 2) {
            assertEquals(0x34.toByte(), dst[i])
            assertEquals(0x12.toByte(), dst[i + 1])
        }
        // Next 3 stereo frames (12 bytes) duplicate sample 1 (0x78, 0x56) into L & R
        for (i in 12 until 24 step 2) {
            assertEquals(0x78.toByte(), dst[i])
            assertEquals(0x56.toByte(), dst[i + 1])
        }
    }

    @Test
    fun testScrcpyPlaybackUsagesMatchExpected13UsagesIncludingVoiceComm() {
        val usages = AudioCaptureEngine.SCRCPY_PLAYBACK_USAGES
        assertEquals(13, usages.size)
        assertArrayEquals(
            intArrayOf(4, 11, 12, 13, 16, 14, 1, 5, 10, 6, 0, 2, 3),
            usages
        )
        assertArrayEquals(intArrayOf(2, 3), AudioCaptureEngine.VOICE_COMM_PLAYBACK_USAGES)
    }

    @Test
    fun testComputeIsLandscapeUsesPhysicalRotationAndDimensionsWithoutVirtualDisplayPoisoning() {
        // Portrait phone (rotation 0 or 180 with portrait display metrics)
        assertFalse(ScreenCaptureService.computeIsLandscape(android.view.Surface.ROTATION_0, 1220, 2712))
        assertFalse(ScreenCaptureService.computeIsLandscape(android.view.Surface.ROTATION_180, 1220, 2712))

        // Landscape via rotation 90 / 270 even if display metrics have not flipped yet
        assertTrue(ScreenCaptureService.computeIsLandscape(android.view.Surface.ROTATION_90, 1220, 2712))
        assertTrue(ScreenCaptureService.computeIsLandscape(android.view.Surface.ROTATION_270, 2712, 1220))

        // Landscape via natural width > height at rotation 0
        assertTrue(ScreenCaptureService.computeIsLandscape(android.view.Surface.ROTATION_0, 2712, 1220))
    }

    @Test
    fun testComputeMissingPermissionsRespectsSdkAndGrantedFlags() {
        assertArrayEquals(
            arrayOf(android.Manifest.permission.RECORD_AUDIO),
            MainActivity.computeMissingPermissions(32, hasRecordAudio = false, hasPostNotifications = false)
        )
        assertArrayEquals(
            arrayOf(android.Manifest.permission.RECORD_AUDIO, android.Manifest.permission.POST_NOTIFICATIONS),
            MainActivity.computeMissingPermissions(33, hasRecordAudio = false, hasPostNotifications = false)
        )
        assertArrayEquals(
            arrayOf(android.Manifest.permission.POST_NOTIFICATIONS),
            MainActivity.computeMissingPermissions(36, hasRecordAudio = true, hasPostNotifications = false)
        )
        assertEquals(
            0,
            MainActivity.computeMissingPermissions(36, hasRecordAudio = true, hasPostNotifications = true).size
        )
    }
}
