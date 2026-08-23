using System;

namespace AirPlay.Utils
{
    /// <summary>
    /// Thread-safe PCM ring buffer (interleaved float samples) with two buffering behaviours,
    /// selected via <see cref="LiveEdgeLimit"/>:
    ///
    ///  - LiveEdgeLimit &gt; 0 (real-time mirroring): at most that many samples are ever queued;
    ///    the OLDEST are dropped so playback hugs the live edge (video does the same via
    ///    present-latest). Loss-tolerant, latency-critical.
    ///  - LiveEdgeLimit &lt;= 0 (buffered media, AirPlay-video /play): nothing is ever trimmed;
    ///    depth rides out jitter and continuity is king. If the ring is physically full the
    ///    NEWEST samples wait (the reader is video-paced and cannot run far ahead).
    ///
    /// Extracted from the WPF AudioPlayer so the strategy contract is unit-testable without
    /// WinRT/AudioGraph (this class has no platform dependencies).
    /// </summary>
    public sealed class PcmRing
    {
        private readonly float[] _ring;
        private readonly object _lock = new object();
        private int _head, _tail, _count;

        public PcmRing(int capacitySamples)
        {
            if (capacitySamples <= 0) throw new ArgumentOutOfRangeException(nameof(capacitySamples));
            _ring = new float[capacitySamples];
        }

        /// <summary>Max samples to keep queued; oldest dropped beyond it. &lt;= 0 = never trim.</summary>
        public int LiveEdgeLimit { get; set; }

        public int Capacity => _ring.Length;

        public int Count { get { lock (_lock) return _count; } }

        /// <summary>Queue interleaved little-endian int16 PCM, converted to float.</summary>
        public void WritePcm16(byte[] pcm, int length)
        {
            if (pcm == null || length < 2) return;
            if (length > pcm.Length) length = pcm.Length;
            int limit = LiveEdgeLimit;
            bool liveEdge = limit > 0;
            lock (_lock)
            {
                for (int i = 0; i + 1 < length; i += 2)
                {
                    if (_count >= _ring.Length)
                    {
                        if (liveEdge) _head = (_head + 1) % _ring.Length; // full: overwrite oldest
                        else break;                                       // buffered: never lose queued audio
                    }
                    short s = (short)(pcm[i] | (pcm[i + 1] << 8));
                    _ring[_tail] = s / 32768f;
                    _tail = (_tail + 1) % _ring.Length;
                    if (_count < _ring.Length) _count++;
                }

                // Live edge: keep only the freshest samples so playback tracks real time.
                if (liveEdge && _count > limit)
                {
                    _head = (_head + (_count - limit)) % _ring.Length;
                    _count = limit;
                }
            }
        }

        /// <summary>Fill <paramref name="dest"/> with queued samples; the shortfall is zeroed
        /// (silence on underrun). Returns the number of real samples copied.</summary>
        public int Read(Span<float> dest)
        {
            lock (_lock)
            {
                int n = Math.Min(dest.Length, _count);
                for (int i = 0; i < n; i++)
                {
                    dest[i] = _ring[_head];
                    _head = (_head + 1) % _ring.Length;
                }
                _count -= n;
                for (int i = n; i < dest.Length; i++) dest[i] = 0f;
                return n;
            }
        }

        public void Reset()
        {
            lock (_lock) { _head = _tail = _count = 0; }
        }
    }
}
