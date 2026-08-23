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
    /// The pipeline is created once and kept warm; frames that arrive before the first sample is
    /// requested are buffered (so the initial keyframe/SPS is never dropped), and the render
    /// target is sized to the decoder's *actual* output on the first decoded frame.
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
        private MediaStreamSourceSampleRequestDeferral _pendingDeferral;
        private MediaStreamSourceSampleRequest _pendingRequest;

        private readonly object _queueLock = new object();
        private readonly System.Collections.Generic.Queue<H264Data> _queue = new();

        private int _texW, _texH;   // current render-target size
        private int _hintW = 1920, _hintH = 1080;
        private long _sampleIndex;
        private bool _running;
        private long _samplesEmitted;
        private long _framesShown;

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
                using (var mt = _device.QueryInterface<ID3D11Multithread>())
                    mt.SetMultithreadProtected(true);
                IsAvailable = true;
                return true;
            }
            catch (Exception ex)
            {
                InitError = ex.Message;
                IsAvailable = false;
                Log.Err("D3D11 device creation failed", ex);
                return false;
            }
        }

        /// <summary>Create the decode pipeline once and keep it running.</summary>
        public void Start(int hintWidth, int hintHeight)
        {
            if (!IsAvailable || _running) return;
            _hintW = hintWidth > 0 ? hintWidth : 1920;
            _hintH = hintHeight > 0 ? hintHeight : 1080;

            try
            {
                var props = VideoEncodingProperties.CreateH264();
                props.Width = (uint)_hintW;
                props.Height = (uint)_hintH;
                _descriptor = new VideoStreamDescriptor(props);

                _mss = new MediaStreamSource(_descriptor)
                {
                    BufferTime = TimeSpan.Zero,
                    IsLive = true,
                };
                _mss.CanSeek = false;
                _mss.SampleRequested += OnSampleRequested;
                _mss.Starting += (s, e) => { Log.Info("MSS Starting"); e.Request.SetActualStartPosition(TimeSpan.Zero); };
                _mss.Closed += (s, e) => Log.Warn("MSS Closed: " + e.Request.Reason);

                _player = new WinRTMediaPlayer
                {
                    IsVideoFrameServerEnabled = true,
                    RealTimePlayback = true,
                    AutoPlay = true,
                };
                _player.CommandManager.IsEnabled = false;
                _player.VideoFrameAvailable += OnVideoFrameAvailable;
                _player.MediaFailed += (s, e) => Log.Err($"MediaFailed: {e.Error} / {e.ErrorMessage} / {e.ExtendedErrorCode}");
                _player.MediaOpened += (s, e) => Log.Info("MediaOpened");
                _player.PlaybackSession.PlaybackStateChanged += (s, e) => Log.Info("PlaybackState=" + s.PlaybackState);
                _player.Source = MediaSource.CreateFromMediaStreamSource(_mss);

                _running = true;
                _player.Play();
                Log.Info($"Video pipeline started (hint {_hintW}x{_hintH})");
            }
            catch (Exception ex)
            {
                Log.Err("Video pipeline Start failed", ex);
                _running = false;
            }
        }

        public void Reset()
        {
            // On disconnect: drop buffered frames but keep the decoder warm. iOS sends fresh
            // SPS/IDR on reconnect so the decoder re-syncs.
            lock (_queueLock) _queue.Clear();
            _stats.Reset();
        }

        public void Enqueue(H264Data data)
        {
            if (!IsAvailable || data.Data == null || data.Data.Length == 0) return;
            // Lazily create the decoder on the first frame, using its real dimensions.
            if (!_running)
            {
                try { _dispatcher.Invoke(() => Start(data.Width, data.Height)); }
                catch (Exception ex) { Log.Err("lazy Start failed", ex); }
            }
            if (!_running) return;
            _stats.OnFrameArrived(data.Width, data.Height, data.Data.Length);
            if (data.Width > 0) _hintW = data.Width;
            if (data.Height > 0) _hintH = data.Height;

            MediaStreamSourceSampleRequestDeferral deferral = null;
            MediaStreamSourceSampleRequest request = null;
            lock (_queueLock)
            {
                if (_queue.Count > 12) { _queue.Dequeue(); _stats.OnFrameDropped(); }
                _queue.Enqueue(data);
                if (_pendingRequest != null)
                {
                    request = _pendingRequest; deferral = _pendingDeferral;
                    _pendingRequest = null; _pendingDeferral = null;
                }
            }
            if (request != null)
            {
                H264Data d;
                lock (_queueLock) { d = _queue.Count > 0 ? _queue.Dequeue() : default; }
                if (d.Data != null) EmitSample(request, d);
                deferral?.Complete();
            }
        }

        private void OnSampleRequested(MediaStreamSource sender, MediaStreamSourceSampleRequestedEventArgs args)
        {
            var request = args.Request;
            H264Data data;
            lock (_queueLock)
            {
                if (_queue.Count == 0)
                {
                    _pendingRequest = request;
                    _pendingDeferral = request.GetDeferral();
                    return;
                }
                data = _queue.Dequeue();
            }
            EmitSample(request, data);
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
                long n = ++_samplesEmitted;
                if (n <= 3 || n % 120 == 0)
                    Log.Info($"emitted sample #{n} len={data.Data.Length} key={sample.KeyFrame} {data.Width}x{data.Height}");
                request.Sample = sample;
            }
            catch (Exception ex)
            {
                Log.Err("EmitSample failed", ex);
                request.Sample = null;
            }
        }

        private void OnVideoFrameAvailable(WinRTMediaPlayer sender, object args)
        {
            if (!_running) return;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                int w = (int)sender.PlaybackSession.NaturalVideoWidth;
                int h = (int)sender.PlaybackSession.NaturalVideoHeight;
                if (w <= 0 || h <= 0) { w = _hintW; h = _hintH; }
                if (w != _texW || h != _texH || _winrtSurface == null)
                {
                    EnsureTextures(w, h);
                    EnsureBitmap(w, h);
                }
                if (_winrtSurface == null) return;

                sender.CopyFrameToVideoSurface(_winrtSurface);
                _context.CopyResource(_stagingTex, _rgbaTex);
                BlitToBitmap();

                double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                _stats.OnFrameDecoded(ms);
                long f = ++_framesShown;
                if (f == 1 || f % 120 == 0) Log.Info($"frame shown #{f} {w}x{h} ({ms:F1} ms)");
            }
            catch (Exception ex)
            {
                if (_framesShown < 3) Log.Err("VideoFrameAvailable copy failed", ex);
            }
        }

        private unsafe void BlitToBitmap()
        {
            var map = _context.Map(_stagingTex, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                IntPtr src = map.DataPointer;
                int rowPitch = (int)map.RowPitch;
                int w = _texW, h = _texH;
                long lumaSum = 0;

                _dispatcher.Invoke(() =>
                {
                    if (Bitmap == null) return;
                    Bitmap.Lock();
                    try
                    {
                        IntPtr dst = Bitmap.BackBuffer;
                        int dstStride = Bitmap.BackBufferStride;
                        for (int y = 0; y < h; y++)
                            System.Buffer.MemoryCopy((void*)(src + y * rowPitch), (void*)(dst + y * dstStride),
                                dstStride, Math.Min(rowPitch, dstStride));
                        Bitmap.AddDirtyRect(new Int32Rect(0, 0, w, h));
                    }
                    finally { Bitmap.Unlock(); }
                });

                byte* p = (byte*)src; int samples = 0;
                for (int y = 0; y < h; y += 64)
                    for (int x = 0; x < w; x += 64)
                    { byte* px = p + y * rowPitch + x * 4; lumaSum += px[0] + px[1] + px[2]; samples++; }
                double avg = samples > 0 ? lumaSum / (double)(samples * 3) : 0;
                _stats.SetFairPlaySuspected(avg < 4.0 && _framesShown > 30);
            }
            finally { _context.Unmap(_stagingTex, 0); }
        }

        private void EnsureBitmap(int w, int h)
        {
            _dispatcher.Invoke(() =>
            {
                Bitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
                BitmapCreated?.Invoke(Bitmap);
            });
        }

        private void EnsureTextures(int w, int h)
        {
            _rgbaTex?.Dispose(); _stagingTex?.Dispose();
            _winrtSurface = null;

            var desc = new Texture2DDescription
            {
                Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default, BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                CPUAccessFlags = CpuAccessFlags.None, MiscFlags = ResourceOptionFlags.None,
            };
            _rgbaTex = _device.CreateTexture2D(desc);

            var stagingDesc = desc;
            stagingDesc.Usage = ResourceUsage.Staging;
            stagingDesc.BindFlags = BindFlags.None;
            stagingDesc.CPUAccessFlags = CpuAccessFlags.Read;
            _stagingTex = _device.CreateTexture2D(stagingDesc);

            using var dxgi = _rgbaTex.QueryInterface<IDXGISurface>();
            _winrtSurface = Direct3DInterop.CreateSurface(dxgi.NativePointer);
            _texW = w; _texH = h;
            Log.Info($"render target sized {w}x{h}");
        }

        public void Dispose()
        {
            _running = false;
            try { _player?.Dispose(); } catch { }
            _rgbaTex?.Dispose(); _stagingTex?.Dispose();
            _context?.Dispose(); _device?.Dispose();
        }
    }
}
