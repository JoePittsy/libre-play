using System;
using System.Runtime.InteropServices;
using System.Threading;
using AirPlay.Models;
using SharpGen.Runtime;
using Vortice.MediaFoundation;

namespace LibrePlay.App.Video
{
    /// <summary>
    /// Plays a media URL (AirPlay-video "AirPlay just this video") with Media Foundation's
    /// SourceReader, decoding to BGRA frames that are presented through the same renderer the
    /// mirroring path uses. Supports play/pause (rate), seek (scrub) and reports playback status.
    ///
    /// Works for non-DRM HTTP media (Reddit, Safari, podcasts, YouTube-in-browser). FairPlay-DRM
    /// HLS (Netflix, Disney+, Apple TV) cannot be played — no keys — and fails gracefully.
    /// </summary>
    public sealed class AirPlayVideoPlayer : IDisposable
    {
        private static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
        private static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        private static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
        private static readonly Guid MFVideoFormat_RGB32 = new("00000016-0000-0010-8000-00AA00389B71");
        private static readonly Guid MF_MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
        private static readonly Guid MF_MT_DEFAULT_STRIDE = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
        private static readonly Guid MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING = new("fb394f3d-ccf1-42ee-bbb3-f9b845d5681d");
        private static readonly Guid MF_PD_DURATION = new("6c990d33-bb8e-477a-8598-0d5d96fcd88a");

        private readonly Action<byte[], int, int> _onFrame;
        private IMFSourceReader _reader;
        private Thread _thread;
        private volatile bool _running;
        private double _rate = 1.0;
        private long _seekTo100ns = -1;
        private int _width, _height, _stride;
        private long _durationTicks;   // 100ns
        private long _position100ns;
        private volatile bool _ready;
        private volatile bool _stalled;
        private readonly object _sync = new object();

        public string Url { get; private set; }

        public AirPlayVideoPlayer(Action<byte[], int, int> onFrame) => _onFrame = onFrame;

        public void Start(string url, double startPositionSeconds)
        {
            Stop();
            Url = url;
            _running = true;
            _rate = 1.0;
            _seekTo100ns = (long)(startPositionSeconds * 1e7);
            _thread = new Thread(() => Run(url)) { IsBackground = true, Name = "AirPlayVideoPlayer" };
            _thread.Start();
            Log.Info($"AirPlay-video player starting: {url} @ {startPositionSeconds:F1}s");
        }

        public void SetRate(double rate) { _rate = rate; Log.Info($"AirPlay-video rate={rate}"); }

        public void Scrub(double positionSeconds)
        {
            lock (_sync) _seekTo100ns = (long)(positionSeconds * 1e7);
            Log.Info($"AirPlay-video scrub to {positionSeconds:F1}s");
        }

        public PlaybackInfo GetInfo() => new PlaybackInfo
        {
            ReadyToPlay = _ready,
            DurationSeconds = _durationTicks / 1e7,
            PositionSeconds = _position100ns / 1e7,
            Rate = _rate,
            Stalled = _stalled,
        };

        public void Stop()
        {
            _running = false;
            var t = _thread;
            _thread = null;
            if (t != null && t.IsAlive && t.ManagedThreadId != Thread.CurrentThread.ManagedThreadId)
                t.Join(1500);
            lock (_sync)
            {
                try { _reader?.Dispose(); } catch { }
                _reader = null;
            }
            _ready = false;
        }

