using System;
using System.Linq;
using System.Net;
using System.Windows;
using System.Windows.Threading;
using AirPlay.Models.Configs;
using LibrePlay.App.Diagnostics;
using LibrePlay.App.Firewall;
using LibrePlay.App.Settings;

namespace LibrePlay.App
{
    public partial class MainWindow : Window
    {
        private AppSettings _settings;
        private AppController _controller;
        private DispatcherTimer _statsTimer;
        private WindowState _preFullscreenState = WindowState.Normal;
        private bool _isFullscreen;
        private bool _diagVisible = true;

        public MainWindow()
        {
            InitializeComponent();
            Loaded += OnLoaded;
            Closing += OnClosing;
            KeyDown += (s, e) => { if (e.Key == System.Windows.Input.Key.F11) ToggleFullscreen(); };
        }

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            _settings = AppSettings.Load();
            ApplyWindowSettings();

            CmbAdapter.ItemsSource = DiagnosticsService.GetAdapterChoices();
            SelectSavedAdapter();

            var config = new AirPlayReceiverConfig
            {
                Instance = string.IsNullOrWhiteSpace(_settings.DeviceName) ? "LibrePlay" : _settings.DeviceName,
                AirTunesPort = 5000,
                AirPlayPort = 7000,
                // Distinct from the placeholder used by the self-tests (11:22:33:44:55:66) so
                // iOS never merges the app's device identity with a stale test advertisement.
                DeviceMacAddress = "A2:1B:9E:44:55:66",
            };

            _controller = new AppController(Dispatcher, config);
            _controller.BitmapReady += bmp =>
            {
                VideoImage.Source = bmp;
                Log.Info($"VideoImage.Source set: {bmp?.PixelWidth}x{bmp?.PixelHeight}; " +
                         $"VideoImage {VideoImage.ActualWidth:F0}x{VideoImage.ActualHeight:F0} vis={VideoImage.IsVisible} " +
                         $"overlay={Overlay.Visibility}");
            };
            _controller.ConnectionStateChanged += OnConnectionStateChanged;

            try
            {
                await _controller.StartAsync(SelectedAdapterAddress());
                TxtStatus.Text = $"Advertising as \"{config.Instance}\" — waiting for an iPhone.";
            }
            catch (Exception ex)
            {
                TxtStatus.Text = "Failed to start receiver: " + ex.Message;
            }

            TxtVideo.Text = (_controller.VideoAvailable
                ? "Media Foundation H.264 decoder ready (MediaStreamSource, BufferTime=0, real-time)."
                : "Video pipeline unavailable: " + _controller.VideoInitError + "\nThe app still advertises and shows diagnostics.")
                + "\nRenderer: " + _controller.Video.RendererDescription
                + "\nAudio: " + _controller.AudioStatus
                + "\n\nLog: " + (Log.LogPath ?? "(disabled)");

            _statsTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
            _statsTimer.Tick += (s2, e2) => UpdateStats();
            _statsTimer.Start();

            RefreshDiagnostics();
            FirstRunFirewall(config);
        }

