using System;
using System.Threading;

namespace LibrePlay.App.Diagnostics
{
    /// <summary>Thread-safe live video statistics shown in the diagnostics panel.</summary>
    public sealed class VideoStats
    {
        private long _bytesSinceTick;
        private long _framesDecoded;
        private long _framesDropped;
        private int _width;
        private int _height;
        private double _lastDecodeLatencyMs;
        private double _bitrateMbps;
        private long _lastBitrateTicks;
        private volatile bool _fairPlayProtectedSuspected;
        private long _lastFrameTicks;

        public void OnFrameArrived(int width, int height, int byteCount)
        {
            Interlocked.Add(ref _bytesSinceTick, byteCount);
            if (width > 0) Volatile.Write(ref _width, width);
            if (height > 0) Volatile.Write(ref _height, height);
            Volatile.Write(ref _lastFrameTicks, Stopwatch64());
        }

        public void OnFrameDecoded(double latencyMs)
        {
            Interlocked.Increment(ref _framesDecoded);
            Interlocked.Increment(ref _framesSinceTick);
            Volatile.Write(ref _lastDecodeLatencyMs, latencyMs);
        }

        private long _framesSinceTick;
        private double _fps;

        public void OnFrameDropped() => Interlocked.Increment(ref _framesDropped);

        public void SetFairPlaySuspected(bool v) => _fairPlayProtectedSuspected = v;

        /// <summary>Call ~once per second to roll up bitrate.</summary>
        public void Tick()
        {
            long now = Stopwatch64();
            long last = Volatile.Read(ref _lastBitrateTicks);
            if (last == 0) { Volatile.Write(ref _lastBitrateTicks, now); return; }
            double seconds = (now - last) / (double)System.Diagnostics.Stopwatch.Frequency;
            if (seconds <= 0) return;
            long bytes = Interlocked.Exchange(ref _bytesSinceTick, 0);
            Volatile.Write(ref _bitrateMbps, bytes * 8.0 / 1_000_000.0 / seconds);
            long frames = Interlocked.Exchange(ref _framesSinceTick, 0);
            Volatile.Write(ref _fps, frames / seconds);
            Volatile.Write(ref _lastBitrateTicks, now);
        }

        public VideoStatsSnapshot Snapshot()
        {
            long idleMs = _lastFrameTicks == 0 ? -1
                : (long)((Stopwatch64() - _lastFrameTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
            return new VideoStatsSnapshot
            {
                Width = Volatile.Read(ref _width),
                Height = Volatile.Read(ref _height),
                FramesDecoded = Interlocked.Read(ref _framesDecoded),
                FramesDropped = Interlocked.Read(ref _framesDropped),
                DecodeLatencyMs = Volatile.Read(ref _lastDecodeLatencyMs),
                BitrateMbps = Volatile.Read(ref _bitrateMbps),
                Fps = Volatile.Read(ref _fps),
                FairPlayProtectedSuspected = _fairPlayProtectedSuspected,
                MsSinceLastFrame = idleMs,
            };
        }

        public void Reset()
        {
            Interlocked.Exchange(ref _framesDecoded, 0);
            Interlocked.Exchange(ref _framesDropped, 0);
            Interlocked.Exchange(ref _bytesSinceTick, 0);
            Interlocked.Exchange(ref _framesSinceTick, 0);
            Volatile.Write(ref _fps, 0);
            Volatile.Write(ref _width, 0);
            Volatile.Write(ref _height, 0);
            _fairPlayProtectedSuspected = false;
            Volatile.Write(ref _lastFrameTicks, 0);
        }

        private static long Stopwatch64() => System.Diagnostics.Stopwatch.GetTimestamp();
    }

    public sealed class VideoStatsSnapshot
    {
        public int Width { get; set; }
        public int Height { get; set; }
        public long FramesDecoded { get; set; }
        public long FramesDropped { get; set; }
        public double DecodeLatencyMs { get; set; }
        public double BitrateMbps { get; set; }
        public double Fps { get; set; }
        public bool FairPlayProtectedSuspected { get; set; }
        public long MsSinceLastFrame { get; set; }
    }
}
