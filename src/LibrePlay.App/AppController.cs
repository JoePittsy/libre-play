using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using AirPlay;
using AirPlay.Models;
using AirPlay.Models.Configs;
using LibrePlay.App.Diagnostics;
using LibrePlay.App.Video;

namespace LibrePlay.App
{
    public enum ConnectionState { Idle, Connected }

    /// <summary>
    /// Owns the receiver + video pipeline lifecycle, forwards decoded H.264 to the renderer, and
    /// implements auto-reconnect: when the sender's frames stop, the pipeline resets to a waiting
    /// state while the receiver keeps advertising, and it restarts automatically on the next frame.
    /// </summary>
    public sealed class AppController : IDisposable
    {
        private readonly Dispatcher _dispatcher;
        private readonly AirPlayReceiver _receiver;
        private readonly CancellationTokenSource _cts = new();
        private readonly DispatcherTimer _watchdog;

        public VideoStats Stats { get; } = new VideoStats();
        public VideoPipeline Video { get; }
        public AirPlayReceiverConfig Config { get; }
        public ConnectionState State { get; private set; } = ConnectionState.Idle;

        public event Action<ConnectionState> ConnectionStateChanged;
        public event Action<System.Windows.Media.Imaging.WriteableBitmap> BitmapReady;

        private volatile bool _pipelineStarted;

        public AppController(Dispatcher dispatcher, AirPlayReceiverConfig config)
        {
            _dispatcher = dispatcher;
            Config = config;
            _receiver = new AirPlayReceiver(config);
            Video = new VideoPipeline(dispatcher, Stats);
            Video.BitmapCreated += bmp => _dispatcher.Invoke(() => BitmapReady?.Invoke(bmp));

            _receiver.OnH264DataReceived += OnH264;

            // Mirroring audio: fdk-aac decodes AAC-ELD in the protocol layer; we play the PCM.
            _receiver.AacLibraryPath = System.IO.Path.Combine(
                System.IO.Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory, "libfdk-aac-2.dll");
            _audio = new Audio.AudioPlayer();
            _receiver.OnPCMDataReceived += (s, pcm) =>
            {
                if (pcm.Data != null) _audio.EnqueuePcm16(pcm.Data, pcm.Data.Length);
            };

            // AirPlay-video ("AirPlay just this video"): drive a MF URL player into the renderer.
            _videoPlayer = new Video.AirPlayVideoPlayer((bgra, w, h) => Video.PresentExternalFrame(bgra, w, h));
            _receiver.StartVideoRequested += (url, pos) => _dispatcher.BeginInvoke(() =>
            {
                Log.Info($"AirPlay-video requested: {url}");
                _pipelineStarted = false;
                Video.Reset();               // stop the mirroring decoder; video takes the screen
                _videoMode = true;
                _videoPlayer.Start(url, pos);
                SetState(ConnectionState.Connected);
            });
            _receiver.StopVideoRequested += () => _dispatcher.BeginInvoke(() =>
            {
                Log.Info("AirPlay-video stop");
                _videoPlayer.Stop();
                _videoMode = false;
                SetState(ConnectionState.Idle);
            });
            _receiver.SetRateRequested += r => _videoPlayer.SetRate(r);
            _receiver.ScrubRequested += p => _videoPlayer.Scrub(p);
            _receiver.PlaybackInfoProvider = () => _videoMode ? _videoPlayer.GetInfo() : default;

            _watchdog = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
            _watchdog.Tick += Watchdog_Tick;
        }

        private readonly Video.AirPlayVideoPlayer _videoPlayer;
        private readonly Audio.AudioPlayer _audio;
        private volatile bool _videoMode;

        public bool AudioAvailable => _audio.Available;
        public string AudioStatus => _audio.Available
            ? "On (WinRT AudioGraph)"
            : (System.IO.File.Exists(_receiver.AacLibraryPath)
                ? "Audio device unavailable: " + _audio.InitError
                : "Off — libfdk-aac-2.dll not found next to the exe (mirroring audio needs it)");

        public bool VideoAvailable => Video.IsAvailable;
        public string VideoInitError => Video.InitError;

