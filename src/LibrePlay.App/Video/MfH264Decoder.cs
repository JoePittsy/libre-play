using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using SharpGen.Runtime;
using Vortice.MediaFoundation;

namespace LibrePlay.App.Video
{
    /// <summary>
    /// Synchronous Media Foundation H.264 decoder, driven directly (no MediaPlayer, no
    /// MediaStreamSource, no frame server, no presentation clock). Annex-B access units go in
    /// via <see cref="Enqueue"/>; decoded frames come out as BGRA byte[] via
    /// <see cref="FrameDecoded"/> the moment the decoder produces them.
    ///
    /// This replaces the WinRT frame-server path, whose VideoFrameAvailable event was observed
    /// (real-device logs) to stop firing after ~7-9s while the decoder kept consuming samples —
    /// an unfixable presentation-clock stall. Here there is no clock to stall: decode → present.
    /// </summary>
    public sealed class MfH264Decoder : IDisposable
    {
        // --- Media Foundation constants (documented) --------------------------------------
        private static readonly Guid CLSID_MSH264Decoder = new("62CE7E72-4C71-4D20-B15D-452831A87D9D");
        private static readonly Guid IID_IMFTransform = new("BF94C121-5B05-4E6F-8000-BA598961414D");

        private static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
        private static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        private static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
        private static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00AA00389B71");
        private static readonly Guid MFVideoFormat_NV12 = new("3231564E-0000-0010-8000-00AA00389B71");
        private static readonly Guid MF_MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
        private static readonly Guid MF_MT_FRAME_RATE = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
        private static readonly Guid MF_MT_INTERLACE_MODE = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
        private static readonly Guid MF_MT_DEFAULT_STRIDE = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
        private static readonly Guid MF_MT_MINIMUM_DISPLAY_APERTURE = new("d7388766-18fe-48c6-a177-ee894867c8c4");
        private static readonly Guid CODECAPI_AVLowLatencyMode = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
        private static readonly Guid MF_SA_D3D11_AWARE = new("206b4fc8-fcf9-4c51-afe3-9764369e33a0");

