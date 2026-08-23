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

        public GpuNv12Converter()
        {
            try
            {
                var levels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 };
                D3D11.D3D11CreateDevice(null, DriverType.Hardware,
                    DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                    levels, out _device, out _ctx).CheckError();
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
                var stream = new VideoProcessorStream
                {
                    Enable = true,
                    OutputIndex = 0,
                    InputFrameOrField = 0,
                    InputSurface = _inView,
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
                return true;
            }
            catch (Exception ex)
            {
                Log.Err("GPU convert failed (falling back to CPU): " + ex.Message);
                Available = false; // stop trying; CPU path takes over
                return false;
            }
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
            _inView?.Dispose(); _outView?.Dispose(); _proc?.Dispose(); _enum?.Dispose();
            _nv12Tex?.Dispose(); _nv12Upload?.Dispose(); _rgbTex?.Dispose(); _stagingTex?.Dispose();
            _inView = null; _outView = null; _proc = null; _enum = null;
            _nv12Tex = null; _nv12Upload = null; _rgbTex = null; _stagingTex = null;
        }

        public void Dispose()
        {
            DisposeResources();
            _vcontext?.Dispose(); _vdevice?.Dispose(); _ctx?.Dispose(); _device?.Dispose();
        }
    }
}
