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

        // ---- paced present ------------------------------------------------------------------
        // Decoded frames go into a tiny FIFO and are presented ONE PER WPF RENDER TICK
        // (CompositionTarget.Rendering ≈ monitor vsync). Presenting immediately on decode passed
        // Wi-Fi arrival burstiness straight to the screen: two frames 5ms apart then a 30ms gap
        // averages 60fps but reads as judder. A 1-3 frame queue absorbs the jitter; worst-case
        // added latency is ~3 frames (50ms), typically one.
        private byte[][] _pool;                                       // 4 rotating copy buffers
        // Ring < 0 = CPU frame in Buf; Ring >= 0 = GPU frame in the shared-texture ring slot.
        private readonly (byte[] Buf, int Ring, int W, int H)[] _queue = new (byte[], int, int, int)[4];
        private int _qCount, _qHead;                                  // guarded by _qLock
        private readonly object _qLock = new();
        private int _renderHooked;
        private TimeSpan _lastRenderTime = TimeSpan.MinValue;
        private long _pacedDrops;
        private long _uiWrites, _uiWriteErr;

        // Fully-GPU display (D3DImage over D3D9Ex shared surfaces); null → WriteableBitmap path.
        private const int PresentRing = 4;
        private D3D9SharedPresenter _presenter;
        private long _ringNext;
        private ImageSource _announcedSrc;
        private int _announcedW, _announcedH;

        // Swapchain present (preferred): set by the viewer's SwapChainHost, applied to the GPU
        // converter when it exists. Frames go straight to DXGI with vsync — no WPF composition.
        private IntPtr _scHwnd;
        private int _scPixW, _scPixH;
        private bool _scAttached;
        private int _scAnnouncedW, _scAnnouncedH;

        /// <summary>Fired (on the UI thread) with the video size when swapchain presenting starts
        /// or its source size changes — the viewer shows the HWND host and sizes to fit.</summary>
        public event Action<int, int> SwapChainPresentStarted;

        /// <summary>Manual viewer rotation. The swapchain path doesn't rotate (the Image path's
        /// LayoutTransform does), so a non-zero rotation routes frames to the D3DImage path.</summary>
        public volatile int RotationDegrees;

        public WriteableBitmap Bitmap { get; private set; }
        public bool IsAvailable { get; private set; }
        public string InitError { get; private set; }

        public event Action<ImageSource> BitmapCreated;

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

            // D3DImage is a DispatcherObject → construct on the UI thread. Optional: any failure
            // simply leaves the WriteableBitmap path in charge.
            if (ok && _presenter == null)
            {
                try
                {
                    var p = _dispatcher.Invoke(() => new D3D9SharedPresenter());
                    _presenter = p.Available ? p : null;
                }
                catch (Exception ex) { Log.Warn("D3DImage presenter init failed: " + ex.Message); }
            }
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

                // Passed into the ctor (not assigned after) so the decoder can share the
                // converter's D3D11 device — required for zero-copy DXVA→video-processor convert.
                _decoder = new MfH264Decoder(hintWidth, hintHeight, _gpu);
                _decoder.OnGpuFrame = HandleGpuFrame;
                if (_gpu.Available)
                {
                    RendererDescription = _presenter != null
                        ? "GPU (D3D11 video processor, full-range BT.709) + D3DImage present (zero-copy)"
                        : "GPU (D3D11 video processor, full-range BT.709) + WriteableBitmap present";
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
            // Drop the bitmap too: the host clears the viewer's Image.Source on disconnect, and
            // BitmapCreated (which re-attaches it) only fires for a NEW bitmap. A next session at
            // the SAME resolution would otherwise render into this orphaned bitmap forever —
            // frames decode, WritePixels succeeds, viewer stays black.
            Bitmap = null;
            _announcedSrc = null;
            _scAnnouncedW = _scAnnouncedH = 0;
            _framesShown = 0;
            _uiWrites = 0;
            lock (_qLock) { _qCount = 0; _qHead = 0; }
            UnhookRendering();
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

        /// <summary>The viewer's swapchain HWND is ready (UI thread, any time).</summary>
        public void SetSwapChainTarget(IntPtr hwnd, int pixelW, int pixelH)
        {
            _scHwnd = hwnd; _scPixW = pixelW; _scPixH = pixelH;
            _scAttached = false;   // (re)attach lazily on the next GPU frame
        }

        public void ResizeSwapChainTarget(int pixelW, int pixelH)
        {
            _scPixW = pixelW; _scPixH = pixelH;
            _gpu?.ResizeSwapChain(pixelW, pixelH);
        }

        /// <summary>Decode thread: fully-GPU present of a decoded NV12 texture. Prefers the DXGI
        /// swapchain (vsync present, no WPF); falls back to the D3DImage ring. Returns false to
        /// let the decoder fall back to the byte[] path.</summary>
        private bool HandleGpuFrame(Vortice.Direct3D11.ID3D11Texture2D tex, uint subresource,
            int codedW, int codedH, int visW, int visH, double decodeMs)
        {
            if (_gpu != null && _gpu.Available && _scHwnd != IntPtr.Zero && RotationDegrees % 360 == 0)
            {
                if (!_scAttached)
                    _scAttached = _gpu.AttachSwapChain(_scHwnd, _scPixW, _scPixH);
                if (_scAttached && _gpu.PresentDecodedTexture(tex, subresource, codedW, codedH, visW, visH))
                {
                    _stats.OnFrameDecoded(decodeMs);
                    long fsc = ++_framesShown;
                    if (fsc <= 3 || fsc % 300 == 0)
                        Log.Info($"frame presented #{fsc} {visW}x{visH} ({decodeMs:F1} ms, swapchain vsync)");
                    if (_scAnnouncedW != visW || _scAnnouncedH != visH)
                    {
                        _scAnnouncedW = visW; _scAnnouncedH = visH;
                        _announcedSrc = null;   // leaving any Image-based mode
                        _dispatcher.BeginInvoke(new Action(() => SwapChainPresentStarted?.Invoke(visW, visH)));
                    }
                    return true;
                }
                _scAttached = false;   // present failed; retry attach next frame or fall through
            }

            var p = _presenter;
            if (p == null || !p.Available || _gpu == null || !_gpu.Available) return false;
            var prevHandles = _gpu.SharedHandles;
            if (!_gpu.EnsureSharedTargets(visW, visH, PresentRing)) return false;
            if (!ReferenceEquals(prevHandles, _gpu.SharedHandles))
            {
                // Ring recreated (resolution/rotation change): queued slot indices now point at
                // brand-new textures with undefined contents — a garbage flash. Drop them.
                lock (_qLock) { _qCount = 0; _qHead = 0; }
            }
            if (!p.SetSharedTargets(_gpu.SharedHandles, visW, visH)) return false;

            int slot = (int)(_ringNext++ % PresentRing);
            if (!_gpu.ConvertDecodedTextureToRing(tex, subresource, codedW, codedH, visW, visH, slot)) return false;

            _stats.OnFrameDecoded(decodeMs);
            long f = ++_framesShown;
            if (f <= 3 || f % 300 == 0) Log.Info($"frame presented #{f} {visW}x{visH} ({decodeMs:F1} ms, D3DImage)");

            EnqueuePaced(null, slot, visW, visH);
            return true;
        }

        private void PresentBgra(byte[] bgra, int w, int h, long f)
        {
            // Copy into one of four rotating buffers. The pacing queue holds at most 3 entries
            // (frames f-1..f-3), so slot f&3 can never still be queued when rewritten.
            if (_pool == null || _pool[0].Length != bgra.Length)
                _pool = new[] { new byte[bgra.Length], new byte[bgra.Length], new byte[bgra.Length], new byte[bgra.Length] };
            var copy = _pool[(int)(f & 3)];
            Buffer.BlockCopy(bgra, 0, copy, 0, bgra.Length);
            EnqueuePaced(copy, -1, w, h);
        }

        private void EnqueuePaced(byte[] buf, int ring, int w, int h)
        {
            lock (_qLock)
            {
                if (_qCount == 3)   // full: drop the OLDEST so the queue hugs the live edge
                {
                    _qHead = (_qHead + 1) % _queue.Length;
                    _qCount--;
                    _pacedDrops++;
                }
                _queue[(_qHead + _qCount) % _queue.Length] = (buf, ring, w, h);
                _qCount++;
            }

            if (System.Threading.Interlocked.Exchange(ref _renderHooked, 1) == 0)
                _dispatcher.BeginInvoke(new Action(() => CompositionTarget.Rendering += OnRendering));
        }

        /// <summary>UI thread, once per WPF render pass (~monitor vsync): present ONE queued frame.</summary>
        private void OnRendering(object sender, EventArgs e)
        {
            // WPF can fire Rendering more than once per composition pass; present once per pass.
            if (e is RenderingEventArgs re)
            {
                if (re.RenderingTime == _lastRenderTime) return;
                _lastRenderTime = re.RenderingTime;
            }

            // Take the NEWEST queued frame each tick (drop older ones). WPF ticks can run slower
            // than 60 (measured ~49/s render passes); FIFO one-per-tick then makes frame AGE
            // oscillate 0-60ms as the queue fills and overflows — visible rubber-banding. Showing
            // the freshest frame every tick keeps age constant-minimal; skips are forward-only.
            byte[] buf; int ring, w, h;
            lock (_qLock)
            {
                if (_qCount == 0) return;
                while (_qCount > 1) { _qHead = (_qHead + 1) % _queue.Length; _qCount--; }
                (buf, ring, w, h) = _queue[_qHead];
            }

            if (ring >= 0)
            {
                // GPU path: flip the D3DImage to the shared surface — no pixels move on the CPU.
                var p = _presenter;
                if (p == null || !p.Available) return;
                if (!p.TryPresent(ring)) return;   // lock miss: frame stays queued for next tick
                lock (_qLock) { if (_qCount > 0) { _qHead = (_qHead + 1) % _queue.Length; _qCount--; } }
                long u = ++_uiWrites;
                if (u <= 3 || u % 300 == 0)
                    Log.Info($"D3DImage present #{u} {w}x{h} (paced; queueDrops={System.Threading.Interlocked.Read(ref _pacedDrops)} lockMisses={p.LockMisses})");
                if (!ReferenceEquals(_announcedSrc, p.Image) || _announcedW != w || _announcedH != h)
                {
                    _announcedSrc = p.Image; _announcedW = w; _announcedH = h;
                    _scAnnouncedW = _scAnnouncedH = 0;   // leaving swapchain mode
                    BitmapCreated?.Invoke(p.Image);
                    Log.Info($"presenting via D3DImage {w}x{h}");
                }
                return;
            }

            // CPU path consumes unconditionally (WritePixels can't fail transiently).
            lock (_qLock) { if (_qCount > 0) { _qHead = (_qHead + 1) % _queue.Length; _qCount--; } }

            if (Bitmap == null || Bitmap.PixelWidth != w || Bitmap.PixelHeight != h)
            {
                Bitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
                Log.Info($"bitmap created {w}x{h} (UI thread)");
            }
            try
            {
                Bitmap.WritePixels(new Int32Rect(0, 0, w, h), buf, w * 4, 0);
                long u = ++_uiWrites;
                if (u <= 3 || u % 300 == 0)
                    Log.Info($"WritePixels #{u} to bitmap {w}x{h} OK (paced; queueDrops={System.Threading.Interlocked.Read(ref _pacedDrops)})");
                if (!ReferenceEquals(_announcedSrc, Bitmap) || _announcedW != w || _announcedH != h)
                {
                    _announcedSrc = Bitmap; _announcedW = w; _announcedH = h;
                    _scAnnouncedW = _scAnnouncedH = 0;   // leaving swapchain mode
                    BitmapCreated?.Invoke(Bitmap);
                }
            }
            catch (Exception ex)
            {
                if (_uiWriteErr++ % 60 == 0) Log.Err("WritePixels failed", ex);
            }
        }

        /// <summary>Unhook the per-frame render callback (it forces WPF into continuous rendering,
        /// which would burn CPU/GPU while idle).</summary>
        private void UnhookRendering()
        {
            if (System.Threading.Interlocked.Exchange(ref _renderHooked, 0) == 1)
                _dispatcher.BeginInvoke(new Action(() => CompositionTarget.Rendering -= OnRendering));
        }

        public void Dispose()
        {
            UnhookRendering();
            _decoder?.Dispose();
            _decoder = null;
            _presenter?.Dispose();
            _presenter = null;
            _gpu?.Dispose();
            _gpu = null;
        }
    }
}
