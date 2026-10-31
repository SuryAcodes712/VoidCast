using System;
using System.Diagnostics;
using Suryacast.Core.Protocol;

namespace Suryacast.Core.Metrics
{
    public class StreamMetrics
    {
        private long _totalFramesReceived;
        private long _totalBytesReceived;
        private long _videoFramesInWindow;
        private long _videoBytesInWindow;
        private long _windowStartTimeMs;
        private double _currentFps;
        private double _bitrateMbps;
        private double _currentLatencyMs;

        public long TotalFramesReceived => _totalFramesReceived;
        public long TotalBytesReceived => _totalBytesReceived;
        public double CurrentFps => _currentFps;
        public double BitrateMbps => _bitrateMbps;
        public double CurrentLatencyMs => _currentLatencyMs;

        public StreamMetrics()
        {
            Reset();
        }

        public void Reset()
        {
            _totalFramesReceived = 0;
            _totalBytesReceived = 0;
            _videoFramesInWindow = 0;
            _videoBytesInWindow = 0;
            _windowStartTimeMs = Stopwatch.GetTimestamp();
            _currentFps = 0.0;
            _bitrateMbps = 0.0;
            _currentLatencyMs = 0.0;
        }

        public void RecordFrame(byte frameType, int payloadSize, long ptsTimestampMs)
        {
            _totalFramesReceived++;
            _totalBytesReceived += payloadSize + ProtocolConstants.HEADER_SIZE;

            if (frameType == ProtocolConstants.TYPE_VIDEO_H264 || frameType == ProtocolConstants.TYPE_VIDEO_HEVC)
            {
                _videoFramesInWindow++;
                _videoBytesInWindow += payloadSize;

                if (ptsTimestampMs > 0)
                {
                    long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    long latency = now - ptsTimestampMs;
                    if (latency >= 0 && latency < 5000)
                    {
                        _currentLatencyMs = latency;
                    }
                }
            }

            ComputeSnapshotIfNeeded();
        }

        public void ComputeSnapshot()
        {
            long now = Stopwatch.GetTimestamp();
            double elapsedSeconds = (double)(now - _windowStartTimeMs) / Stopwatch.Frequency;
            if (elapsedSeconds <= 0.0001) elapsedSeconds = 0.001;

            _currentFps = _videoFramesInWindow / elapsedSeconds;
            _bitrateMbps = (_videoBytesInWindow * 8.0) / (elapsedSeconds * 1_000_000.0);

            _videoFramesInWindow = 0;
            _videoBytesInWindow = 0;
            _windowStartTimeMs = now;
        }

        private void ComputeSnapshotIfNeeded()
        {
            long now = Stopwatch.GetTimestamp();
            double elapsedSeconds = (double)(now - _windowStartTimeMs) / Stopwatch.Frequency;
            if (elapsedSeconds >= 1.0)
            {
                ComputeSnapshot();
            }
        }
    }
}
