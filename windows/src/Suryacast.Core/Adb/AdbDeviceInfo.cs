namespace Suryacast.Core.Adb
{
    public class AdbDeviceInfo
    {
        public string Serial { get; set; } = string.Empty;
        public string State { get; set; } = string.Empty;

        public bool IsReady => string.Equals(State, "device", System.StringComparison.OrdinalIgnoreCase);

        public AdbDeviceInfo(string serial, string state)
        {
            Serial = serial;
            State = state;
        }

        public override string ToString() => $"{Serial} ({State})";
    }
}
