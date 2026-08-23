using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AirPlay.Models;
using LibrePlay.App.Diagnostics;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Playback;
using Windows.Security.Cryptography;
using Windows.Storage.Streams;
using WinRTMediaPlayer = Windows.Media.Playback.MediaPlayer;

namespace LibrePlay.App.Video
{
    /// <summary>
    /// Decodes the receiver's H.264 (Annex-B) via a WinRT MediaStreamSource + MediaPlayer frame
    /// server, and presents decoded frames into a WPF WriteableBitmap. BufferTime = 0 and
    /// RealTimePlayback = true keep latency minimal (brief-mandated MediaStreamSource path).
    ///
    /// Rendering copies each decoded frame into a D3D11 texture then reads it back to the CPU,
    /// which is the robust route into WPF without the D3D9/D3DImage shared-surface interop.
    /// The whole pipeline degrades gracefully: if init fails, IsAvailable stays false and the
    /// app keeps running (advertising + diagnostics) with a message instead of crashing.
    /// </summary>
    public sealed class VideoPipeline : IDisposable
    {
        private readonly Dispatcher _dispatcher;
        private readonly VideoStats _stats;

        private ID3D11Device _device;
        private ID3D11DeviceContext _context;
        private ID3D11Texture2D _rgbaTex;
        private ID3D11Texture2D _stagingTex;
        private Windows.Graphics.DirectX.Direct3D11.IDirect3DSurface _winrtSurface;

        private MediaStreamSource _mss;
        private VideoStreamDescriptor _descriptor;
        private WinRTMediaPlayer _player;
        private MediaStreamSourceSampleRequest _pendingRequest;
        private MediaStreamSourceSampleRequestDeferral _pendingDeferral;

        private readonly object _queueLock = new object();
        private readonly System.Collections.Generic.Queue<H264Data> _queue = new();

        private int _width, _height;
        private long _sampleIndex;
        private bool _running;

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
            try
            {
                var flags = DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport;
                var featureLevels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 };
                D3D11.D3D11CreateDevice(null, DriverType.Hardware, flags, featureLevels,
                    out _device, out _context).CheckError();

                // A multithread lock is required because MediaPlayer's frame-server thread and our
                // readback share the immediate context.
                using (var mt = _device.QueryInterface<ID3D11Multithread>())
                {
                    mt.SetMultithreadProtected(true);
                }