        public async Task StartAsync(IPAddress advertiseAddress)
        {
            // Decode pipeline is created lazily on the first frame (with the stream's real
            // dimensions); here we only probe that the D3D11/decoder stack is available.
            Video.TryInitialize();
            await _audio.InitializeAsync().ConfigureAwait(false);
            await _receiver.StartListeners(_cts.Token).ConfigureAwait(false);
            await _receiver.StartMdnsAsync(advertiseAddress).ConfigureAwait(false);
            _watchdog.Start();
            Log.Info("Receiver started, listeners + mDNS up");
        }

        public async Task RestartMdnsAsync(IPAddress advertiseAddress)
        {
            await _receiver.StartMdnsAsync(advertiseAddress).ConfigureAwait(false);
        }

        private void OnH264(object sender, H264Data data)
        {
            if (_videoMode)
            {
                // Mirroring resumed while an AirPlay-video was playing — hand the screen back.
                _videoMode = false;
                try { _videoPlayer.Stop(); } catch { }
            }
            if (!_pipelineStarted)
            {
                _pipelineStarted = true;
                Log.Info($"first H.264 frame: {data.Width}x{data.Height} type={data.FrameType} len={data.Data?.Length}");
                SetState(ConnectionState.Connected);
            }
            Video.Enqueue(data);
        }

        private int _memTick;
        private void Watchdog_Tick(object sender, EventArgs e)
        {
            Stats.Tick();

            // Memory safety valve. The live set is tiny, but 60fps LOH-sized video buffers can
            // out-run the GC and let the heap balloon transiently. If the managed heap climbs past
            // a generous ceiling, force a compacting LOH collection. This only ever fires under a
            // real burst (e.g. an orientation change), never in the steady-state present path, so
            // it can't reintroduce frame latency. It is a hard backstop against the runaway growth
            // that made the machine unusable — bytes, not just a hope the GC keeps up.
            const long HeapValveBytes = 600L * 1024 * 1024;
            if (GC.GetTotalMemory(false) > HeapValveBytes)
            {
                try
                {
                    System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
                        System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect(2, GCCollectionMode.Forced, blocking: false);
                    Log.Info($"mem valve: heap exceeded {HeapValveBytes / 1048576}MB, forced LOH-compacting GC");
                }
                catch { }
            }

            // Memory telemetry every ~10s so a long real session's growth curve is captured
            // (working set vs GC heap tells us managed-vs-native; correlate with state/frames).
            if (++_memTick % 10 == 0)
            {
                try
                {
                    var p = System.Diagnostics.Process.GetCurrentProcess(); p.Refresh();
                    var s2 = Stats.Snapshot();
                    Log.Info($"mem: workingSet={p.WorkingSet64 / 1048576}MB private={p.PrivateMemorySize64 / 1048576}MB " +
                             $"gcHeap={GC.GetTotalMemory(false) / 1048576}MB threads={p.Threads.Count} " +
                             $"state={State} audioMode={_videoMode} frames={s2.FramesDecoded}");
                }
                catch { }
            }

            var snap = Stats.Snapshot();
            // Video playback controls its own lifecycle (via /stop); don't reset under it.
            if (_videoMode) return;
            // If we had a live session but frames stopped for >5s, reset to waiting.
            if (State == ConnectionState.Connected && snap.MsSinceLastFrame > 5000)
            {
                _pipelineStarted = false;
                Video.Reset();
                SetState(ConnectionState.Idle);
                Log.Info("sender idle > 5s, reset to waiting");
            }
        }

        private void SetState(ConnectionState s)
        {
            if (State == s) return;
            State = s;
            _dispatcher.BeginInvoke(() => ConnectionStateChanged?.Invoke(s));
        }

        public void Dispose()
        {
            try { _watchdog.Stop(); } catch { }
            try { _cts.Cancel(); } catch { }
            try { _receiver.StopMdns(); } catch { }
            try { _videoPlayer.Dispose(); } catch { }
            try { _audio.Dispose(); } catch { }
            Video.Dispose();
            _cts.Dispose();
        }
    }
}
