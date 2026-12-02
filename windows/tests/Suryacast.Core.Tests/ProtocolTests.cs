using System;
using System.IO;
using Suryacast.Core.Protocol;
using Xunit;

namespace Suryacast.Core.Tests
{
    public class ProtocolTests
    {
        [Fact]
        public void Header_Size_MustBeExactly15Bytes()
        {
            Assert.Equal(15, ProtocolConstants.HEADER_SIZE);
        }

        [Fact]
        public void SerializeAndDeserializeHeader_ShouldMatchAllFields()
        {
            var header = new FrameHeader
            {
                Magic = ProtocolConstants.MAGIC,
                Type = ProtocolConstants.TYPE_VIDEO_HEVC,
                PayloadLength = 1048576, // 1MB
                PtsTimestamp = 1234567890123L
            };

            byte[] buffer = new byte[ProtocolConstants.HEADER_SIZE];
            ProtocolSerializer.WriteHeader(buffer, header);

            using var ms = new MemoryStream(buffer);
            bool success = ProtocolSerializer.ReadHeader(ms, out var decoded);

            Assert.True(success);
            Assert.Equal(ProtocolConstants.MAGIC, decoded.Magic);
            Assert.Equal(ProtocolConstants.TYPE_VIDEO_HEVC, decoded.Type);
            Assert.Equal(1048576, decoded.PayloadLength);
            Assert.Equal(1234567890123L, decoded.PtsTimestamp);
        }

        [Fact]
        public void BigEndianByteLayout_MustMatchSpecification()
        {
            var header = new FrameHeader
            {
                Magic = ProtocolConstants.MAGIC, // 0x5343 ('S','C')
                Type = ProtocolConstants.TYPE_CONFIG_INFO, // 0x03
                PayloadLength = 0x00010203,
                PtsTimestamp = 0x0102030405060708L
            };

            byte[] buffer = new byte[ProtocolConstants.HEADER_SIZE];
            ProtocolSerializer.WriteHeader(buffer, header);

            // Byte 0-1: Magic 0x53, 0x43
            Assert.Equal(0x53, buffer[0]);
            Assert.Equal(0x43, buffer[1]);

            // Byte 2: Type 0x03
            Assert.Equal(0x03, buffer[2]);

            // Byte 3-6: PayloadLength (Big Endian)
            Assert.Equal(0x00, buffer[3]);
            Assert.Equal(0x01, buffer[4]);
            Assert.Equal(0x02, buffer[5]);
            Assert.Equal(0x03, buffer[6]);

            // Byte 7-14: PtsTimestamp (Big Endian)
            Assert.Equal(0x01, buffer[7]);
            Assert.Equal(0x02, buffer[8]);
            Assert.Equal(0x03, buffer[9]);
            Assert.Equal(0x04, buffer[10]);
            Assert.Equal(0x05, buffer[11]);
            Assert.Equal(0x06, buffer[12]);
            Assert.Equal(0x07, buffer[13]);
            Assert.Equal(0x08, buffer[14]);
        }

        [Fact]
        public void SlidingWindow_ShouldRecoverFromGarbagePrefix()
        {
            byte[] garbage = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x99 };
            var validHeader = new FrameHeader
            {
                Magic = ProtocolConstants.MAGIC,
                Type = ProtocolConstants.TYPE_HEARTBEAT,
                PayloadLength = 0,
                PtsTimestamp = 99999L
            };
            byte[] validBytes = new byte[ProtocolConstants.HEADER_SIZE];
            ProtocolSerializer.WriteHeader(validBytes, validHeader);

            using var ms = new MemoryStream();
            ms.Write(garbage, 0, garbage.Length);
            ms.Write(validBytes, 0, validBytes.Length);
            ms.Position = 0;

            bool success = ProtocolSerializer.ReadHeader(ms, out var recovered);

            Assert.True(success);
            Assert.Equal(ProtocolConstants.MAGIC, recovered.Magic);
            Assert.Equal(ProtocolConstants.TYPE_HEARTBEAT, recovered.Type);
            Assert.Equal(0, recovered.PayloadLength);
            Assert.Equal(99999L, recovered.PtsTimestamp);
        }

        [Fact]
        public void ConfigInfo_SerializeAndParse_4K120Fps()
        {
            var config = new ConfigInfo(
                width: 3840,
                height: 2160,
                dpi: 440,
                rotation: 0,
                codec: ProtocolConstants.CODEC_HEVC,
                fps: 120
            );

            byte[] payload = ProtocolSerializer.SerializeConfigInfo(config);
            bool success = ProtocolSerializer.ParseConfigInfo(payload, out var parsed);

            Assert.True(success);
            Assert.Equal(3840, parsed.Width);
            Assert.Equal(2160, parsed.Height);
            Assert.Equal(440, parsed.Dpi);
            Assert.Equal(0, parsed.Rotation);
            Assert.Equal(ProtocolConstants.CODEC_HEVC, parsed.Codec);
            Assert.Equal(120, parsed.Fps);
        }

        [Fact]
        public void TouchControl_SerializeAndParse()
        {
            var touch = new TouchEvent(
                action: 1, // ACTION_DOWN
                pointerId: 0,
                x: 0.5f,
                y: 0.75f,
                pressure: 1.0f
            );

            byte[] payload = ProtocolSerializer.SerializeTouchEvent(touch);
            bool success = ProtocolSerializer.ParseTouchEvent(payload, out var parsed);

            Assert.True(success);
            Assert.Equal(1, parsed.Action);
            Assert.Equal(0, parsed.PointerId);
            Assert.Equal(0.5f, parsed.X, precision: 3);
            Assert.Equal(0.75f, parsed.Y, precision: 3);
            Assert.Equal(1.0f, parsed.Pressure, precision: 3);
        }