                IsAvailable = true;
                return true;
            }
            catch (Exception ex)
            {
                InitError = ex.Message;
                IsAvailable = false;
                return false;
            }
        }

        public void Start(int width, int height)
        {
            if (!IsAvailable) return;
            Stop();

            _width = width > 0 ? width : 1920;
            _height = height > 0 ? height : 1080;

            var props = VideoEncodingProperties.CreateH264();
            props.Width = (uint)_width;
            props.Height = (uint)_height;
            _descriptor = new VideoStreamDescriptor(props);

            _mss = new MediaStreamSource(_descriptor)
            {
                BufferTime = TimeSpan.Zero,
                IsLive = true,
            };
            _mss.CanSeek = false;
            _mss.SampleRequested += OnSampleRequested;
            _mss.Starting += (s, e) => e.Request.SetActualStartPosition(TimeSpan.Zero);

            _player = new WinRTMediaPlayer
            {
                IsVideoFrameServerEnabled = true,
                RealTimePlayback = true,
                AutoPlay = true,
            };
            _player.CommandManager.IsEnabled = false;
            _player.VideoFrameAvailable += OnVideoFrameAvailable;
            _player.Source = MediaSource.CreateFromMediaStreamSource(_mss);

            EnsureBitmap();
            EnsureTextures();

            _running = true;
            _player.Play();
        }

        public void Stop()
        {
            _running = false;
            try { _player?.Dispose(); } catch { }
            _player = null;
            _mss = null;
            lock (_queueLock) _queue.Clear();
            _pendingRequest = null;
            _pendingDeferral = null;
        }

        /// <summary>Feed one decoded-from-the-wire H.264 access unit (Annex-B) to the decoder.</summary>
        public void Enqueue(H264Data data)
        {
            if (!_running || data.Data == null || data.Data.Length == 0) return;
            _stats.OnFrameArrived(data.Width, data.Height, data.Data.Length);

            MediaStreamSourceSampleRequestDeferral deferral;
            MediaStreamSourceSampleRequest request;
            lock (_queueLock)
            {
                if (_queue.Count > 8)
                {
                    _queue.Dequeue();       // drop oldest to bound latency
                    _stats.OnFrameDropped();
                }
                _queue.Enqueue(data);
                request = _pendingRequest;
                deferral = _pendingDeferral;
                _pendingRequest = null;
                _pendingDeferral = null;
            }
            if (request != null) FulfilRequest(request, deferral);
        }

        private void OnSampleRequested(MediaStreamSource sender, MediaStreamSourceSampleRequestedEventArgs args)
        {
            var request = args.Request;
            H264Data data;
            bool have;
            lock (_queueLock)
            {
                have = _queue.Count > 0;
                if (have) { data = _queue.Dequeue(); }
                else
                {
                    // No frame yet: defer and fulfil when Enqueue arrives.
                    _pendingRequest = request;
                    _pendingDeferral = request.GetDeferral();
                    return;
                }
            }
            EmitSample(request, data);
        }

        private void FulfilRequest(MediaStreamSourceSampleRequest request, MediaStreamSourceSampleRequestDeferral deferral)
        {
            H264Data data;
            lock (_queueLock)
            {
                if (_queue.Count == 0) { deferral?.Complete(); return; }
                data = _queue.Dequeue();
            }
            EmitSample(request, data);
            deferral?.Complete();
        }

        private void EmitSample(MediaStreamSourceSampleRequest request, H264Data data)
        {
            try
            {
                IBuffer buffer = CryptographicBuffer.CreateFromByteArray(data.Data);
                var ts = TimeSpan.FromTicks(_sampleIndex * TimeSpan.TicksPerSecond / 60);
                var sample = MediaStreamSample.CreateFromBuffer(buffer, ts);
                sample.Duration = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / 60);
                sample.KeyFrame = data.FrameType == 5;
                _sampleIndex++;
                request.Sample = sample;
            }
            catch
            {
                request.Sample = null;
            }
        }

        private void OnVideoFrameAvailable(WinRTMediaPlayer sender, object args)
        {
            if (!_running || _winrtSurface == null) return;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                sender.CopyFrameToVideoSurface(_winrtSurface);
                _context.CopyResource(_stagingTex, _rgbaTex);
                BlitToBitmap();
                double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                _stats.OnFrameDecoded(ms);
            }
            catch { /* transient frame errors are non-fatal */ }
        }

        private unsafe void BlitToBitmap()
        {
            var map = _context.Map(_stagingTex, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                IntPtr src = map.DataPointer;
                int rowPitch = (int)map.RowPitch;
                int w = _width, h = _height;
                long lumaSum = 0; // for FairPlay black-frame heuristic (sample sparse pixels)

                _dispatcher.Invoke(() =>
                {
                    if (Bitmap == null) return;
                    Bitmap.Lock();
                    try
                    {
                        IntPtr dst = Bitmap.BackBuffer;
                        int dstStride = Bitmap.BackBufferStride;
                        for (int y = 0; y < h; y++)
                        {
                            System.Buffer.MemoryCopy((void*)(src + y * rowPitch), (void*)(dst + y * dstStride),
                                dstStride, Math.Min(rowPitch, dstStride));
                        }
                        Bitmap.AddDirtyRect(new Int32Rect(0, 0, w, h));
                    }
                    finally { Bitmap.Unlock(); }
                });

                // Sparse luma sample for the "black screen" (FairPlay-protected) heuristic.
                byte* p = (byte*)src;
                int samples = 0;
                for (int y = 0; y < h; y += 64)
                    for (int x = 0; x < w; x += 64)
                    {
                        byte* px = p + y * rowPitch + x * 4;
                        lumaSum += (px[0] + px[1] + px[2]);
                        samples++;
                    }
                double avg = samples > 0 ? lumaSum / (double)(samples * 3) : 0;
                _stats.SetFairPlaySuspected(avg < 4.0);
            }
            finally
            {
                _context.Unmap(_stagingTex, 0);
            }
        }

        private void EnsureBitmap()
        {
            _dispatcher.Invoke(() =>
            {
                Bitmap = new WriteableBitmap(_width, _height, 96, 96, PixelFormats.Bgra32, null);
                BitmapCreated?.Invoke(Bitmap);
            });
        }

        private void EnsureTextures()
        {
            _rgbaTex?.Dispose();
            _stagingTex?.Dispose();

            var desc = new Texture2DDescription
            {
                Width = (uint)_width,
                Height = (uint)_height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                CPUAccessFlags = CpuAccessFlags.None,
                MiscFlags = ResourceOptionFlags.None,
            };
            _rgbaTex = _device.CreateTexture2D(desc);

            var stagingDesc = desc;
            stagingDesc.Usage = ResourceUsage.Staging;
            stagingDesc.BindFlags = BindFlags.None;
            stagingDesc.CPUAccessFlags = CpuAccessFlags.Read;
            _stagingTex = _device.CreateTexture2D(stagingDesc);

            using var dxgi = _rgbaTex.QueryInterface<IDXGISurface>();
            _winrtSurface = Direct3DInterop.CreateSurface(dxgi.NativePointer);
        }

        public void Dispose()
        {
            Stop();
            _rgbaTex?.Dispose();
            _stagingTex?.Dispose();
            _context?.Dispose();
            _device?.Dispose();
        }
    }
}
