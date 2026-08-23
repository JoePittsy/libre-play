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
        private static readonly Guid MFMediaType_Audio = new("73647561-0000-0010-8000-00AA00389B71");
        private static readonly Guid MFVideoFormat_RGB32 = new("00000016-0000-0010-8000-00AA00389B71");
        private static readonly Guid MFAudioFormat_PCM = new("00000001-0000-0010-8000-00AA00389B71");
        private static readonly Guid MF_MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
        private static readonly Guid MF_MT_DEFAULT_STRIDE = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
        private static readonly Guid MF_MT_AUDIO_NUM_CHANNELS = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
        private static readonly Guid MF_MT_AUDIO_SAMPLES_PER_SECOND = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
        private static readonly Guid MF_MT_AUDIO_BLOCK_ALIGNMENT = new("322de230-9eeb-43bd-ab7a-ff412251541d");
        private static readonly Guid MF_MT_AUDIO_AVG_BYTES_PER_SECOND = new("1aab75c8-cfef-451c-ab95-ac034b8e1731");
        private static readonly Guid MF_MT_AUDIO_BITS_PER_SAMPLE = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
        private static readonly Guid MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING = new("fb394f3d-ccf1-42ee-bbb3-f9b845d5681d");
        private static readonly Guid MF_PD_DURATION = new("6c990d33-bb8e-477a-8598-0d5d96fcd88a");

        private const int AudioSampleRate = 44100, AudioChannels = 2;

        private readonly Action<byte[], int, int> _onFrame;
        private readonly Action<byte[], int> _onAudio;
        private int _videoStreamIndex = -1, _audioStreamIndex = -1;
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

        private readonly Action _onAudioReset;

        public AirPlayVideoPlayer(Action<byte[], int, int> onFrame, Action<byte[], int> onAudio = null,
            Action onAudioReset = null)
        {
            _onFrame = onFrame;
            _onAudio = onAudio;
            _onAudioReset = onAudioReset;
        }

        public void Start(string url, double startPositionSeconds)
        {
            Stop();
            Url = url;
            _running = true;
            _rate = 1.0;
            _videoStreamIndex = -1; _audioStreamIndex = -1;
            _seekTo100ns = (long)(startPositionSeconds * 1e7);
            _thread = new Thread(() => Run(url)) { IsBackground = true, Name = "AirPlayVideoPlayer" };
            _thread.Start();
            Log.Info($"AirPlay-video player starting: {url} @ {startPositionSeconds:F1}s");
            // HLS is MF SourceReader's weak spot — flag it up front so a failed/odd playback is
            // immediately attributable to the source format rather than our pipeline.
            if (url != null && url.IndexOf(".m3u8", StringComparison.OrdinalIgnoreCase) >= 0)
                Log.Warn("AirPlay-video URL is an HLS playlist (.m3u8): Media Foundation SourceReader " +
                         "support for HLS is unreliable — expect possible failure or stutter");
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

                // Detect the real stream indices (ReadSample(AnyStream) reports the actual 0-based
                // index, not the sentinel) and turn on the audio track. The mirroring path gets its
                // audio over RAOP; a direct-URL video (TikTok /play etc.) carries its audio INSIDE
                // the stream, so we must decode it here or there is simply no sound. All best-effort:
                // any failure leaves us video-only exactly as before — audio must never break video.
                DetectStreams();
                if (_onAudio != null && _audioStreamIndex >= 0)
                {
                    try
                    {
                        _reader.SetStreamSelection(SourceReaderIndex.FirstAudioStream, true);
                        using var aout = MediaFactory.MFCreateMediaType();
                        aout.Set(MF_MT_MAJOR_TYPE, MFMediaType_Audio);
                        aout.Set(MF_MT_SUBTYPE, MFAudioFormat_PCM);
                        aout.Set(MF_MT_AUDIO_SAMPLES_PER_SECOND, (uint)AudioSampleRate);
                        aout.Set(MF_MT_AUDIO_NUM_CHANNELS, (uint)AudioChannels);
                        aout.Set(MF_MT_AUDIO_BITS_PER_SAMPLE, 16u);
                        aout.Set(MF_MT_AUDIO_BLOCK_ALIGNMENT, (uint)(AudioChannels * 2));
                        aout.Set(MF_MT_AUDIO_AVG_BYTES_PER_SECOND, (uint)(AudioSampleRate * AudioChannels * 2));
                        // SourceReader inserts the decoder + resampler MFTs to hit this PCM target.
                        _reader.SetCurrentMediaType(SourceReaderIndex.FirstAudioStream, aout);
                        Log.Info($"AirPlay-video: audio track enabled (stream {_audioStreamIndex} -> PCM {AudioSampleRate}/{AudioChannels}/16)");
                    }
                    catch (Exception ex)
                    {
                        _audioStreamIndex = -1;
                        Log.Warn("AirPlay-video: could not enable audio track, playing video only: " + ex.Message);
                    }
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
                        try { _reader.Flush(SourceReaderIndex.AllStreams); } catch { }
                        // Buffered audio queued before the seek belongs to the old position —
                        // without this flush, seconds of stale audio play after every scrub.
                        try { _onAudioReset?.Invoke(); } catch { }
                        firstTs = -1; wall.Restart();
                    }

                    IMFSample sample;
                    SourceReaderFlag flags;
                    int actualIndex; long ts;
                    try
                    {
                        // Read whichever stream (video or audio) has the next sample by time, so a
                        // single loop keeps both in order. actualIndex says which stream it came from.
                        var readFrom = _audioStreamIndex >= 0 ? SourceReaderIndex.AnyStream : SourceReaderIndex.FirstVideoStream;
                        sample = _reader.ReadSample(readFrom, SourceReaderControlFlag.None,
                            out actualIndex, out flags, out ts);
                    }
                    catch (Exception ex) { Log.Err("AirPlay-video ReadSample failed", ex); break; }

                    if ((flags & SourceReaderFlag.EndOfStream) != 0) { Log.Info("AirPlay-video end of stream"); break; }
                    if (sample == null) { _stalled = true; Thread.Sleep(5); continue; }
                    _stalled = false;

                    // Audio sample: feed straight to the player's ring (the AudioGraph plays it on
                    // its own clock) and loop WITHOUT the video pace-sleep, so audio never stalls.
                    if (_audioStreamIndex >= 0 && actualIndex == _audioStreamIndex)
                    {
                        DeliverAudio(sample);
                        sample.Dispose();
                        continue;
                    }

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

        /// <summary>Find the real 0-based indices of the first video and first audio streams by
        /// walking the native media types. Best-effort; leaves indices at -1 on any failure.</summary>
        private void DetectStreams()
        {
            for (int i = 0; i < 64; i++)
            {
                IMFMediaType nt;
                try { nt = _reader.GetNativeMediaType(i, 0); }
                catch { break; } // MF_E_INVALIDSTREAMNUMBER: no more streams
                using (nt)
                {
                    Guid major;
                    try { major = nt.GetGUID(MF_MT_MAJOR_TYPE); } catch { continue; }
                    if (major == MFMediaType_Video && _videoStreamIndex < 0) _videoStreamIndex = i;
                    else if (major == MFMediaType_Audio && _audioStreamIndex < 0) _audioStreamIndex = i;
                }
            }
        }

        private void DeliverAudio(IMFSample sample)
        {
            if (_onAudio == null) return;
            try
            {
                using var buf = sample.ConvertToContiguousBuffer();
                buf.Lock(out IntPtr data, out _, out int len);
                try
                {
                    if (len > 0)
                    {
                        var pcm = new byte[len];              // ~few KB per sample (Gen0)
                        Marshal.Copy(data, pcm, 0, len);
                        _onAudio(pcm, len);                   // interleaved int16 stereo @ 44100
                    }
                }
                finally { buf.Unlock(); }
            }
            catch (Exception ex) { Log.Warn("AirPlay-video audio deliver failed: " + ex.Message); }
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