        private const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);
        private const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);
        private const int MF_E_NOTACCEPTING = unchecked((int)0xC00D36B5);
        private const int MFT_OUTPUT_STREAM_PROVIDES_SAMPLES = 0x100;

        [DllImport("ole32.dll")]
        private static extern int CoCreateInstance(ref Guid rclsid, IntPtr pUnkOuter, uint dwClsContext, ref Guid riid, out IntPtr ppv);
        private const uint CLSCTX_INPROC_SERVER = 1;

        private static int _mfStarted;
        private static void EnsureMfStartup()
        {
            if (Interlocked.Exchange(ref _mfStarted, 1) == 0)
            {
                MediaFactory.MFStartup(true).CheckError();
            }
        }

        // --- state -------------------------------------------------------------------------
        private readonly IMFTransform _mft;
        // Kept small on purpose. With high-bitrate video, each access unit can be several MB, so a
        // deep queue holds hundreds of MB of *live* buffers (the queue was 256 = up to ~1GB). The
        // decoder keeps up at 60fps in the steady state; this depth only absorbs short jitter, and
        // present-latest already discards stale frames, so a deeper queue buys nothing but memory.
        private readonly BlockingCollection<byte[]> _input = new(boundedCapacity: 16);
        private readonly Thread _thread;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private volatile bool _running = true;

        private IMFSample _outSample;       // reused when the MFT does not provide samples
        private IMFMediaBuffer _outBuffer;
        private bool _mftProvidesSamples;
        private IMFDXGIDeviceManager _dxgiManager;                 // DXVA hardware decode
        private Vortice.Direct3D11.ID3D11Device _d3dDevice;
        private Vortice.Direct3D11.ID3D11DeviceContext _d3dContext;
        private bool _ownsD3dDevice;                               // false when sharing the converter's
        private bool _sharedGpuDevice;                             // decoder + converter on one device
        private long _texPathErrors;

        /// <summary>True when the MFT decodes on the GPU (DXVA via D3D11).</summary>
        public bool HardwareAccelerated { get; private set; }
        private int _width, _height, _stride;
        private int _visibleW, _visibleH;
        private byte[] _bgra;
        private long _framesOut;

        /// <summary>(bgraPixels, width, height, latencyMs) — raised on the decode thread.</summary>
        public event Action<byte[], int, int, double> FrameDecoded;

        /// <summary>Optional fully-GPU present path (decode thread): given the decoded NV12
        /// texture, render it for display WITHOUT any CPU readback and return true. When it
        /// returns true, <see cref="FrameDecoded"/> is NOT raised for that frame. Requires the
        /// shared-device DXVA path; ignored otherwise.</summary>
        public Func<Vortice.Direct3D11.ID3D11Texture2D, uint, int, int, int, int, double, bool> OnGpuFrame;

        /// <summary>Total frames the decoder produced (whether or not they were presented).</summary>
        public long FramesDecoded => _framesOut;

        /// <summary>Optional GPU colour converter; when present and healthy it replaces the CPU path.</summary>
        public GpuNv12Converter Gpu { get; set; }
        public bool UsingGpu { get; private set; }

        public MfH264Decoder(int hintWidth, int hintHeight, GpuNv12Converter gpu = null)
        {
            Gpu = gpu;
            EnsureMfStartup();

            var clsid = CLSID_MSH264Decoder;
            var iid = IID_IMFTransform;
            int hr = CoCreateInstance(ref clsid, IntPtr.Zero, CLSCTX_INPROC_SERVER, ref iid, out IntPtr ptr);
            if (hr != 0) throw new COMException("CoCreateInstance(MSH264DecoderMFT) failed", hr);
            _mft = new IMFTransform(ptr);

            try { _mft.Attributes?.Set(CODECAPI_AVLowLatencyMode, 1u); }
            catch (Exception ex) { Log.Warn("low-latency mode not set: " + ex.Message); }

            // DXVA hardware decode. Without a D3D device manager the MS H.264 MFT decodes in
            // SOFTWARE — measured 25-155ms/frame on real sessions, which cannot keep up with a
            // 60fps game, so latency accumulated without bound. Must be set BEFORE the types.
            TryEnableHardwareDecode();

            // Input type: H.264 Annex-B elementary stream (the MS decoder takes start-code
            // format with in-band SPS/PPS when subtype is H264).
            using (var inType = MediaFactory.MFCreateMediaType())
            {
                inType.Set(MF_MT_MAJOR_TYPE, MFMediaType_Video);
                inType.Set(MF_MT_SUBTYPE, MFVideoFormat_H264);
                if (hintWidth > 0 && hintHeight > 0)
                    inType.Set(MF_MT_FRAME_SIZE, ((ulong)(uint)hintWidth << 32) | (uint)hintHeight);
                inType.Set(MF_MT_FRAME_RATE, ((ulong)60 << 32) | 1);
                inType.Set(MF_MT_INTERLACE_MODE, 2u); // progressive
                _mft.SetInputType(0, inType, 0);
            }
            NegotiateOutputType();

            _mft.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
            _mft.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);

            _thread = new Thread(DecodeLoop) { IsBackground = true, Name = "MfH264Decode" };
            _thread.Start();
            Log.Info($"MF H.264 decoder created (hint {hintWidth}x{hintHeight}, " +
                     $"{(HardwareAccelerated ? (_sharedGpuDevice ? "DXVA hardware, zero-copy convert" : "DXVA hardware") : "software")})");
        }

        /// <summary>Attach a D3D11 device manager so the MFT uses the GPU's fixed-function H.264
        /// decoder (DXVA). Any failure leaves the decoder in its software mode.</summary>
        private void TryEnableHardwareDecode()
        {
            try
            {
                uint aware = 0;
                try { aware = _mft.Attributes?.GetUInt32(MF_SA_D3D11_AWARE) ?? 0; } catch { }
                if (aware == 0)
                {
                    Log.Info("H.264 MFT is not D3D11-aware; software decode");
                    return;
                }

                // Prefer the converter's device: with decoder and video processor on ONE device,
                // decoded NV12 textures feed the converter directly (zero-copy) instead of a
                // GPU→CPU readback + re-upload per frame (~8-12ms — the difference between ~50
                // and 60fps at 1080p).
                if (Gpu != null && Gpu.Available && Gpu.Device != null)
                {
                    _d3dDevice = Gpu.Device;
                    _ownsD3dDevice = false;
                    _sharedGpuDevice = true;
                }
                else
                {
                    var levels = new[] { Vortice.Direct3D.FeatureLevel.Level_11_1, Vortice.Direct3D.FeatureLevel.Level_11_0 };
                    Vortice.Direct3D11.D3D11.D3D11CreateDevice(null, Vortice.Direct3D.DriverType.Hardware,
                        Vortice.Direct3D11.DeviceCreationFlags.VideoSupport | Vortice.Direct3D11.DeviceCreationFlags.BgraSupport,
                        levels, out _d3dDevice, out _d3dContext).CheckError();
                    _ownsD3dDevice = true;
                    // The MFT touches the device from its own threads; without this D3D corrupts
                    // state. (The converter's device already has it set.)
                    using (var mt = _d3dDevice.QueryInterface<Vortice.Direct3D11.ID3D11Multithread>())
                        mt.SetMultithreadProtected(true);
                }

                _dxgiManager = MediaFactory.MFCreateDXGIDeviceManager();
                _dxgiManager.ResetDevice(_d3dDevice).CheckError();
                _mft.ProcessMessage(TMessageType.MessageSetD3DManager,
                    new UIntPtr((ulong)_dxgiManager.NativePointer.ToInt64()));
                HardwareAccelerated = true;
            }
            catch (Exception ex)
            {
                Log.Warn("DXVA hardware decode unavailable, falling back to software: " + ex.Message);
                _dxgiManager?.Dispose(); _dxgiManager = null;
                _d3dContext?.Dispose(); _d3dContext = null;
                if (_ownsD3dDevice) _d3dDevice?.Dispose();
                _d3dDevice = null;
                _sharedGpuDevice = false;
                HardwareAccelerated = false;
            }
        }

        /// <summary>Create + configure + destroy a decoder to prove the stack is available.</summary>
        public static bool Probe(out string error)
        {
            try
            {
                using var d = new MfH264Decoder(1280, 720);
                error = null;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public void Enqueue(byte[] annexB)
        {
            if (!_running || annexB == null || annexB.Length == 0) return;
            // Bounded queue: if the decoder is behind, block briefly rather than drop —
            // dropping H.264 reference frames freezes the picture until the next IDR.
            _input.TryAdd(annexB, 200);
        }

        public void Flush()
        {
            while (_input.TryTake(out _)) { }
            try { _mft.ProcessMessage(TMessageType.MessageCommandFlush, UIntPtr.Zero); } catch { }
            try { _mft.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero); } catch { }
        }

        // --- decode loop ---------------------------------------------------------------------
        private void DecodeLoop()
        {
            while (_running)
            {
                byte[] au;
                try { if (!_input.TryTake(out au, 250)) continue; }
                catch (ObjectDisposedException) { break; }

                try
                {
                    FeedInput(au);
                    DrainOutputs();
                }
                catch (Exception ex)
                {
                    Log.Err("decode loop error", ex);
                }
            }
        }

        private void FeedInput(byte[] au)
        {
            using var buffer = MediaFactory.MFCreateMemoryBuffer(au.Length);
            buffer.Lock(out IntPtr dst, out _, out _);
            Marshal.Copy(au, 0, dst, au.Length);
            buffer.Unlock();
            buffer.CurrentLength = au.Length;

            using var sample = MediaFactory.MFCreateSample();
            sample.AddBuffer(buffer);
            sample.SampleTime = _clock.Elapsed.Ticks;      // TimeSpan ticks are 100ns units
            sample.SampleDuration = TimeSpan.FromMilliseconds(16).Ticks;

            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    _mft.ProcessInput(0, sample, 0);
                    return;
                }
                catch (SharpGenException ex) when (ex.ResultCode.Code == MF_E_NOTACCEPTING)
                {
                    DrainOutputs();                          // make room, then retry
                }
            }
            Log.Warn("decoder refused input 3x; frame skipped");
        }

        private void DrainOutputs()
        {
            while (_running)
            {
                // Reset the reused buffer's CurrentLength before every call: after a successful
                // ProcessOutput it holds the previous frame's length, and the decoder treats a
                // "full" buffer as having no room, failing with E_FAIL.
                if (!_mftProvidesSamples && _outBuffer != null) _outBuffer.CurrentLength = 0;

                var db = new OutputDataBuffer
                {
                    StreamID = 0,
                    Sample = _mftProvidesSamples ? null : _outSample,
                    Status = 0,
                    Events = null,
                };

                Result r = _mft.ProcessOutput(ProcessOutputFlags.None, 1, ref db, out _);

                if (r.Code == MF_E_TRANSFORM_NEED_MORE_INPUT)
                {
                    db.Events?.Dispose();
                    return;
                }
                if (r.Code == MF_E_TRANSFORM_STREAM_CHANGE)
                {
                    db.Events?.Dispose();
                    NegotiateOutputType();
                    continue;
                }
                if (r.Failure)
                {
                    db.Events?.Dispose();
                    Log.Warn($"ProcessOutput failed: 0x{r.Code:X8}");
                    return;
                }

                var produced = db.Sample;
                if (produced != null)
                {
                    EmitFrame(produced);
                    if (_mftProvidesSamples) produced.Dispose();
                }
                db.Events?.Dispose();
            }
        }

        private void NegotiateOutputType()
        {
            // Pick NV12 from the decoder's available output types and read the real geometry.
            for (int i = 0; ; i++)
            {
                IMFMediaType t;
                try { t = _mft.GetOutputAvailableType(0, i); }
                catch (SharpGenException) { throw new InvalidOperationException("decoder offers no NV12 output type"); }

                using (t)
                {
                    if (t.GetGUID(MF_MT_SUBTYPE) != MFVideoFormat_NV12) continue;
                    _mft.SetOutputType(0, t, 0);

                    ulong size = t.GetUInt64(MF_MT_FRAME_SIZE);
                    _width = (int)(size >> 32);
                    _height = (int)(size & 0xFFFFFFFF);
                    _stride = _width;
                    try { _stride = (int)t.GetUInt32(MF_MT_DEFAULT_STRIDE); } catch { }
                    if (_stride <= 0) _stride = _width;

                    // Coded size (_width) is padded up to a macroblock multiple (e.g. 888 -> 896);
                    // the extra columns are uninitialised and show as a green edge. The real
                    // display size is in the minimum-display-aperture blob (MFVideoArea:
                    // OffsetX(4) OffsetY(4) cx(4) cy(4)). Crop to it.
                    _visibleW = _width; _visibleH = _height;
                    try
                    {
                        byte[] ap = t.GetBlob(MF_MT_MINIMUM_DISPLAY_APERTURE);
                        if (ap != null && ap.Length >= 16)
                        {
                            int cx = BitConverter.ToInt32(ap, 8);
                            int cy = BitConverter.ToInt32(ap, 12);
                            if (cx > 0 && cx <= _width) _visibleW = cx;
                            if (cy > 0 && cy <= _height) _visibleH = cy;
                        }
                    }
                    catch { }
                    break;
                }
            }

            var info = _mft.GetOutputStreamInfo(0);
            _mftProvidesSamples = (info.Flags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES) != 0;

            _outSample?.Dispose(); _outSample = null;
            _outBuffer?.Dispose(); _outBuffer = null;
            if (!_mftProvidesSamples)
            {
                int cb = info.Size > 0 ? info.Size : _stride * _height * 3 / 2;
                _outBuffer = MediaFactory.MFCreateAlignedMemoryBuffer(cb, info.Alignment > 0 ? info.Alignment - 1 : 15);
                _outSample = MediaFactory.MFCreateSample();
                _outSample.AddBuffer(_outBuffer);
            }

            _bgra = new byte[_visibleW * _visibleH * 4];
            Log.Info($"decoder output negotiated: coded {_width}x{_height} visible {_visibleW}x{_visibleH} stride={_stride} providesSamples={_mftProvidesSamples}");
        }

        private void EmitFrame(IMFSample sample)
        {
            long sampleTime = 0;
            try { sampleTime = sample.SampleTime; } catch { }
            long nowTicks = _clock.Elapsed.Ticks;
            double decodeMs = sampleTime > 0 ? Math.Max(0, (nowTicks - sampleTime) / (double)TimeSpan.TicksPerMillisecond) : 0;

            long n = ++_framesOut;

            // Load-shed valve: skip the colour-convert + present ONLY under a real backlog. With
            // DXVA decode the input queue flickers 0↔1 at 60fps (a frame arrives while the last
            // one converts), so the old "skip if ANYTHING is queued" rule fired constantly and
            // throttled presentation to ~25fps — visible judder with zero actual lag. q >= 2 means
            // we are genuinely falling behind; then shed to ~30fps until the queue drains. The
            // decoder already used this frame as a reference, so dropping its RGB output never
            // breaks the H.264 chain.
            double sincePresentMs = (nowTicks - _lastPresentTicks) / (double)TimeSpan.TicksPerMillisecond;
            bool behind = _input.Count >= 2;
            if (behind && sincePresentMs < 33)
            {
                _framesSkipped++;
                if (n <= 3 || n % 300 == 0) Log.Info($"decoded #{n} decode-only {decodeMs:F1}ms; skipped present (behind, q={_input.Count})");
                return;
            }
            _lastPresentTicks = nowTicks;

            long tConv = _clock.Elapsed.Ticks;
            bool converted = false;

            // Zero-copy: decoder and converter share a device, so hand the decoded NV12 texture
            // (an array slice in the MFT's sample pool) straight to the video processor.
            if (_sharedGpuDevice && Gpu != null && Gpu.Available)
            {
                try
                {
                    using var mb = sample.GetBufferByIndex(0);
                    using var dxgi = mb.QueryInterface<IMFDXGIBuffer>();
                    IntPtr texPtr = dxgi.GetResource(typeof(Vortice.Direct3D11.ID3D11Texture2D).GUID);
                    using var tex = new Vortice.Direct3D11.ID3D11Texture2D(texPtr);

                    // Preferred: fully-GPU display (D3DImage) — pixels never touch the CPU.
                    var gpuPresent = OnGpuFrame;
                    if (gpuPresent != null &&
                        gpuPresent(tex, dxgi.SubresourceIndex, _width, _height, _visibleW, _visibleH, decodeMs))
                    {
                        UsingGpu = true;
                        double gconvMs = (_clock.Elapsed.Ticks - tConv) / (double)TimeSpan.TicksPerMillisecond;
                        if (n <= 3 || n % 300 == 0)
                            Log.Info($"presented #{n} {_visibleW}x{_visibleH} decode={decodeMs:F1}ms convert={gconvMs:F1}ms (GPU direct) q={_input.Count} skipped={_framesSkipped}");
                        return;
                    }

                    converted = Gpu.ConvertDecodedTexture(tex, dxgi.SubresourceIndex,
                        _width, _height, _visibleW, _visibleH, _bgra);
                }
                catch (Exception ex)
                {
                    if (_texPathErrors++ == 0)
                        Log.Warn("zero-copy texture convert unavailable, using buffer readback: " + ex.Message);
                }
            }

            if (!converted)
            {
                using var buf = sample.ConvertToContiguousBuffer();
                buf.Lock(out IntPtr data, out _, out int len);
                try
                {
                    converted = Gpu != null && Gpu.Available &&
                                Gpu.Convert(data, len, _width, _height, _stride, _visibleW, _visibleH, _bgra);
                    if (!converted) ConvertNv12ToBgra(data, len);
                }
                finally { buf.Unlock(); }
            }
            UsingGpu = converted;
            double convMs = (_clock.Elapsed.Ticks - tConv) / (double)TimeSpan.TicksPerMillisecond;

            if (n <= 3 || n % 300 == 0)
                Log.Info($"presented #{n} {_visibleW}x{_visibleH} decode={decodeMs:F1}ms convert={convMs:F1}ms ({(UsingGpu ? "GPU" : "CPU")}) q={_input.Count} skipped={_framesSkipped}");
            FrameDecoded?.Invoke(_bgra, _visibleW, _visibleH, decodeMs);
        }

        private long _lastPresentTicks;
        private long _framesSkipped;

        private unsafe void ConvertNv12ToBgra(IntPtr nv12, int len)
        {
            int w = _visibleW, h = _visibleH, stride = _stride, codedH = _height;
            if (w <= 0 || h <= 0 || stride < w) return;

            // NV12 layout: Y plane (stride*h) then interleaved UV plane (stride*(h/2)).
            // The UV plane starts right after the Y plane. Bounds-check every access against the
            // buffer the decoder actually gave us: a layout mismatch must drop a frame, never
            // read/write out of bounds (that would crash the process, as observed).
            // Plane sizes use the CODED height (padded); we only emit the visible w x h region.
            long yPlaneSize = (long)stride * codedH;
            long needed = yPlaneSize + (long)stride * (codedH / 2);
            byte* basePtr = (byte*)nv12;
            byte* uvPlane = basePtr + yPlaneSize;
            bool haveChroma = len >= needed;
            byte[] outBuf = _bgra;
            if (outBuf == null || outBuf.Length < w * h * 4) return;

            fixed (byte* outPtr = outBuf)
            {
                byte* op = outPtr;
                long maxLen = len;
                Parallel.For(0, h, y =>
                {
                    byte* yRow = basePtr + (long)y * stride;
                    byte* uvRow = uvPlane + (long)(y / 2) * stride;
                    byte* dst = op + (long)y * w * 4;
                    for (int x = 0; x < w; x++)
                    {
                        int Y = yRow[x];
                        int U = 0, V = 0;
                        if (haveChroma)
                        {
                            int uvx = x & ~1;
                            long uoff = yPlaneSize + (long)(y / 2) * stride + uvx;
                            if (uoff + 1 < maxLen) { U = uvRow[uvx] - 128; V = uvRow[uvx + 1] - 128; }
                        }
                        // Full-range BT.709 (iOS mirrors full-range NV12): no 16/219 scaling.
                        int r = Y + ((1613 * V) >> 10);                 // 1.5748
                        int g = Y - ((192 * U) >> 10) - ((479 * V) >> 10); // 0.1873 / 0.4681
                        int b = Y + ((1900 * U) >> 10);                 // 1.8556
                        dst[0] = (byte)(b < 0 ? 0 : b > 255 ? 255 : b);
                        dst[1] = (byte)(g < 0 ? 0 : g > 255 ? 255 : g);
                        dst[2] = (byte)(r < 0 ? 0 : r > 255 ? 255 : r);
                        dst[3] = 255;
                        dst += 4;
                    }
                });
            }
        }

        public void Dispose()
        {
            _running = false;
            try { _input.CompleteAdding(); } catch { }
            if (_thread != null && _thread.IsAlive) _thread.Join(1000);
            _outSample?.Dispose();
            _outBuffer?.Dispose();
            _mft?.Dispose();
            _dxgiManager?.Dispose();
            _d3dContext?.Dispose();
            if (_ownsD3dDevice) _d3dDevice?.Dispose();   // shared device belongs to the converter
            _input.Dispose();
        }
    }
}
