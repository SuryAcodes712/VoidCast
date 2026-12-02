using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Suryacast.Core.Protocol
{
    public static class ProtocolSerializer
    {
        public static void WriteHeader(Span<byte> destination, FrameHeader header)
        {
            if (destination.Length < ProtocolConstants.HEADER_SIZE)
            {
                throw new ArgumentException("Destination span too small for FrameHeader", nameof(destination));
            }

            // Big-endian magic
            destination[0] = (byte)(header.Magic >> 8);
            destination[1] = (byte)header.Magic;

            // Type
            destination[2] = header.Type;

            // Big-endian PayloadLength (4 bytes)
            destination[3] = (byte)(header.PayloadLength >> 24);
            destination[4] = (byte)(header.PayloadLength >> 16);
            destination[5] = (byte)(header.PayloadLength >> 8);
            destination[6] = (byte)header.PayloadLength;

            // Big-endian PtsTimestamp (8 bytes)
            destination[7] = (byte)(header.PtsTimestamp >> 56);
            destination[8] = (byte)(header.PtsTimestamp >> 48);
            destination[9] = (byte)(header.PtsTimestamp >> 40);
            destination[10] = (byte)(header.PtsTimestamp >> 32);
            destination[11] = (byte)(header.PtsTimestamp >> 24);
            destination[12] = (byte)(header.PtsTimestamp >> 16);
            destination[13] = (byte)(header.PtsTimestamp >> 8);
            destination[14] = (byte)header.PtsTimestamp;
        }

        public static bool ReadHeader(Stream stream, out FrameHeader header)
        {
            header = new FrameHeader();
            byte[] buffer = new byte[ProtocolConstants.HEADER_SIZE];

            int totalRead = 0;
            while (totalRead < ProtocolConstants.HEADER_SIZE)
            {
                int read = stream.Read(buffer, totalRead, ProtocolConstants.HEADER_SIZE - totalRead);
                if (read <= 0) return false;
                totalRead += read;
            }

            short magic = (short)((buffer[0] << 8) | buffer[1]);
            if (magic != ProtocolConstants.MAGIC)
            {
                // Sliding window resynchronization
                int attempts = 0;
                while (magic != ProtocolConstants.MAGIC && attempts < 65536)
                {
                    attempts++;
                    Array.Copy(buffer, 1, buffer, 0, ProtocolConstants.HEADER_SIZE - 1);
                    int next = stream.ReadByte();
                    if (next < 0) return false;
                    buffer[ProtocolConstants.HEADER_SIZE - 1] = (byte)next;
                    magic = (short)((buffer[0] << 8) | buffer[1]);
                }

                if (magic != ProtocolConstants.MAGIC) return false;
            }

            header = DecodeHeader(buffer);
            return true;
        }

        public static async Task<FrameHeader?> ReadHeaderAsync(Stream stream, byte[] headerBuffer, CancellationToken cancellationToken)
        {
            int totalRead = 0;
            while (totalRead < ProtocolConstants.HEADER_SIZE)
            {
                int read = await stream.ReadAsync(
                    headerBuffer.AsMemory(totalRead, ProtocolConstants.HEADER_SIZE - totalRead),
                    cancellationToken).ConfigureAwait(false);
                if (read <= 0) return null;
                totalRead += read;
            }

            short magic = (short)((headerBuffer[0] << 8) | headerBuffer[1]);
            if (magic != ProtocolConstants.MAGIC)
            {
                byte[] singleByte = new byte[1];
                int attempts = 0;
                while (magic != ProtocolConstants.MAGIC && attempts < 65536)
                {
                    attempts++;
                    Array.Copy(headerBuffer, 1, headerBuffer, 0, ProtocolConstants.HEADER_SIZE - 1);
                    int nextRead = await stream.ReadAsync(singleByte.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
                    if (nextRead <= 0) return null;
                    headerBuffer[ProtocolConstants.HEADER_SIZE - 1] = singleByte[0];
                    magic = (short)((headerBuffer[0] << 8) | headerBuffer[1]);
                }

                if (magic != ProtocolConstants.MAGIC) return null;
            }

            return DecodeHeader(headerBuffer);
        }

        private static FrameHeader DecodeHeader(ReadOnlySpan<byte> buffer)
        {
            return new FrameHeader
            {
                Magic = (short)((buffer[0] << 8) | buffer[1]),
                Type = buffer[2],
                PayloadLength = (buffer[3] << 24) | (buffer[4] << 16) | (buffer[5] << 8) | buffer[6],
                PtsTimestamp = ((long)buffer[7] << 56) | ((long)buffer[8] << 48) | ((long)buffer[9] << 40) | ((long)buffer[10] << 32)
                             | ((long)buffer[11] << 24) | ((long)buffer[12] << 16) | ((long)buffer[13] << 8) | (long)buffer[14]
            };
        }

        public static byte[] SerializeConfigInfo(ConfigInfo config)
        {
            // 21 bytes legacy + optional 4 bytes BitrateKbps = 25 bytes when BitrateKbps > 0
            int size = config.BitrateKbps > 0 ? 25 : 21;
            byte[] payload = new byte[size];
            WriteInt32BigEndian(payload, 0, config.Width);
            WriteInt32BigEndian(payload, 4, config.Height);
            WriteInt32BigEndian(payload, 8, config.Dpi);
            WriteInt32BigEndian(payload, 12, config.Rotation);
            payload[16] = config.Codec;
            WriteInt32BigEndian(payload, 17, config.Fps);
            if (config.BitrateKbps > 0)
            {
                WriteInt32BigEndian(payload, 21, config.BitrateKbps);
            }
            return payload;
        }

        public static bool ParseConfigInfo(ReadOnlySpan<byte> payload, out ConfigInfo config)
        {
            config = new ConfigInfo();
            if (payload.Length < 8) return false;

            config.Width = ReadInt32BigEndian(payload, 0);
            config.Height = ReadInt32BigEndian(payload, 4);

            if (payload.Length >= 12)
                config.Dpi = ReadInt32BigEndian(payload, 8);
            if (payload.Length >= 16)
                config.Rotation = ReadInt32BigEndian(payload, 12);
            if (payload.Length >= 17)
                config.Codec = payload[16];
            if (payload.Length >= 21)
                config.Fps = ReadInt32BigEndian(payload, 17);
            if (payload.Length >= 25)
                config.BitrateKbps = ReadInt32BigEndian(payload, 21);

            return true;
        }

        public static byte[] SerializeTouchEvent(TouchEvent touch)
        {
            // Format: [Action(1)] [PointerId(4)] [X(4 float)] [Y(4 float)] [Pressure(4 float)] = 17 bytes
            byte[] buffer = new byte[17];
            buffer[0] = touch.Action;
            WriteInt32BigEndian(buffer, 1, touch.PointerId);

            int xBits = BitConverter.SingleToInt32Bits(touch.X);
            int yBits = BitConverter.SingleToInt32Bits(touch.Y);
            int pBits = BitConverter.SingleToInt32Bits(touch.Pressure);

            WriteInt32BigEndian(buffer, 5, xBits);
            WriteInt32BigEndian(buffer, 9, yBits);
            WriteInt32BigEndian(buffer, 13, pBits);

            return buffer;
        }

        public static bool ParseTouchEvent(ReadOnlySpan<byte> payload, out TouchEvent touch)
        {
            touch = default;
            if (payload.Length < 17) return false;

            touch.Action = payload[0];
            touch.PointerId = ReadInt32BigEndian(payload, 1);
            int xBits = ReadInt32BigEndian(payload, 5);
            int yBits = ReadInt32BigEndian(payload, 9);
            int pBits = ReadInt32BigEndian(payload, 13);

            touch.X = BitConverter.Int32BitsToSingle(xBits);
            touch.Y = BitConverter.Int32BitsToSingle(yBits);
            touch.Pressure = BitConverter.Int32BitsToSingle(pBits);

            return true;
        }

        private static void WriteInt32BigEndian(Span<byte> dest, int offset, int value)
        {
            dest[offset] = (byte)(value >> 24);
            dest[offset + 1] = (byte)(value >> 16);
            dest[offset + 2] = (byte)(value >> 8);
            dest[offset + 3] = (byte)value;
        }

        private static int ReadInt32BigEndian(ReadOnlySpan<byte> src, int offset)
        {
            return (src[offset] << 24) | (src[offset + 1] << 16) | (src[offset + 2] << 8) | src[offset + 3];
        }
    }
}