        private void FirstRunFirewall(AirPlayReceiverConfig config)
        {
            if (_settings.FirewallSetupDone) return;
            _settings.FirewallSetupDone = true;
            _settings.Save();

            if (FirewallHelper.RulesExist()) return;

            if (FirewallHelper.IsElevated())
            {
                var r = FirewallHelper.EnsureRules(config.AirTunesPort, config.AirPlayPort);
                MessageBox.Show(this, r.Message, "LibrePlay — first run",
                    MessageBoxButton.OK, r.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
            }
            else
            {
                MessageBox.Show(this,
                    "LibrePlay needs an inbound Windows Firewall exception so your iPhone can reach it:\n\n" +
                    $"  • UDP 5353 (mDNS discovery)\n  • TCP + UDP {config.AirTunesPort} and {config.AirPlayPort} (AirPlay)\n\n" +
                    "LibrePlay isn't running as Administrator, so it can't create these automatically. " +
                    "Either re-launch as Administrator and use the diagnostics panel's " +
                    "\"Create firewall rules\" button, or add the rules manually.\n\n" +
                    "If Windows already prompted you to allow LibrePlay on private networks, you can ignore this.",
                    "LibrePlay — firewall", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            RefreshDiagnostics();
        }

        private void OnConnectionStateChanged(ConnectionState state)
        {
            Log.Info("UI connection state -> " + state);
            if (state == ConnectionState.Connected)
            {
                Overlay.Visibility = Visibility.Collapsed;
                TxtStatus.Text = "Connected — mirroring.";
            }
            else
            {
                Overlay.Visibility = Visibility.Visible;
                OverlayText.Text = "Device disconnected. Waiting for an iPhone… " +
                                   "open Control Centre ▸ Screen Mirroring ▸ LibrePlay";
                TxtStatus.Text = "Waiting for an iPhone.";
                VideoImage.Source = null;
            }
        }

        private void UpdateStats()
        {
            if (_controller == null) return;
            var s = _controller.Stats.Snapshot();
            TxtStats.Text =
                $"Resolution : {(s.Width > 0 ? $"{s.Width}x{s.Height}" : "-")}\n" +
                $"Bitrate    : {s.BitrateMbps:F1} Mbps\n" +
                $"Decode lat : {s.DecodeLatencyMs:F1} ms\n" +
                $"Frames     : {s.FramesDecoded} decoded, {s.FramesDropped} dropped\n" +
                $"Last frame : {(s.MsSinceLastFrame < 0 ? "-" : s.MsSinceLastFrame + " ms ago")}";
            FairPlayNotice.Visibility = s.FairPlayProtectedSuspected ? Visibility.Visible : Visibility.Collapsed;
        }

        // ---- Diagnostics -----------------------------------------------------------------
        private void RefreshDiagnostics()
        {
            var snap = DiagnosticsService.Inspect();

            if (snap.Profiles.Count == 0)
            {
                TxtProfile.Text = "Could not read the network profile.";
                BtnFixProfile.Visibility = Visibility.Collapsed;
            }
            else
            {
                TxtProfile.Text = string.Join("\n", snap.Profiles.Select(p =>
                    $"{p.Name} [{p.InterfaceAlias}] : {p.Category}" + (p.IsPublic ? "  ⚠ blocks discovery" : "")));
                BtnFixProfile.Visibility = snap.AnyPublicProfile ? Visibility.Visible : Visibility.Collapsed;
            }

            TxtVpn.Text = snap.VirtualAdapterWarnings.Count == 0
                ? "No VPN/virtual adapters detected."
                : string.Join("\n\n", snap.VirtualAdapterWarnings);

            TxtFirewall.Text = snap.FirewallStatus;
        }

        private void OnRefreshDiag(object sender, RoutedEventArgs e) => RefreshDiagnostics();

        private void OnFixProfile(object sender, RoutedEventArgs e)
        {
            var pub = NetworkProfileHelper.GetProfiles().FirstOrDefault(p => p.IsPublic);
            if (pub == null) { RefreshDiagnostics(); return; }
            var (ok, msg) = NetworkProfileHelper.SetPrivate(pub.InterfaceAlias);
            MessageBox.Show(this, msg, "Network profile", MessageBoxButton.OK,
                ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
            RefreshDiagnostics();
        }

        private void OnCreateFirewall(object sender, RoutedEventArgs e)
        {
            var r = FirewallHelper.EnsureRules(_controller?.Config.AirTunesPort ?? 5000,
                                               _controller?.Config.AirPlayPort ?? 7000);
            MessageBox.Show(this, r.Message, "Windows Firewall", MessageBoxButton.OK,
                r.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
            RefreshDiagnostics();
        }

        private async void OnAdapterChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (_controller == null) return;
            var choice = CmbAdapter.SelectedItem as AdapterChoice;
            _settings.PreferredAdapter = choice?.Address?.ToString();
            try { await _controller.RestartMdnsAsync(choice?.Address); TxtStatus.Text = "Re-advertising on selected adapter…"; }
            catch (Exception ex) { TxtStatus.Text = "mDNS restart failed: " + ex.Message; }
        }

        private IPAddress SelectedAdapterAddress() => (CmbAdapter.SelectedItem as AdapterChoice)?.Address;

        private void SelectSavedAdapter()
        {
            var items = CmbAdapter.ItemsSource.Cast<AdapterChoice>().ToList();
            var match = items.FirstOrDefault(a => a.Address?.ToString() == _settings.PreferredAdapter);
            CmbAdapter.SelectedItem = match ?? items.FirstOrDefault();
        }

        // ---- Window chrome ---------------------------------------------------------------
        private void OnFullscreen(object sender, RoutedEventArgs e) => ToggleFullscreen();

        private void ToggleFullscreen()
        {
            if (!_isFullscreen)
            {
                _preFullscreenState = WindowState;
                WindowStyle = WindowStyle.None;
                ResizeMode = ResizeMode.NoResize;
                WindowState = WindowState.Maximized;
                DiagPanel.Visibility = Visibility.Collapsed;
                _isFullscreen = true;
            }
            else
            {
                WindowStyle = WindowStyle.SingleBorderWindow;
                ResizeMode = ResizeMode.CanResize;
                WindowState = _preFullscreenState;
                DiagPanel.Visibility = _diagVisible ? Visibility.Visible : Visibility.Collapsed;
                _isFullscreen = false;
            }
        }

        private void OnRotate(object sender, RoutedEventArgs e)
        {
            _settings.RotationDegrees = (_settings.RotationDegrees + 90) % 360;
            ApplyRotation();
        }

        private void ApplyRotation()
        {
            // LayoutTransform so the rotated image is measured and Stretch=Uniform still fits it.
            VideoImage.LayoutTransform = _settings.RotationDegrees == 0
                ? System.Windows.Media.Transform.Identity
                : new System.Windows.Media.RotateTransform(_settings.RotationDegrees);
        }

        private void OnAlwaysOnTop(object sender, RoutedEventArgs e)
        {
            Topmost = ChkTop.IsChecked == true;
            _settings.AlwaysOnTop = Topmost;
        }

        private void OnToggleDiag(object sender, RoutedEventArgs e)
        {
            _diagVisible = !_diagVisible;
            DiagPanel.Visibility = _diagVisible ? Visibility.Visible : Visibility.Collapsed;
            BtnDiag.Content = _diagVisible ? "Diagnostics ▸" : "◂ Diagnostics";
            _settings.DiagnosticsExpanded = _diagVisible;
        }

        private void ApplyWindowSettings()
        {
            if (!double.IsNaN(_settings.WindowLeft)) Left = _settings.WindowLeft;
            if (!double.IsNaN(_settings.WindowTop)) Top = _settings.WindowTop;
            if (_settings.WindowWidth > 100) Width = _settings.WindowWidth;
            if (_settings.WindowHeight > 100) Height = _settings.WindowHeight;
            Topmost = _settings.AlwaysOnTop;
            ChkTop.IsChecked = _settings.AlwaysOnTop;
            _diagVisible = _settings.DiagnosticsExpanded;
            DiagPanel.Visibility = _diagVisible ? Visibility.Visible : Visibility.Collapsed;
            ApplyRotation();
        }

        private void OnClosing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (!_isFullscreen && WindowState == WindowState.Normal)
            {
                _settings.WindowLeft = Left;
                _settings.WindowTop = Top;
                _settings.WindowWidth = Width;
                _settings.WindowHeight = Height;
            }
            _settings.Save();
            _controller?.Dispose();
        }
    }
}
