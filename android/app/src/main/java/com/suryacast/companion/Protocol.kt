package com.suryacast.companion

import java.io.InputStream
import java.io.OutputStream

object Protocol {
    const val MAGIC: Short = 0x5343 // "SC" in ASCII

    // Stream Frame Types
    const val TYPE_VIDEO_H264: Byte = 0x01
    const val TYPE_AUDIO_DATA: Byte = 0x02
    const val TYPE_CONFIG_INFO: Byte = 0x03
    const val TYPE_HEARTBEAT: Byte = 0x04
    const val TYPE_VIDEO_HEVC: Byte = 0x05
    const val TYPE_AUDIO_AAC: Byte = 0x06

    // Control Frame Types
    const val TYPE_CONTROL_TOUCH: Byte = 0x10
    const val TYPE_CONTROL_KEY: Byte = 0x11
    const val TYPE_CONFIG_REQUEST: Byte = 0x12
    const val TYPE_KEYFRAME_REQUEST: Byte = 0x13
    const val TYPE_AUDIO_MODE: Byte = 0x14

    // Codec Constants
    const val CODEC_H264: Byte = 0x01
    const val CODEC_HEVC: Byte = 0x02

    const val DEFAULT_AUDIO_CONTROL_PORT = 8886
    const val DEFAULT_DISCOVERY_PORT = 8887
    const val DEFAULT_PORT = 8888
    const val HEADER_SIZE = 15
    const val MAX_FRAME_PAYLOAD_BYTES = 16 * 1024 * 1024

    fun isValidPayloadLength(length: Int): Boolean = length in 0..MAX_FRAME_PAYLOAD_BYTES

    data class Header(
        val magic: Short,
        val type: Byte,
        val payloadLength: Int,
        val ptsTimestamp: Long
    )

    data class Config(
        val width: Int,
        val height: Int,
        val dpi: Int,
        val rotation: Int,
        val codec: Byte,
        val fps: Int,
        val bitrateKbps: Int = 0
    )

    data class Touch(
        val action: Byte,
        val pointerId: Int,
        val x: Float,
        val y: Float,
        val pressure: Float
    )

    fun writeHeaderToBuffer(
        buffer: ByteArray,
        offset: Int = 0,
        type: Byte,
        payloadLength: Int,
        ptsTimestamp: Long
    ) {
        // Magic
        buffer[offset] = (MAGIC.toInt() shr 8).toByte()
        buffer[offset + 1] = MAGIC.toByte()

        // Type
        buffer[offset + 2] = type

        // PayloadLength (Big-Endian)
        buffer[offset + 3] = (payloadLength shr 24).toByte()
        buffer[offset + 4] = (payloadLength shr 16).toByte()
        buffer[offset + 5] = (payloadLength shr 8).toByte()
        buffer[offset + 6] = payloadLength.toByte()

        // PtsTimestamp (Big-Endian)
        buffer[offset + 7] = (ptsTimestamp shr 56).toByte()
        buffer[offset + 8] = (ptsTimestamp shr 48).toByte()
        buffer[offset + 9] = (ptsTimestamp shr 40).toByte()
        buffer[offset + 10] = (ptsTimestamp shr 32).toByte()
        buffer[offset + 11] = (ptsTimestamp shr 24).toByte()
        buffer[offset + 12] = (ptsTimestamp shr 16).toByte()
        buffer[offset + 13] = (ptsTimestamp shr 8).toByte()
        buffer[offset + 14] = ptsTimestamp.toByte()
    }

    fun writeHeader(os: OutputStream, type: Byte, payloadLength: Int, ptsTimestamp: Long) {
        val buffer = ByteArray(HEADER_SIZE)
        writeHeaderToBuffer(buffer, 0, type, payloadLength, ptsTimestamp)
        os.write(buffer)
    }

