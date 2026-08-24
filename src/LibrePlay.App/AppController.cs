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
        public event Action<System.Windows.Media.ImageSource> BitmapReady;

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
                if (pcm.Data != null && pcm.Data.Length > 0)
                {
                    System.Threading.Interlocked.Increment(ref _pcmPackets);
                    System.Threading.Interlocked.Add(ref _pcmBytes, pcm.Data.Length);
                    _audio.EnqueuePcm16(pcm.Data, pcm.Data.Length);
                }
            };

            // AirPlay-video ("AirPlay just this video"): drive a MF URL player into the renderer.
            // Direct-URL video carries its audio inside the stream, so the player decodes it and
            // hands us PCM to play through the same AudioGraph the mirroring path uses.
            _videoPlayer = new Video.AirPlayVideoPlayer(
                (bgra, w, h) => Video.PresentExternalFrame(bgra, w, h),
                (pcm, len) =>
                {
                    System.Threading.Interlocked.Increment(ref _pcmPackets);
                    System.Threading.Interlocked.Add(ref _pcmBytes, len);
                    _audio.EnqueuePcm16(pcm, len);
                },
                onAudioReset: () => _audio.Reset());
            _receiver.StartVideoRequested += (url, pos) => _dispatcher.BeginInvoke(() =>
            {
                Log.Info($"AirPlay-video requested: {url}");
                _pipelineStarted = false;
                Video.Reset();               // stop the mirroring decoder; video takes the screen
                // Buffered media wants depth + continuity, not the mirroring live-edge trim
                // (which was discarding the reader's audio bursts). Switch clears stale PCM.
                _audio.SetStrategy(Audio.AudioStrategy.Buffered);
                _audio.Hold = false;         // a fresh /play always starts audible
                _audio.Reset();              // and with no stale PCM from a previous URL
                _videoMode = true;
                _videoPlayer.Start(url, pos);
                SetState(ConnectionState.Connected);
            });
            _receiver.StopVideoRequested += () => _dispatcher.BeginInvoke(() =>
            {
                Log.Info("AirPlay-video stop");
                _videoPlayer.Stop();
                _audio.SetStrategy(Audio.AudioStrategy.LiveEdge);
                _videoMode = false;
                SetState(ConnectionState.Idle);
            });
            _receiver.SetRateRequested += r =>
            {
                _videoPlayer.SetRate(r);
                // Pause holds the buffered audio in place (silence without consuming the ring)
                // so pause/resume stays in sync instead of audio draining on ahead.
                if (_videoMode) _audio.Hold = r <= 0.001;
            };
            _receiver.ScrubRequested += p => _videoPlayer.Scrub(p);
            _receiver.PlaybackInfoProvider = () => _videoMode ? _videoPlayer.GetInfo() : default;

            _watchdog = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
            _watchdog.Tick += Watchdog_Tick;

            // The memory valve/telemetry MUST NOT live on the UI dispatcher: while mirroring pegs
            // the UI thread with WritePixels, a Background-priority DispatcherTimer is starved and
            // never ticks — which is exactly why the earlier valve only fired AFTER casting stopped
            // and the heap ran to 12-18GB unchecked in between. A threadpool timer fires regardless
            // of UI load, so the valve runs during the firehose, when it's actually needed.
            _memTimer = new System.Threading.Timer(_ => MemTick(), null,
                TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        }

        private readonly System.Threading.Timer _memTimer;
        private int _memValveBusy;
        private static readonly long _memValveThresholdBytes = ResolveMemValveThreshold();

        private static long ResolveMemValveThreshold()
        {
            var s = Environment.GetEnvironmentVariable("LIBREPLAY_MEMVALVE_MB");
            if (s != null && long.TryParse(s, out var mb) && mb >= 0) return mb * 1024 * 1024;
            return 1024L * 1024 * 1024; // default 1 GB
        }

        private readonly Video.AirPlayVideoPlayer _videoPlayer;
        private readonly Audio.AudioPlayer _audio;
        private volatile bool _videoMode;
        private long _pcmPackets, _pcmBytes;

        /// <summary>The protocol receiver (hub uses it to rename the advertised instance).</summary>
        public AirPlayReceiver Receiver => _receiver;

        /// <summary>Dev/demo: inject a synthetic H.264 frame as if the phone sent it (drives the
        /// exact same connect/present path). Used by LIBREPLAY_DEMO for UI work without a phone.</summary>
        public void InjectDemoFrame(H264Data data) => OnH264(this, data);

        public bool AudioAvailable => _audio.Available;
        /// <summary>Audio is off specifically because the fdk-aac DLL isn't present (vs. a device
        /// error) — the hub offers a one-click install in that case.</summary>
        public bool AudioCodecMissing => !System.IO.File.Exists(_receiver.AacLibraryPath);
        public string AacLibraryPath => _receiver.AacLibraryPath;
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
                try { _audio.SetStrategy(Audio.AudioStrategy.LiveEdge); } catch { }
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

        /// <summary>
        /// Memory valve + telemetry, on a threadpool timer (NOT the UI dispatcher) so it keeps
        /// firing while the UI thread is saturated by mirroring — the exact window the heap runs
        /// away in. A heap dump proved the multi-GB is all collectable garbage (a blocking GC drops
        /// the process from 10.7GB to 103MB instantly), so above a 1GB threshold we do a blocking,
        /// LOH-compacting collection. Light content (small frames) never crosses the threshold and
        /// so never pays a GC pause; only heavy video does, trading a brief occasional pause for a
        /// bounded heap instead of a frozen machine.
        /// </summary>
        private void MemTick()
        {
            // Re-entrancy guard: a blocking GC can outlast the 1s period.
            if (System.Threading.Interlocked.Exchange(ref _memValveBusy, 1) == 1) return;
            try
            {
                // Threshold overridable via env var for diagnostics (0 = valve disabled so a heap
                // dump can capture the real growth). Default 1 GB.
                long HeapValveBytes = _memValveThresholdBytes;
                if (HeapValveBytes > 0 && GC.GetTotalMemory(false) > HeapValveBytes)
                {
                    try
                    {
                        System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
                            System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                        long before = GC.GetTotalMemory(false);
                        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
                        long after = GC.GetTotalMemory(true);
                        Log.Info($"mem valve: heap {before / 1048576}MB -> {after / 1048576}MB (blocking LOH-compacting GC)");
                    }
                    catch { }
                }

                // Telemetry every ~10s so a real session's growth curve is captured.
                if (++_memTick % 10 == 0)
                {
                    try
                    {
                        var p = System.Diagnostics.Process.GetCurrentProcess(); p.Refresh();
                        var s2 = Stats.Snapshot();
                        Log.Info($"mem: workingSet={p.WorkingSet64 / 1048576}MB private={p.PrivateMemorySize64 / 1048576}MB " +
                                 $"gcHeap={GC.GetTotalMemory(false) / 1048576}MB threads={p.Threads.Count} " +
                                 $"state={State} videoMode={_videoMode} frames={s2.FramesDecoded}");

                        // Per-generation breakdown localises the growth without an external dump:
                        // which heap is ballooning (Gen2 = promoted/rooted, LOH = big arrays, POH =
                        // pinned) tells us the object shape. Also log the total allocation rate.
                        var gi = GC.GetGCMemoryInfo();
                        var gens = gi.GenerationInfo;
                        string genStr = "";
                        string[] names = { "gen0", "gen1", "gen2", "loh", "poh" };
                        for (int i = 0; i < gens.Length && i < names.Length; i++)
                            genStr += $" {names[i]}={gens[i].SizeAfterBytes / 1048576}MB";
                        Log.Info($"gc: heapSize={gi.HeapSizeBytes / 1048576}MB frag={gi.FragmentedBytes / 1048576}MB" +
                                 genStr + $" allocated={GC.GetTotalAllocatedBytes(false) / 1048576}MB gen2coll={GC.CollectionCount(2)}");

                        // Audio throughput: confirms PCM is actually flowing (not just that the
                        // listener started) and that the graph is consuming it. quanta rising with
                        // pcmPackets = healthy playback; err names a fill fault if audio is silent.
                        Log.Info($"audio: available={_audio.Available} strategy={_audio.Strategy} hold={_audio.Hold} " +
                                 $"pcmPackets={System.Threading.Interlocked.Read(ref _pcmPackets)} " +
                                 $"pcmKB={System.Threading.Interlocked.Read(ref _pcmBytes) / 1024} quantaServed={_audio.QuantaServed} " +
                                 $"buffered={_audio.BufferedMs:F0}ms lastErr={_audio.LastQuantumError ?? "none"}");
                        // RAOP jitter buffer: received vs delivered/skipped/waited exposes packet
                        // loss and whether the resend-window skip is keeping audio flowing.
                        Log.Info($"raop: received={AirPlay.Listeners.AudioListener.AudioReceived} " +
                                 $"delivered={AirPlay.Listeners.AudioListener.AudioDelivered} " +
                                 $"skipped={AirPlay.Listeners.AudioListener.AudioSkipped} " +
                                 $"waited={AirPlay.Listeners.AudioListener.AudioWaited}");
                    }
                    catch { }
                }
            }
            finally { System.Threading.Interlocked.Exchange(ref _memValveBusy, 0); }
        }

        private void Watchdog_Tick(object sender, EventArgs e)
        {
            Stats.Tick();

            var snap = Stats.Snapshot();
            // Video playback controls its own lifecycle (via /stop); don't reset under it.
            if (_videoMode) return;
            // A frame pause is NOT a disconnect: iOS stops sending frames while the screen is
            // static, then resumes with plain P-frames. Resetting on idle disposed the decoder
            // mid-session, and the fresh one could never decode again (SPS/PPS + IDR only arrive
            // at session start) — an endless "reset → black → reset" loop on quiet screens.
            // Reset only once the mirroring connection is actually gone (plus a long fallback
            // for zombie half-open sockets a dead phone can leave behind).
            if (State == ConnectionState.Connected &&
                ((snap.MsSinceLastFrame > 5000 && !_receiver.MirroringClientConnected) ||
                 snap.MsSinceLastFrame > 60000))
            {
                _pipelineStarted = false;
                Video.Reset();
                SetState(ConnectionState.Idle);
                Log.Info($"sender gone (idle {snap.MsSinceLastFrame / 1000}s, " +
                         $"connected={_receiver.MirroringClientConnected}), reset to waiting");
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
            try { _memTimer?.Dispose(); } catch { }
            try { _cts.Cancel(); } catch { }
            try { _receiver.StopMdns(); } catch { }
            try { _videoPlayer.Dispose(); } catch { }
            try { _audio.Dispose(); } catch { }
            Video.Dispose();
            _cts.Dispose();
        }
    }
}
