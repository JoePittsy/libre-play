using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AirPlay.Models;
using LibrePlay.App.Diagnostics;

namespace LibrePlay.App.Video
{
    /// <summary>
    /// Video pipeline: Annex-B H.264 from the receiver → <see cref="MfH264Decoder"/> (direct
    /// Media Foundation, no frame server, no presentation clock) → BGRA → WriteableBitmap.
    ///
    /// History: the first implementation used the WinRT MediaStreamSource + MediaPlayer frame
    /// server, whose VideoFrameAvailable event reliably stopped firing after ~7-9s on a real
    /// device while the decoder kept consuming samples (presentation-clock stall; confirmed by
    /// counter logs). Driving the decoder MFT directly removes that failure mode entirely:
    /// every decoded frame is presented immediately.
    /// </summary>
    public sealed class VideoPipeline : IDisposable
    {
        private readonly Dispatcher _dispatcher;
        private readonly VideoStats _stats;

        private MfH264Decoder _decoder;
        private GpuNv12Converter _gpu;
        private long _framesShown;

        public string RendererDescription { get; private set; } = "initialising";

        // present-coalescing: the UI thread only ever holds the latest frame
        private volatile byte[] _presentBuf;
        private byte[][] _pingPong;
        private int _presentW, _presentH;
        private int _presentQueued;
        private long _uiWrites, _uiWriteErr;

        public WriteableBitmap Bitmap { get; private set; }
        public bool IsAvailable { get; private set; }
        public string InitError { get; private set; }

        public event Action<WriteableBitmap> BitmapCreated;

        public VideoPipeline(Dispatcher dispatcher, VideoStats stats)
        {
            _dispatcher = dispatcher;
            _stats = stats;
        }

        public bool TryInitialize()
        {
            if (IsAvailable) return true;
            bool ok = MfH264Decoder.Probe(out string error);
            IsAvailable = ok;
            InitError = error;
            if (!ok) Log.Err("MF H.264 decoder unavailable: " + error);
            return ok;
        }

        public void Start(int hintWidth, int hintHeight)
        {
            if (!IsAvailable || _decoder != null) return;
            try
            {
                // The GPU converter is expensive to build and thread-safe to reuse, so create it
                // once and keep it across decoder recreations.
                if (_gpu == null) _gpu = new GpuNv12Converter();

                _decoder = new MfH264Decoder(hintWidth, hintHeight);
                if (_gpu.Available)
                {
                    _decoder.Gpu = _gpu;
                    RendererDescription = "GPU (D3D11 video processor, full-range BT.709) + WriteableBitmap present";
                }
                else
                {
                    RendererDescription = "CPU NV12→BGRA (GPU unavailable: " + _gpu.InitError + ")";
                }
                _decoder.FrameDecoded += OnFrameDecoded;
                Log.Info($"video pipeline started (direct MF decoder, hint {hintWidth}x{hintHeight}); renderer: {RendererDescription}");
            }
            catch (Exception ex)
            {
                Log.Err("decoder start failed", ex);
                _decoder = null;
            }
        }

        /// <summary>
        /// On disconnect: dispose the decoder entirely. A fresh one is created on the next frame.
        /// Reusing a warm MF decoder across sessions and flushing it from another thread wedged it
        /// (IMFTransform isn't thread-safe); a fresh decoder per session is clean and reliable, and
        /// iOS always sends a new SPS+IDR on reconnect.
        /// </summary>
        public void Reset()
        {
            var d = _decoder;
            _decoder = null;
            if (d != null)
            {
                d.FrameDecoded -= OnFrameDecoded;
                try { d.Dispose(); } catch (Exception ex) { Log.Err("decoder dispose on reset failed", ex); }
                Log.Info("decoder disposed on disconnect; will recreate on next frame");
            }
            _stats.Reset();
        }