        private void Run(string url)
        {
            try
            {
                MediaFactory.MFStartup(true);

                using var attrs = MediaFactory.MFCreateAttributes(1);
                attrs.Set(MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING, 1u);
                _reader = MediaFactory.MFCreateSourceReaderFromURL(url, attrs);

                _reader.SetStreamSelection(SourceReaderIndex.AllStreams, false);
                _reader.SetStreamSelection(SourceReaderIndex.FirstVideoStream, true);

                using (var outType = MediaFactory.MFCreateMediaType())
                {
                    outType.Set(MF_MT_MAJOR_TYPE, MFMediaType_Video);
                    outType.Set(MF_MT_SUBTYPE, MFVideoFormat_RGB32);
                    _reader.SetCurrentMediaType(SourceReaderIndex.FirstVideoStream, outType);
                }

                using (var cur = _reader.GetCurrentMediaType(SourceReaderIndex.FirstVideoStream))
                {
                    ulong size = cur.GetUInt64(MF_MT_FRAME_SIZE);
                    _width = (int)(size >> 32);
                    _height = (int)(size & 0xFFFFFFFF);
                    _stride = _width * 4;
                    try { _stride = (int)cur.GetUInt32(MF_MT_DEFAULT_STRIDE); } catch { }
                }

                // Duration is best-effort (used only for the iOS scrubber). Reading the
                // presentation attribute Variant is awkward across Vortice versions, so we skip it
                // and report 0 (unknown); playback + position/seek still work.
                _durationTicks = 0;

                Log.Info($"AirPlay-video opened: {_width}x{_height} stride={_stride} duration={_durationTicks / 1e7:F1}s");
                _ready = true;

                long firstTs = -1;
                var wall = System.Diagnostics.Stopwatch.StartNew();

                while (_running)
                {
                    // Pause: hold here without reading.
                    if (_rate <= 0.001) { Thread.Sleep(30); continue; }

                    long seek;
                    lock (_sync) { seek = _seekTo100ns; _seekTo100ns = -1; }
                    if (seek >= 0)
                    {
                        try { _reader.SetCurrentPosition(seek); } catch { }
                        try { _reader.Flush(SourceReaderIndex.FirstVideoStream); } catch { }
                        firstTs = -1; wall.Restart();
                    }

                    IMFSample sample;
                    SourceReaderFlag flags;
                    int actualIndex; long ts;
                    try
                    {
                        sample = _reader.ReadSample(SourceReaderIndex.FirstVideoStream, SourceReaderControlFlag.None,
                            out actualIndex, out flags, out ts);
                    }
                    catch (Exception ex) { Log.Err("AirPlay-video ReadSample failed", ex); break; }

                    if ((flags & SourceReaderFlag.EndOfStream) != 0) { Log.Info("AirPlay-video end of stream"); break; }
                    if (sample == null) { _stalled = true; Thread.Sleep(5); continue; }
                    _stalled = false;

                    _position100ns = ts;
                    if (firstTs < 0) { firstTs = ts; wall.Restart(); }

                    // Pace to the sample's presentation time (scaled by rate) for real-time playback.
                    double targetMs = (ts - firstTs) / 10000.0 / Math.Max(0.1, _rate);
                    double aheadMs = targetMs - wall.Elapsed.TotalMilliseconds;
                    if (aheadMs > 1 && aheadMs < 2000) Thread.Sleep((int)aheadMs);

                    PresentSample(sample);
                    sample.Dispose();
                }
            }
            catch (Exception ex)
            {
                Log.Err("AirPlay-video player error (likely DRM/unsupported URL): " + ex.Message);
            }
            finally
            {
                _ready = false;
                lock (_sync) { try { _reader?.Dispose(); } catch { } _reader = null; }
            }
        }

        private unsafe void PresentSample(IMFSample sample)
        {
            using var buf = sample.ConvertToContiguousBuffer();
            buf.Lock(out IntPtr data, out _, out int len);
            try
            {
                int w = _width, h = _height;
                int absStride = Math.Abs(_stride);
                var bgra = new byte[w * h * 4];
                bool bottomUp = _stride < 0;
                byte* src = (byte*)data;
                fixed (byte* dst = bgra)
                {
                    for (int y = 0; y < h; y++)
                    {
                        int srcRow = bottomUp ? (h - 1 - y) : y;
                        long srcOff = (long)srcRow * absStride;
                        if (srcOff + w * 4 > len) continue;
                        Buffer.MemoryCopy(src + srcOff, dst + (long)y * w * 4, w * 4, w * 4);
                    }
                }
                _onFrame(bgra, w, h);
            }
            finally { buf.Unlock(); }
        }

        public void Dispose() => Stop();
    }
}
