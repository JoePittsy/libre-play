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

            _watchdog = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
            _watchdog.Tick += Watchdog_Tick;
        }

        public bool VideoAvailable => Video.IsAvailable;
        public string VideoInitError => Video.InitError;

        public async Task StartAsync(IPAddress advertiseAddress)
        {
            // Decode pipeline is created lazily on the first frame (with the stream's real
            // dimensions); here we only probe that the D3D11/decoder stack is available.
            Video.TryInitialize();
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
            if (!_pipelineStarted)
            {
                _pipelineStarted = true;
                Log.Info($"first H.264 frame: {data.Width}x{data.Height} type={data.FrameType} len={data.Data?.Length}");
                SetState(ConnectionState.Connected);
            }
            Video.Enqueue(data);
        }

        private void Watchdog_Tick(object sender, EventArgs e)
        {
            Stats.Tick();
            var snap = Stats.Snapshot();
            // If we had a live session but frames stopped for >3s, reset to waiting.
            if (State == ConnectionState.Connected && snap.MsSinceLastFrame > 5000)
            {
                _pipelineStarted = false;
                Video.Reset();     // keep decoder warm; iOS re-sends SPS/IDR on reconnect
                SetState(ConnectionState.Idle);
                Log.Info("sender idle > 3s, reset to waiting");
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
            Video.Dispose();
            _cts.Dispose();
        }
    }
}
