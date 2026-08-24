using System;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace LibrePlay.App.Video
{
    /// <summary>
    /// GPU NV12→BGRA colour conversion using the D3D11 hardware video processor. Offloads the
    /// per-frame pixel math from the CPU and gets the colour space exactly right (full-range
    /// BT.709, which iOS mirroring uses) and crops the coded frame to its visible region on the
    /// GPU. Falls back to the CPU converter automatically if any step fails.
    ///
    /// Output goes into a caller-supplied BGRA buffer (read back from the GPU) so the existing,
    /// proven WriteableBitmap present path is reused — no swapchain/HwndHost airspace issues.
    /// </summary>
    public sealed class GpuNv12Converter : IDisposable
    {
        private const Format FormatNV12 = (Format)103;

        private ID3D11Device _device;
        private ID3D11DeviceContext _ctx;
        private ID3D11VideoDevice _vdevice;
        private ID3D11VideoContext _vcontext;

        private ID3D11VideoProcessorEnumerator _enum;
        private ID3D11VideoProcessor _proc;
        private ID3D11Texture2D _nv12Tex, _nv12Upload, _rgbTex, _stagingTex;
        private ID3D11VideoProcessorInputView _inView;
        private ID3D11VideoProcessorOutputView _outView;
        private int _codedW, _codedH, _visW, _visH;

        public bool Available { get; private set; }
        public string InitError { get; private set; }

        /// <summary>The converter's D3D11 device — shared with the DXVA decoder so decoded
        /// textures can be converted zero-copy (no GPU→CPU→GPU round trip).</summary>
        public ID3D11Device Device => _device;

        // Input views over decoder-pool textures, cached per (texture, slice): the pool cycles a
        // small fixed set, so views repeat every few frames. Flushed on resolution change and
        // capped so views over a dead decoder's pool can't accumulate.
        private readonly System.Collections.Generic.Dictionary<(IntPtr, uint), ID3D11VideoProcessorInputView> _viewCache = new();

        public GpuNv12Converter()
        {
            try
            {
                var levels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 };
                // Hybrid-GPU laptops: create the device on the adapter that OWNS THE DISPLAY.
                // Defaulting to "hardware" can land on the discrete GPU while DWM/WPF composes on
                // the integrated one — then every frame crosses GPUs via shared surfaces, which
                // capped WPF composition at ~49fps and jittered (measured on an RTX 4070 + Iris Xe
                // machine whose panel hangs off the Intel).
                IDXGIAdapter1 displayAdapter = null;
                try
                {
                    using var factory = Vortice.DXGI.DXGI.CreateDXGIFactory1<IDXGIFactory1>();
                    for (uint i = 0; factory.EnumAdapters1(i, out IDXGIAdapter1 a).Success; i++)
                    {
                        if (displayAdapter == null && a.EnumOutputs(0, out IDXGIOutput o).Success)
                        {
                            o.Dispose();
                            displayAdapter = a;
                            Log.Info($"GPU converter using display adapter: {a.Description1.Description}");
                        }
                        else a.Dispose();
                    }
                }
                catch (Exception ex) { Log.Warn("display-adapter enumeration failed, using default: " + ex.Message); }

                D3D11.D3D11CreateDevice(displayAdapter,
                    displayAdapter != null ? DriverType.Unknown : DriverType.Hardware,
                    DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                    levels, out _device, out _ctx).CheckError();
                displayAdapter?.Dispose();
                _vdevice = _device.QueryInterface<ID3D11VideoDevice>();
                _vcontext = _ctx.QueryInterface<ID3D11VideoContext>();
                using (var mt = _device.QueryInterface<ID3D11Multithread>()) mt.SetMultithreadProtected(true);
                Available = true;
            }
            catch (Exception ex)
            {
                InitError = ex.Message;
                Available = false;
                Log.Err("GPU converter unavailable, will use CPU: " + ex.Message);
            }
        }

        /// <summary>Convert one NV12 frame to BGRA into <paramref name="dst"/>. Returns false on failure.</summary>
        public unsafe bool Convert(IntPtr nv12, int len, int codedW, int codedH, int stride, int visW, int visH, byte[] dst)
        {
            if (!Available) return false;
            try
            {
                EnsureResources(codedW, codedH, visW, visH);

                // Upload CPU NV12 into the staging texture, then copy it to the GPU-resident input.
                var map = _ctx.Map(_nv12Upload, 0, MapMode.Write, Vortice.Direct3D11.MapFlags.None);
                try
                {
                    byte* d = (byte*)map.DataPointer;
                    int dp = (int)map.RowPitch;
                    byte* s = (byte*)nv12;
                    int copyW = Math.Min(stride, dp);
                    for (int y = 0; y < codedH; y++)              // Y plane
                        Buffer.MemoryCopy(s + (long)y * stride, d + (long)y * dp, dp, copyW);
                    byte* duv = d + (long)dp * codedH;             // UV plane follows Y in NV12 tex
                    byte* suv = s + (long)stride * codedH;
                    for (int y = 0; y < codedH / 2; y++)
                        Buffer.MemoryCopy(suv + (long)y * stride, duv + (long)y * dp, dp, copyW);
                }
                finally { _ctx.Unmap(_nv12Upload, 0); }
                _ctx.CopyResource(_nv12Tex, _nv12Upload);

                // GPU convert + crop to visible region.
                BltAndReadback(_inView, dst);
                return true;
            }
            catch (Exception ex)
            {
                Log.Err("GPU convert failed (falling back to CPU): " + ex.Message);
                Available = false; // stop trying; CPU path takes over
                return false;
            }
        }

        /// <summary>Zero-copy convert: run the video processor directly over a decoder-owned NV12
        /// texture (DXVA output), skipping the GPU→CPU readback + re-upload of the buffer path.
        /// Returns false on failure so the caller can fall back to <see cref="Convert"/>.</summary>
        public bool ConvertDecodedTexture(ID3D11Texture2D nv12Tex, uint subresource,
            int codedW, int codedH, int visW, int visH, byte[] dst)
        {
            if (!Available) return false;
            try
            {
                EnsureResources(codedW, codedH, visW, visH);

                var key = (nv12Tex.NativePointer, subresource);
                if (!_viewCache.TryGetValue(key, out var view))
                {
                    if (_viewCache.Count >= 32) FlushViewCache();  // stale pool (decoder recreated)
                    view = _vdevice.CreateVideoProcessorInputView(nv12Tex, _enum,
                        new VideoProcessorInputViewDescription
                        {
                            FourCC = 0,
                            ViewDimension = VideoProcessorInputViewDimension.Texture2D,
                            Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = subresource },
                        });
                    _viewCache[key] = view;
                }

                BltAndReadback(view, dst);
                return true;
            }
            catch (Exception ex)
            {
                // Do NOT poison Available: the buffer-upload path may still work.
                Log.Err("GPU zero-copy convert failed (will use buffer path): " + ex.Message);
                return false;
            }
        }

        private unsafe void BltAndReadback(ID3D11VideoProcessorInputView inView, byte[] dst)
        {
            var stream = new VideoProcessorStream
            {
                Enable = true,
                OutputIndex = 0,
                InputFrameOrField = 0,
                InputSurface = inView,
            };
            _vcontext.VideoProcessorBlt(_proc, _outView, 0, 1, new[] { stream });

            _ctx.CopyResource(_stagingTex, _rgbTex);
            var rmap = _ctx.Map(_stagingTex, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                byte* src = (byte*)rmap.DataPointer;
                int sp = (int)rmap.RowPitch;
                int rowBytes = _visW * 4;
                fixed (byte* dp2 = dst)
                    for (int y = 0; y < _visH; y++)
                        Buffer.MemoryCopy(src + (long)y * sp, dp2 + (long)y * rowBytes, rowBytes, Math.Min(sp, rowBytes));
            }
            finally { _ctx.Unmap(_stagingTex, 0); }
        }

        private void FlushViewCache()
        {
            foreach (var v in _viewCache.Values) v.Dispose();
            _viewCache.Clear();
        }

        // ---- shared render targets (D3DImage zero-copy display) ------------------------------
        // BGRA textures created Shared so a D3D9Ex device can open them and WPF can composite
        // them directly — no staging readback, no managed copies, no WriteableBitmap upload.
        private ID3D11Texture2D[] _sharedRgb;
        private ID3D11VideoProcessorOutputView[] _sharedOutViews;   // valid for the CURRENT _enum
        private int _sharedW, _sharedH;

        /// <summary>Shared handles for the current ring (open these on the D3D9 side).</summary>
        public IntPtr[] SharedHandles { get; private set; }

        /// <summary>Create (or keep) a ring of shared BGRA render targets at visW x visH.</summary>
        public bool EnsureSharedTargets(int visW, int visH, int count)
        {
            if (!Available) return false;
            if (_sharedRgb != null && _sharedW == visW && _sharedH == visH && _sharedRgb.Length == count)
                return true;
            try
            {
                DisposeSharedTargets();
                _sharedRgb = new ID3D11Texture2D[count];
                _sharedOutViews = new ID3D11VideoProcessorOutputView[count];
                SharedHandles = new IntPtr[count];
                for (int i = 0; i < count; i++)
                {
                    _sharedRgb[i] = _device.CreateTexture2D(new Texture2DDescription
                    {
                        Width = (uint)visW, Height = (uint)visH, MipLevels = 1, ArraySize = 1,
                        Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Default,
                        BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                        MiscFlags = ResourceOptionFlags.Shared,
                    });
                    using var dxgiRes = _sharedRgb[i].QueryInterface<Vortice.DXGI.IDXGIResource>();
                    SharedHandles[i] = dxgiRes.SharedHandle;
                }
                _sharedW = visW; _sharedH = visH;
                Log.Info($"GPU shared present ring created: {count} x BGRA {visW}x{visH}");
                return true;
            }
            catch (Exception ex)
            {
                Log.Err("shared render-target creation failed: " + ex.Message);
                DisposeSharedTargets();
                return false;
            }
        }

        /// <summary>Zero-copy convert of a decoder texture INTO shared ring slot
        /// <paramref name="ringIndex"/> (for D3DImage display). Flushes so D3D9 sees the result.</summary>
        public bool ConvertDecodedTextureToRing(ID3D11Texture2D nv12Tex, uint subresource,
            int codedW, int codedH, int visW, int visH, int ringIndex)
        {
            if (!Available || _sharedRgb == null || ringIndex < 0 || ringIndex >= _sharedRgb.Length ||
                _sharedW != visW || _sharedH != visH) return false;
            try
            {
                EnsureResources(codedW, codedH, visW, visH);

                var key = (nv12Tex.NativePointer, subresource);
                if (!_viewCache.TryGetValue(key, out var inView))
                {
                    if (_viewCache.Count >= 32) FlushViewCache();
                    inView = _vdevice.CreateVideoProcessorInputView(nv12Tex, _enum,
                        new VideoProcessorInputViewDescription
                        {
                            FourCC = 0,
                            ViewDimension = VideoProcessorInputViewDimension.Texture2D,
                            Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = subresource },
                        });
                    _viewCache[key] = inView;
                }

                // Output views bind to the CURRENT enumerator; EnsureResources may have replaced
                // it (DisposeResources nulls _sharedOutViews entries), so create lazily.
                var outView = _sharedOutViews[ringIndex];
                if (outView == null)
                {
                    outView = _vdevice.CreateVideoProcessorOutputView(_sharedRgb[ringIndex], _enum,
                        new VideoProcessorOutputViewDescription { ViewDimension = VideoProcessorOutputViewDimension.Texture2D });
                    _sharedOutViews[ringIndex] = outView;
                }

                var stream = new VideoProcessorStream
                {
                    Enable = true,
                    OutputIndex = 0,
                    InputFrameOrField = 0,
                    InputSurface = inView,
                };
                _vcontext.VideoProcessorBlt(_proc, outView, 0, 1, new[] { stream });
                // Make the Blt visible to the D3D9 device before WPF composites the surface.
                _ctx.Flush();
                return true;
            }
            catch (Exception ex)
            {
                Log.Err("GPU ring convert failed: " + ex.Message);
                return false;
            }
        }

        private void DisposeSharedTargets()
        {
            if (_sharedOutViews != null) foreach (var v in _sharedOutViews) v?.Dispose();
            if (_sharedRgb != null) foreach (var t in _sharedRgb) t?.Dispose();
            _sharedOutViews = null; _sharedRgb = null; SharedHandles = null;
            _sharedW = _sharedH = 0;
        }

        // ---- DXGI swapchain present (bypasses WPF composition entirely) ----------------------
        // WPF's render thread measured 35-49 passes/sec on a 4K panel — it cannot present 60fps.
        // Here the video processor renders straight into a flip-model swapchain on the viewer's
        // child HWND and Present(1) paces to vsync. The decode thread blocks ≤1 vblank per frame,
        // which IS the frame pacing (decode+convert ~5ms against a 16.7ms budget).
        private IDXGISwapChain1 _swapChain;
        private ID3D11Texture2D _scBackBuffer;
        private ID3D11VideoProcessorOutputView _scOutView;
        private int _scW, _scH;
        private volatile int _scPendingW, _scPendingH;
        private readonly object _scLock = new();
        private long _scErrors;

        /// <summary>Create the swapchain on the viewer's child HWND. Any thread.</summary>
        public bool AttachSwapChain(IntPtr hwnd, int w, int h)
        {
            if (!Available || hwnd == IntPtr.Zero) return false;
            lock (_scLock)
            {
                try
                {
                    DisposeSwapChainLocked();
                    using var dxgiDev = _device.QueryInterface<IDXGIDevice>();
                    using var adapter = dxgiDev.GetAdapter();
                    using var factory = adapter.GetParent<IDXGIFactory2>();
                    var desc = new SwapChainDescription1
                    {
                        Width = (uint)Math.Max(1, w), Height = (uint)Math.Max(1, h),
                        Format = Format.B8G8R8A8_UNorm,
                        SampleDescription = new SampleDescription(1, 0),
                        BufferUsage = Usage.RenderTargetOutput,
                        BufferCount = 2,
                        SwapEffect = SwapEffect.FlipDiscard,
                        Scaling = Scaling.Stretch,
                        AlphaMode = AlphaMode.Ignore,
                    };
                    _swapChain = factory.CreateSwapChainForHwnd(_device, hwnd, desc, null, null);
                    _scW = w; _scH = h; _scPendingW = w; _scPendingH = h;
                    _scErrors = 0;
                    Log.Info($"DXGI swapchain attached to viewer HWND ({w}x{h}, flip-discard, vsync)");
                    return true;
                }
                catch (Exception ex)
                {
                    Log.Err("swapchain attach failed (D3DImage path stays in charge): " + ex.Message);
                    DisposeSwapChainLocked();
                    return false;
                }
            }
        }

        /// <summary>Request a buffer resize; applied lazily on the next present.</summary>
        public void ResizeSwapChain(int w, int h) { _scPendingW = w; _scPendingH = h; }

        public void DetachSwapChain() { lock (_scLock) DisposeSwapChainLocked(); }

        /// <summary>Zero-copy convert of a decoder texture straight into the swapchain backbuffer
        /// and Present(1). Returns false (after cleanup) so callers can fall back.</summary>
        public bool PresentDecodedTexture(ID3D11Texture2D nv12Tex, uint subresource,
            int codedW, int codedH, int visW, int visH)
        {
            if (!Available) return false;
            lock (_scLock)
            {
                if (_swapChain == null) return false;
                try
                {
                    int pw = _scPendingW, ph = _scPendingH;
                    if (pw != _scW || ph != _scH)
                    {
                        _scOutView?.Dispose(); _scOutView = null;
                        _scBackBuffer?.Dispose(); _scBackBuffer = null;
                        _swapChain.ResizeBuffers(0, (uint)Math.Max(1, pw), (uint)Math.Max(1, ph),
                            Format.Unknown, SwapChainFlags.None).CheckError();
                        _scW = pw; _scH = ph;
                    }

                    EnsureResources(codedW, codedH, visW, visH);

                    var key = (nv12Tex.NativePointer, subresource);
                    if (!_viewCache.TryGetValue(key, out var inView))
                    {
                        if (_viewCache.Count >= 32) FlushViewCache();
                        inView = _vdevice.CreateVideoProcessorInputView(nv12Tex, _enum,
                            new VideoProcessorInputViewDescription
                            {
                                FourCC = 0,
                                ViewDimension = VideoProcessorInputViewDimension.Texture2D,
                                Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = subresource },
                            });
                        _viewCache[key] = inView;
                    }

                    // D3D11 flip model: buffer 0 is always the writable backbuffer.
                    if (_scBackBuffer == null)
                    {
                        _scBackBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
                        _scOutView = _vdevice.CreateVideoProcessorOutputView(_scBackBuffer, _enum,
                            new VideoProcessorOutputViewDescription { ViewDimension = VideoProcessorOutputViewDimension.Texture2D });
                    }

                    // Aspect-fit dest rect (letterbox: fullscreen windows aren't aspect-locked);
                    // the VP paints outside the dest rect with the background colour (black).
                    int dw = _scW, dh = (int)((long)_scW * visH / Math.Max(1, visW));
                    if (dh > _scH) { dh = _scH; dw = (int)((long)_scH * visW / Math.Max(1, visH)); }
                    int dx = (_scW - dw) / 2, dy = (_scH - dh) / 2;
                    _vcontext.VideoProcessorSetOutputTargetRect(_proc, true, new Vortice.RawRect(0, 0, _scW, _scH));
                    _vcontext.VideoProcessorSetStreamDestRect(_proc, 0, true, new Vortice.RawRect(dx, dy, dx + dw, dy + dh));
                    var stream = new VideoProcessorStream
                    {
                        Enable = true,
                        OutputIndex = 0,
                        InputFrameOrField = 0,
                        InputSurface = inView,
                    };
                    _vcontext.VideoProcessorBlt(_proc, _scOutView, 0, 1, new[] { stream });
                    // Restore the state the other convert paths rely on.
                    _vcontext.VideoProcessorSetOutputTargetRect(_proc, false, new Vortice.RawRect(0, 0, 0, 0));
                    _vcontext.VideoProcessorSetStreamDestRect(_proc, 0, true, new Vortice.RawRect(0, 0, visW, visH));

                    _swapChain.Present(1, PresentFlags.None).CheckError();   // vsync = the pacing
                    return true;
                }
                catch (Exception ex)
                {
                    if (_scErrors++ == 0) Log.Err("swapchain present failed, falling back: " + ex.Message);
                    DisposeSwapChainLocked();
                    return false;
                }
            }
        }

        private void DisposeSwapChainLocked()
        {
            _scOutView?.Dispose(); _scOutView = null;
            _scBackBuffer?.Dispose(); _scBackBuffer = null;
            _swapChain?.Dispose(); _swapChain = null;
        }

        private void EnsureResources(int codedW, int codedH, int visW, int visH)
        {
            if (_proc != null && codedW == _codedW && codedH == _codedH && visW == _visW && visH == _visH) return;
            DisposeResources();
            _codedW = codedW; _codedH = codedH; _visW = visW; _visH = visH;
            string stage = "nv12Tex";

            try {
            // Video-processor input must be GPU-resident (Default). Upload via a staging texture.
            _nv12Tex = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)codedW, Height = (uint)codedH, MipLevels = 1, ArraySize = 1,
                Format = FormatNV12, SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default, BindFlags = BindFlags.None,
            });
            _nv12Upload = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)codedW, Height = (uint)codedH, MipLevels = 1, ArraySize = 1,
                Format = FormatNV12, SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging, BindFlags = BindFlags.None, CPUAccessFlags = CpuAccessFlags.Write,
            });
            _rgbTex = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)visW, Height = (uint)visH, MipLevels = 1, ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default, BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            });
            _stagingTex = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)visW, Height = (uint)visH, MipLevels = 1, ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging, BindFlags = BindFlags.None, CPUAccessFlags = CpuAccessFlags.Read,
            });

            var content = new VideoProcessorContentDescription
            {
                InputFrameFormat = VideoFrameFormat.Progressive,
                InputWidth = (uint)codedW, InputHeight = (uint)codedH,
                OutputWidth = (uint)visW, OutputHeight = (uint)visH,
                InputFrameRate = new Rational(60, 1), OutputFrameRate = new Rational(60, 1),
                Usage = VideoUsage.PlaybackNormal,
            };
            stage = "enumerator";
            _enum = _vdevice.CreateVideoProcessorEnumerator(content);
            stage = "processor";
            _proc = _vdevice.CreateVideoProcessor(_enum, 0);

            stage = "inputView";
            _inView = _vdevice.CreateVideoProcessorInputView(_nv12Tex, _enum,
                new VideoProcessorInputViewDescription
                {
                    FourCC = 0, // 0 = use the resource's own format (NV12)
                    ViewDimension = VideoProcessorInputViewDimension.Texture2D,
                    Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = 0 },
                });
            stage = "outputView";
            _outView = _vdevice.CreateVideoProcessorOutputView(_rgbTex, _enum,
                new VideoProcessorOutputViewDescription { ViewDimension = VideoProcessorOutputViewDimension.Texture2D });

            // iOS mirrors full-range (0-255) BT.709. Nominal_Range: 2 = 0-255; YCbCr_Matrix: 1 = BT.709.
            _vcontext.VideoProcessorSetStreamColorSpace(_proc, 0,
                new VideoProcessorColorSpace { Usage = 0, RGB_Range = 0, YCbCr_Matrix = 1, YCbCr_xvYCC = 0, Nominal_Range = 2 });
            _vcontext.VideoProcessorSetOutputColorSpace(_proc,
                new VideoProcessorColorSpace { Usage = 0, RGB_Range = 0, YCbCr_Matrix = 1, YCbCr_xvYCC = 0, Nominal_Range = 2 });
            // Crop the coded frame to its visible region.
            _vcontext.VideoProcessorSetStreamSourceRect(_proc, 0, true, new Vortice.RawRect(0, 0, visW, visH));
            _vcontext.VideoProcessorSetStreamDestRect(_proc, 0, true, new Vortice.RawRect(0, 0, visW, visH));
            Log.Info($"GPU video-processor ready: NV12 {codedW}x{codedH} -> BGRA {visW}x{visH}");
            }
            catch (Exception ex) { Log.Err($"GPU EnsureResources failed at stage '{stage}'", ex); throw; }
        }

        private void DisposeResources()
        {
            FlushViewCache();   // views were created against the enumerator being disposed
            // Shared-ring OUTPUT views also bind the old enumerator; drop them (textures stay,
            // ConvertDecodedTextureToRing recreates views lazily against the new enumerator).
            if (_sharedOutViews != null)
                for (int i = 0; i < _sharedOutViews.Length; i++) { _sharedOutViews[i]?.Dispose(); _sharedOutViews[i] = null; }
            // Same for the swapchain output view (backbuffer texture survives; view is per-enum).
            _scOutView?.Dispose(); _scOutView = null;
            _scBackBuffer?.Dispose(); _scBackBuffer = null;
            _inView?.Dispose(); _outView?.Dispose(); _proc?.Dispose(); _enum?.Dispose();
            _nv12Tex?.Dispose(); _nv12Upload?.Dispose(); _rgbTex?.Dispose(); _stagingTex?.Dispose();
            _inView = null; _outView = null; _proc = null; _enum = null;
            _nv12Tex = null; _nv12Upload = null; _rgbTex = null; _stagingTex = null;
        }

        public void Dispose()
        {
            DetachSwapChain();
            DisposeResources();
            DisposeSharedTargets();
            _vcontext?.Dispose(); _vdevice?.Dispose(); _ctx?.Dispose(); _device?.Dispose();
        }
    }
}
