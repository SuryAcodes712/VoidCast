namespace Suryacast.Core.Protocol
{
    /// <summary>
    /// Maps UI quality preset indices and transport type (Wi-Fi vs USB) to balanced video configurations.
    /// </summary>
    public static class PresetCatalog
    {
        private readonly record struct PresetSpec(
            int Width,
            int Height,
            int Fps,
            byte Codec,
            int WifiBitrateKbps,
            int UsbBitrateKbps);

        private static readonly PresetSpec[] Presets =
        {
            // 0: 1080p60 (Default, low-end PC safe)
            new(1920, 1080, 60, ProtocolConstants.CODEC_H264, 16000, 24000),
            // 1: Native / 1440p60
            new(2560, 1440, 60, ProtocolConstants.CODEC_HEVC, 24000, 35000),
            // 2: 4K60
            new(3840, 2160, 60, ProtocolConstants.CODEC_HEVC, 35000, 48000),
            // 3: 4K120
            new(3840, 2160, 120, ProtocolConstants.CODEC_HEVC, 45000, 65000),
        };

        /// <summary>
        /// Returns the <see cref="ConfigInfo"/> for the specified preset index and transport mode.
        /// Out-of-range indices fall back to index 0 (1080p60 H.264).
        /// </summary>
        public static ConfigInfo GetPreset(int index, bool isUsbTransport)
        {
            PresetSpec spec = (uint)index < (uint)Presets.Length ? Presets[index] : Presets[0];
            int bitrateKbps = isUsbTransport ? spec.UsbBitrateKbps : spec.WifiBitrateKbps;

            return new ConfigInfo(
                width: spec.Width,
                height: spec.Height,
                dpi: 320,
                rotation: 0,
                codec: spec.Codec,
                fps: spec.Fps,
                bitrateKbps: bitrateKbps);
        }
    }
}
