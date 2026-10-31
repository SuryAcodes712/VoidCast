namespace Suryacast.Core.Protocol
{
    public static class ProtocolConstants
    {
        public const short MAGIC = 0x5343; // "SC" in ASCII

        // Stream Frame Types
        public const byte TYPE_VIDEO_H264    = 0x01; // H.264 NAL Unit
        public const byte TYPE_AUDIO_DATA    = 0x02; // PCM 48kHz 16-bit Stereo Audio Frame
        public const byte TYPE_CONFIG_INFO   = 0x03; // Resolution, DPI, Rotation, Codec & FPS Info
        public const byte TYPE_HEARTBEAT     = 0x04; // Keep-alive Ping/Pong
        public const byte TYPE_VIDEO_HEVC    = 0x05; // H.265 / HEVC NAL Unit (4K 120 FPS)

        // Control Frame Types (Bidirectional)
        public const byte TYPE_CONTROL_TOUCH  = 0x10; // Multi-touch digitizer report
        public const byte TYPE_CONTROL_KEY    = 0x11; // Navigation Key events (Back, Home, Recents, etc.)
        public const byte TYPE_CONFIG_REQUEST = 0x12; // Dynamic Reconfiguration from PC

        // Codec Constants
        public const byte CODEC_H264 = 0x01;
        public const byte CODEC_HEVC = 0x02;

        // Protocol Ports
        public const int DEFAULT_PORT = 8888;
        public const int USB_VIDEO_PORT = 7000;
        public const int USB_AUDIO_PORT = 7002;
        public const int USB_CONTROL_PORT = 7004;

        // Frame Header Size: Magic(2) + Type(1) + PayloadLength(4) + PtsTimestamp(8) = 15 bytes
        public const int HEADER_SIZE = 15;
    }
}