    fun readHeader(inputStream: InputStream): Header? {
        val buffer = ByteArray(HEADER_SIZE)
        var totalRead = 0
        while (totalRead < HEADER_SIZE) {
            val r = inputStream.read(buffer, totalRead, HEADER_SIZE - totalRead)
            if (r <= 0) return null
            totalRead += r
        }

        var magic = (((buffer[0].toInt() and 0xFF) shl 8) or (buffer[1].toInt() and 0xFF)).toShort()
        if (magic != MAGIC) {
            // Sliding window recovery
            var attempts = 0
            while (magic != MAGIC && attempts < 65536) {
                attempts++
                System.arraycopy(buffer, 1, buffer, 0, HEADER_SIZE - 1)
                val next = inputStream.read()
                if (next < 0) return null
                buffer[HEADER_SIZE - 1] = next.toByte()
                magic = (((buffer[0].toInt() and 0xFF) shl 8) or (buffer[1].toInt() and 0xFF)).toShort()
            }
            if (magic != MAGIC) return null
        }

        val type = buffer[2]
        val payloadLength = ((buffer[3].toInt() and 0xFF) shl 24) or
                ((buffer[4].toInt() and 0xFF) shl 16) or
                ((buffer[5].toInt() and 0xFF) shl 8) or
                (buffer[6].toInt() and 0xFF)

        val pts = ((buffer[7].toLong() and 0xFF) shl 56) or
                ((buffer[8].toLong() and 0xFF) shl 48) or
                ((buffer[9].toLong() and 0xFF) shl 40) or
                ((buffer[10].toLong() and 0xFF) shl 32) or
                ((buffer[11].toLong() and 0xFF) shl 24) or
                ((buffer[12].toLong() and 0xFF) shl 16) or
                ((buffer[13].toLong() and 0xFF) shl 8) or
                (buffer[14].toLong() and 0xFF)

        return Header(magic, type, payloadLength, pts)
    }

    fun serializeConfigInfo(
        width: Int,
        height: Int,
        dpi: Int,
        rotation: Int,
        codec: Byte,
        fps: Int,
        bitrateKbps: Int = 0
    ): ByteArray {
        val size = if (bitrateKbps > 0) 25 else 21
        val payload = ByteArray(size)
        writeInt32(payload, 0, width)
        writeInt32(payload, 4, height)
        writeInt32(payload, 8, dpi)
        writeInt32(payload, 12, rotation)
        payload[16] = codec
        writeInt32(payload, 17, fps)
        if (bitrateKbps > 0) {
            writeInt32(payload, 21, bitrateKbps)
        }
        return payload
    }

    fun parseConfigInfo(payload: ByteArray): Config? {
        if (payload.size < 8) return null
        val width = readInt32(payload, 0)
        val height = readInt32(payload, 4)
        val dpi = if (payload.size >= 12) readInt32(payload, 8) else 320
        val rotation = if (payload.size >= 16) readInt32(payload, 12) else 0
        val codec = if (payload.size >= 17) payload[16] else CODEC_H264
        val fps = if (payload.size >= 21) readInt32(payload, 17) else 60
        val bitrateKbps = if (payload.size >= 25) readInt32(payload, 21) else 0

        return Config(width, height, dpi, rotation, codec, fps, bitrateKbps)
    }

    fun parseTouchEvent(payload: ByteArray): Touch? {
        if (payload.size < 17) return null
        val action = payload[0]
        val pointerId = readInt32(payload, 1)
        val xBits = readInt32(payload, 5)
        val yBits = readInt32(payload, 9)
        val pBits = readInt32(payload, 13)

        return Touch(
            action = action,
            pointerId = pointerId,
            x = java.lang.Float.intBitsToFloat(xBits),
            y = java.lang.Float.intBitsToFloat(yBits),
            pressure = java.lang.Float.intBitsToFloat(pBits)
        )
    }

    private fun writeInt32(arr: ByteArray, offset: Int, v: Int) {
        arr[offset] = (v shr 24).toByte()
        arr[offset + 1] = (v shr 16).toByte()
        arr[offset + 2] = (v shr 8).toByte()
        arr[offset + 3] = v.toByte()
    }

    private fun readInt32(arr: ByteArray, offset: Int): Int {
        return ((arr[offset].toInt() and 0xFF) shl 24) or
                ((arr[offset + 1].toInt() and 0xFF) shl 16) or
                ((arr[offset + 2].toInt() and 0xFF) shl 8) or
                (arr[offset + 3].toInt() and 0xFF)
    }
}