        [Fact]
        public void ConfigInfo_SerializeAndParse_WithBitrateKbps()
        {
            var config = new ConfigInfo(
                width: 1920,
                height: 1080,
                dpi: 320,
                rotation: 1,
                codec: ProtocolConstants.CODEC_H264,
                fps: 60,
                bitrateKbps: 24000
            );

            byte[] payload = ProtocolSerializer.SerializeConfigInfo(config);
            Assert.Equal(25, payload.Length);

            bool success = ProtocolSerializer.ParseConfigInfo(payload, out var parsed);

            Assert.True(success);
            Assert.Equal(1920, parsed.Width);
            Assert.Equal(1080, parsed.Height);
            Assert.Equal(320, parsed.Dpi);
            Assert.Equal(1, parsed.Rotation);
            Assert.Equal(ProtocolConstants.CODEC_H264, parsed.Codec);
            Assert.Equal(60, parsed.Fps);
            Assert.Equal(24000, parsed.BitrateKbps);
        }

        [Fact]
        public void ConfigInfo_ParseLegacy21BytePayload_DefaultsBitrateToZero()
        {
            var legacy = new ConfigInfo(
                width: 2560,
                height: 1440,
                dpi: 420,
                rotation: 0,
                codec: ProtocolConstants.CODEC_HEVC,
                fps: 60
            );

            byte[] payload21 = ProtocolSerializer.SerializeConfigInfo(legacy);
            Assert.Equal(21, payload21.Length);

            bool success = ProtocolSerializer.ParseConfigInfo(payload21, out var parsed);

            Assert.True(success);
            Assert.Equal(2560, parsed.Width);
            Assert.Equal(1440, parsed.Height);
            Assert.Equal(420, parsed.Dpi);
            Assert.Equal(0, parsed.Rotation);
            Assert.Equal(ProtocolConstants.CODEC_HEVC, parsed.Codec);
            Assert.Equal(60, parsed.Fps);
            Assert.Equal(0, parsed.BitrateKbps);
        }

        [Fact]
        public void PresetCatalog_DefaultIndex0_Returns1080p60H264_16MbpsWifi_24MbpsUsb()
        {
            var p0Wifi = PresetCatalog.GetPreset(0, isUsbTransport: false);
            var p0Usb = PresetCatalog.GetPreset(0, isUsbTransport: true);
            Assert.Equal(1920, p0Wifi.Width);
            Assert.Equal(1080, p0Wifi.Height);
            Assert.Equal(60, p0Wifi.Fps);
            Assert.Equal(ProtocolConstants.CODEC_H264, p0Wifi.Codec);
            Assert.Equal(16000, p0Wifi.BitrateKbps);
            Assert.Equal(24000, p0Usb.BitrateKbps);

            var p1Wifi = PresetCatalog.GetPreset(1, isUsbTransport: false);
            var p1Usb = PresetCatalog.GetPreset(1, isUsbTransport: true);
            Assert.Equal(2560, p1Wifi.Width);
            Assert.Equal(1440, p1Wifi.Height);
            Assert.Equal(60, p1Wifi.Fps);
            Assert.Equal(ProtocolConstants.CODEC_HEVC, p1Wifi.Codec);
            Assert.Equal(24000, p1Wifi.BitrateKbps);
            Assert.Equal(35000, p1Usb.BitrateKbps);

            var p2Wifi = PresetCatalog.GetPreset(2, isUsbTransport: false);
            var p2Usb = PresetCatalog.GetPreset(2, isUsbTransport: true);
            Assert.Equal(3840, p2Wifi.Width);
            Assert.Equal(2160, p2Wifi.Height);
            Assert.Equal(60, p2Wifi.Fps);
            Assert.Equal(ProtocolConstants.CODEC_HEVC, p2Wifi.Codec);
            Assert.Equal(35000, p2Wifi.BitrateKbps);
            Assert.Equal(48000, p2Usb.BitrateKbps);

            var p3Wifi = PresetCatalog.GetPreset(3, isUsbTransport: false);
            var p3Usb = PresetCatalog.GetPreset(3, isUsbTransport: true);
            Assert.Equal(3840, p3Wifi.Width);
            Assert.Equal(2160, p3Wifi.Height);
            Assert.Equal(120, p3Wifi.Fps);
            Assert.Equal(ProtocolConstants.CODEC_HEVC, p3Wifi.Codec);
            Assert.Equal(45000, p3Wifi.BitrateKbps);
            Assert.Equal(65000, p3Usb.BitrateKbps);
        }

        [Fact]
        public void IsValidPayloadLength_RejectsNegativeAndOversized()
        {
            Assert.Equal(0x06, ProtocolConstants.TYPE_AUDIO_AAC);
            Assert.Equal(0x13, ProtocolConstants.TYPE_KEYFRAME_REQUEST);
            Assert.Equal(8886, ProtocolConstants.DEFAULT_AUDIO_CONTROL_PORT);
            Assert.Equal(8887, ProtocolConstants.DEFAULT_DISCOVERY_PORT);
            Assert.Equal(16 * 1024 * 1024, ProtocolConstants.MAX_FRAME_PAYLOAD_BYTES);

            Assert.True(ProtocolConstants.IsValidPayloadLength(0));
            Assert.True(ProtocolConstants.IsValidPayloadLength(1048576));
            Assert.True(ProtocolConstants.IsValidPayloadLength(ProtocolConstants.MAX_FRAME_PAYLOAD_BYTES));
            Assert.False(ProtocolConstants.IsValidPayloadLength(-1));
            Assert.False(ProtocolConstants.IsValidPayloadLength(16 * 1024 * 1024 + 1));
        }
    }
}