        public void Enqueue(H264Data data)
        {
            if (!IsAvailable || data.Data == null || data.Data.Length == 0) return;
            if (_decoder == null)
            {
                try { _dispatcher.Invoke(() => Start(data.Width, data.Height)); }
                catch (Exception ex) { Log.Err("lazy decoder start failed", ex); }
                if (_decoder == null) return;
            }
            _stats.OnFrameArrived(data.Width, data.Height, data.Data.Length);
            _decoder.Enqueue(data.Data);
        }

        private void OnFrameDecoded(byte[] bgra, int w, int h, double latencyMs)
        {
            _stats.OnFrameDecoded(latencyMs);
            long f = ++_framesShown;
            if (f <= 3 || f % 300 == 0) Log.Info($"frame presented #{f} {w}x{h} ({latencyMs:F1} ms)");

            // FairPlay black-screen heuristic: sparse luma sample on the BGRA buffer.
            if ((f & 15) == 0 || f <= 3)
            {
                long sum = 0; int n = 0;
                for (int y = 0; y < h; y += 64)
                {
                    int row = y * w * 4;
                    for (int x = 0; x < w; x += 64) { int i = row + x * 4; sum += bgra[i] + bgra[i + 1] + bgra[i + 2]; n++; }
                }
                double avg = n > 0 ? sum / (double)(n * 3) : 0;
                if (f <= 3 || f % 300 == 0) Log.Info($"decoded frame #{f} avg brightness={avg:F1} (0=black,255=white)");
                _stats.SetFairPlaySuspected(avg < 4.0 && f > 60);
            }

            PresentBgra(bgra, w, h, f);
        }

        /// <summary>Present an externally-produced BGRA frame (AirPlay-video player) through the
        /// same coalesced WriteableBitmap path the decoder uses.</summary>
        public void PresentExternalFrame(byte[] bgra, int w, int h)
        {
            if (bgra == null || w <= 0 || h <= 0 || bgra.Length < w * h * 4) return;
            _stats.OnFrameArrived(w, h, bgra.Length);
            _stats.OnFrameDecoded(0);
            PresentBgra(bgra, w, h, ++_framesShown);
        }

        private void PresentBgra(byte[] bgra, int w, int h, long f)
        {
            // Copy into one of two ping-pong present buffers (never the one the UI thread may
            // currently be reading), then coalesce presentation onto the UI thread.
            if (_pingPong == null || _pingPong[0].Length != bgra.Length)
                _pingPong = new[] { new byte[bgra.Length], new byte[bgra.Length] };
            var copy = _pingPong[(int)(f & 1)];
            Buffer.BlockCopy(bgra, 0, copy, 0, bgra.Length);
            _presentBuf = copy; _presentW = w; _presentH = h;

            if (System.Threading.Interlocked.Exchange(ref _presentQueued, 1) == 0)
            {
                _dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
                {
                    System.Threading.Interlocked.Exchange(ref _presentQueued, 0);
                    var b = _presentBuf; int pw = _presentW, ph = _presentH;
                    if (b == null) return;
                    if (Bitmap == null || Bitmap.PixelWidth != pw || Bitmap.PixelHeight != ph)
                    {
                        Bitmap = new WriteableBitmap(pw, ph, 96, 96, PixelFormats.Bgra32, null);
                        BitmapCreated?.Invoke(Bitmap);
                        Log.Info($"bitmap created {pw}x{ph} (UI thread)");
                    }
                    try
                    {
                        Bitmap.WritePixels(new Int32Rect(0, 0, pw, ph), b, pw * 4, 0);
                        long u = ++_uiWrites;
                        if (u <= 3 || u % 300 == 0) Log.Info($"WritePixels #{u} to bitmap {pw}x{ph} OK (UI thread)");
                    }
                    catch (Exception ex)
                    {
                        if (_uiWriteErr++ % 60 == 0) Log.Err("WritePixels failed", ex);
                    }
                }));
            }
        }

        public void Dispose()
        {
            _decoder?.Dispose();
            _decoder = null;
            _gpu?.Dispose();
            _gpu = null;
        }
    }
}
