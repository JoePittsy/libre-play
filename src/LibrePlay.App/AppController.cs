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
        private int _pendingWidth, _pendingHeight;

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
            Video.TryInitialize();
            await _receiver.StartListeners(_cts.Token).ConfigureAwait(false);
            await _receiver.StartMdnsAsync(advertiseAddress).ConfigureAwait(false);
            _watchdog.Start();
        }

        public async Task RestartMdnsAsync(IPAddress advertiseAddress)
        {
            await _receiver.StartMdnsAsync(advertiseAddress).ConfigureAwait(false);
        }

        private void OnH264(object sender, H264Data data)
        {
            // First frame (or first after a reset): (re)start the decode pipeline with the
            // stream's dimensions, on the UI thread, then forward frames.
            if (!_pipelineStarted)
            {
                _pendingWidth = data.Width > 0 ? data.Width : 1920;
                _pendingHeight = data.Height > 0 ? data.Height : 1080;
                _pipelineStarted = true;
                _dispatcher.BeginInvoke(() =>
                {
                    Video.Start(_pendingWidth, _pendingHeight);
                    SetState(ConnectionState.Connected);
                });
            }
            Video.Enqueue(data);
        }

        private void Watchdog_Tick(object sender, EventArgs e)
        {
            Stats.Tick();
            var snap = Stats.Snapshot();
            // If we had a live session but frames stopped for >3s, reset to waiting.
            if (State == ConnectionState.Connected && snap.MsSinceLastFrame > 3000)
            {
                _pipelineStarted = false;
                Video.Stop();
                Stats.Reset();
                SetState(ConnectionState.Idle);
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
