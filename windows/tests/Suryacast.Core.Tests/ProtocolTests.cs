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
    }
}
