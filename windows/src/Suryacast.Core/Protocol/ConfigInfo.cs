namespace Suryacast.Core.Protocol
{
    public class ConfigInfo
    {
        public int Width { get; set; }
        public int Height { get; set; }
        public int Dpi { get; set; }
        public int Rotation { get; set; }
        public byte Codec { get; set; }
        public int Fps { get; set; }
        public int BitrateKbps { get; set; }

        public ConfigInfo()
        {
            Width = 1920;
            Height = 1080;
            Dpi = 320;
            Rotation = 0;
            Codec = ProtocolConstants.CODEC_H264;
            Fps = 60;
            BitrateKbps = 0;
        }

        public ConfigInfo(int width, int height, int dpi, int rotation, byte codec, int fps, int bitrateKbps = 0)
        {
            Width = width;
            Height = height;
            Dpi = dpi;
            Rotation = rotation;
            Codec = codec;
            Fps = fps;
            BitrateKbps = bitrateKbps;
        }

        public override string ToString()
        {
            string codecName = Codec == ProtocolConstants.CODEC_HEVC ? "HEVC/H.265" : "H.264";
            return $"{Width}x{Height} @ {Fps}fps ({codecName}, DPI: {Dpi}, Rot: {Rotation}°)";
        }
    }
}
