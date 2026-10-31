namespace Suryacast.Core.Protocol
{
    public struct FrameHeader
    {
        public short Magic;
        public byte Type;
        public int PayloadLength;
        public long PtsTimestamp;

        public bool IsValid => Magic == ProtocolConstants.MAGIC;
    }
}
