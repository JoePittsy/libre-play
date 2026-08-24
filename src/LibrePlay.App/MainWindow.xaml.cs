using System;
using System.Linq;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using AirPlay.Models.Configs;
using LibrePlay.App.Diagnostics;
using LibrePlay.App.Firewall;
using LibrePlay.App.Settings;

namespace LibrePlay.App
{
    /// <summary>
    /// The Hub: status, receiver settings and guided health checks. The mirrored screen itself
    /// lives in its own borderless <see cref="ViewerWindow"/> — research across AirServer /
    /// Reflector / LonelyScreen users shows the #1 complaint is "it won't connect and the app
    /// gives no help", so the Hub's job is to make readiness and fixes obvious at a glance.
    /// </summary>
    public partial class MainWindow : Window
    {
        private AppSettings _settings;
        private AppController _controller;
        private ViewerWindow _viewer;
        private IosControl.IosControlManager _iosControl;
        private DispatcherTimer _statsTimer;
        private Storyboard _pulse;
        private bool _suppressNameEvent;

        // health-check rows (built in code so rows stay data-driven)
        private CheckRow _rowProfile, _rowVpn, _rowFirewall, _rowVideo, _rowAudio;

        public MainWindow()
        {
            InitializeComponent();
            Ui.WindowFx.Apply(this);
            Loaded += OnLoaded;
            Closing += OnClosingWindow;
        }

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            _settings = AppSettings.Load();
            ApplyWindowSettings();
            BuildCheckRows();
            StartPulse();

            _suppressNameEvent = true;
            TxtName.Text = string.IsNullOrWhiteSpace(_settings.DeviceName) ? "LibrePlay" : _settings.DeviceName;
            _suppressNameEvent = false;

            CmbAdapter.ItemsSource = DiagnosticsService.GetAdapterChoices();
            SelectSavedAdapter();
            PopulateResolutions();

            TxtVersion.Text = "LibrePlay " +
                (System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0");

            var config = new AirPlayReceiverConfig
            {
                Instance = TxtName.Text,
                AirTunesPort = 5000,
                AirPlayPort = 7000,
                DisplayWidth = _settings.DisplayWidth,
                DisplayHeight = _settings.DisplayHeight,
                // Distinct from the placeholder used by the self-tests (11:22:33:44:55:66) so
                // iOS never merges the app's device identity with a stale test advertisement.
                DeviceMacAddress = "A2:1B:9E:44:55:66",
            };

            _controller = new AppController(Dispatcher, config);
            _controller.Receiver.PinRequired = _settings.RequirePin;
            TglPin.IsChecked = _settings.RequirePin;
            _controller.Receiver.PinGenerated += pin => Dispatcher.BeginInvoke(() => ShowPin(pin));
            _viewer = new ViewerWindow(_settings);
            _viewer.RotateRequested += OnViewerRotate;
            _viewer.ApplyRotation(_settings.RotationDegrees);
            _controller.Video.RotationDegrees = _settings.RotationDegrees;
            _viewer.IsVisibleChanged += (s2, e2) => UpdateHeroState(_controller.State);

            _controller.BitmapReady += bmp => _viewer.SetSource(bmp);
            // Swapchain present: viewer's child HWND → pipeline; pipeline announces GPU mode back.
            _viewer.GpuHost.HwndCreated += hwnd => _controller.Video.SetSwapChainTarget(hwnd, 1, 1);
            _viewer.GpuHost.PixelSizeChanged += (w, h) => _controller.Video.ResizeSwapChainTarget(w, h);
            _controller.Video.SwapChainPresentStarted += (w, h) => _viewer.ShowGpuVideo(w, h);
            _controller.ConnectionStateChanged += state => Dispatcher.BeginInvoke(() =>
            {
                UpdateHeroState(state);
                RefreshPipelineRows();    // cheap; full RefreshChecks shells out and would hitch here
                if (state == ConnectionState.Connected)
                {
                    HidePin();   // pairing done
                    if (!_viewer.IsVisible) _viewer.Show();
                    _viewer.Activate();
                }
                else
                {
                    _viewer.SavePlacement();
                    _viewer.Hide();
                    _viewer.ClearSource();
                }
            });

            try
            {
                await _controller.StartAsync(SelectedAdapterAddress());
                TxtStatus.Text = "";
            }
            catch (Exception ex)
            {
                TxtHeroTitle.Text = "Couldn't start";
                TxtHeroSub.Text = ex.Message;
                SetHeroColor((SolidColorBrush)FindResource("Bad"), pulse: false);
            }

            _statsTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
            _statsTimer.Tick += (s2, e2) => UpdateStats();
            _statsTimer.Start();

            SetupIosControl();

            RefreshChecks();
            FirstRunFirewall(config);
            MaybeStartDemo();
            var demoPin = Environment.GetEnvironmentVariable("LIBREPLAY_DEMO_PIN");
            if (!string.IsNullOrEmpty(demoPin)) ShowPin(demoPin);   // screenshot/demo only
        }

        // ---- hero -------------------------------------------------------------------------

        private void UpdateHeroState(ConnectionState state)
        {
            if (state == ConnectionState.Connected)
            {
                TxtHeroTitle.Text = "iPhone connected";
                SetHeroColor((SolidColorBrush)FindResource("Good"), pulse: false);
                BtnOpenViewer.Visibility = _viewer.IsVisible ? Visibility.Collapsed : Visibility.Visible;
            }
            else
            {
                TxtHeroTitle.Text = "Ready to connect";
                TxtHeroSub.Text = $"On your iPhone: Control Centre  ›  Screen Mirroring  ›  {TxtName.Text}";
                SetHeroColor((SolidColorBrush)FindResource("Accent"), pulse: true);
                BtnOpenViewer.Visibility = Visibility.Collapsed;
            }
        }

        private void SetHeroColor(SolidColorBrush brush, bool pulse)
        {
            HeroDot.Fill = brush;
            HeroRing.Stroke = brush;
            HeroGlow.Color = brush.Color;
            if (pulse) _pulse?.Begin(this, true);
            else { _pulse?.Stop(this); HeroRing.Opacity = 0; }
        }

        private void StartPulse()
        {
            // Sonar ping: the ring grows from the dot and fades, forever.
            var scaleX = new DoubleAnimation(1.0, 3.4, TimeSpan.FromSeconds(2.2)) { RepeatBehavior = RepeatBehavior.Forever };
            var scaleY = new DoubleAnimation(1.0, 3.4, TimeSpan.FromSeconds(2.2)) { RepeatBehavior = RepeatBehavior.Forever };
            var fade = new DoubleAnimation(0.8, 0.0, TimeSpan.FromSeconds(2.2)) { RepeatBehavior = RepeatBehavior.Forever };
            Storyboard.SetTarget(scaleX, HeroRing);
            Storyboard.SetTargetProperty(scaleX, new PropertyPath("RenderTransform.ScaleX"));
            Storyboard.SetTarget(scaleY, HeroRing);
            Storyboard.SetTargetProperty(scaleY, new PropertyPath("RenderTransform.ScaleY"));
            Storyboard.SetTarget(fade, HeroRing);
            Storyboard.SetTargetProperty(fade, new PropertyPath("Opacity"));
            _pulse = new Storyboard();
            _pulse.Children.Add(scaleX);
            _pulse.Children.Add(scaleY);
            _pulse.Children.Add(fade);
            _pulse.Begin(this, true);
        }

        private void UpdateStats()
        {
            if (_controller == null) return;
            var s = _controller.Stats.Snapshot();
            if (_controller.State == ConnectionState.Connected && s.Width > 0)
            {
                string info = $"{s.Width}×{s.Height}   ·   {s.Fps:F0} fps   ·   {s.BitrateMbps:F1} Mbps   ·   {s.DecodeLatencyMs:F0} ms";
                TxtHeroSub.Text = info;
                _viewer.UpdateInfo(info);
            }
            FairPlayNotice.Visibility = s.FairPlayProtectedSuspected ? Visibility.Visible : Visibility.Collapsed;
        }

        // ---- health checks ------------------------------------------------------------------

        private sealed class CheckRow
        {
            public Ellipse Dot;
            public TextBlock Title, Detail;
            public Button Action;
            public Border Root;
        }

        private void BuildCheckRows()
        {
            _rowProfile = AddCheckRow("Network profile", "Checking…", "Set to Private", OnFixProfile);
            _rowVpn = AddCheckRow("VPN & virtual adapters", "Checking…", null, null);
            _rowFirewall = AddCheckRow("Windows Firewall", "Checking…", "Allow LibrePlay", OnCreateFirewall);
            _rowVideo = AddCheckRow("Video decoder", "Checking…", null, null);
            _rowAudio = AddCheckRow("Mirroring audio", "Checking…", "Install codec", OnInstallAudioCodec);
        }

        private CheckRow AddCheckRow(string title, string detail, string action, RoutedEventHandler onAction)
        {
            var row = new CheckRow();
            var grid = new Grid { Margin = new Thickness(10, 9, 10, 9) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            row.Dot = new Ellipse
            {
                Width = 9, Height = 9,
                Fill = (Brush)FindResource("TextTertiary"),
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 5, 0, 0),
            };
            grid.Children.Add(row.Dot);

            var texts = new StackPanel();
            row.Title = new TextBlock { Text = title, Style = (Style)FindResource("Body") };
            row.Detail = new TextBlock { Text = detail, Style = (Style)FindResource("Secondary"), Margin = new Thickness(0, 1, 0, 0) };
            texts.Children.Add(row.Title);
            texts.Children.Add(row.Detail);
            Grid.SetColumn(texts, 1);
            grid.Children.Add(texts);

            if (action != null)
            {
                row.Action = new Button
                {
                    Content = action,
                    Style = (Style)FindResource("ModernButton"),
                    FontSize = 11,
                    Padding = new Thickness(10, 4, 10, 4),
                    VerticalAlignment = VerticalAlignment.Center,
                    Visibility = Visibility.Collapsed,
                    Margin = new Thickness(8, 0, 0, 0),
                };
                row.Action.Click += onAction;
                Grid.SetColumn(row.Action, 2);
                grid.Children.Add(row.Action);
            }

            row.Root = new Border { Child = grid };
            if (ChecksPanel.Children.Count > 0)
            {
                ChecksPanel.Children.Add(new Border
                {
                    Height = 1,
                    Background = (Brush)FindResource("CardBorder"),
                    Margin = new Thickness(10, 0, 10, 0),
                });
            }
            ChecksPanel.Children.Add(row.Root);
            return row;
        }

        private void SetRow(CheckRow row, string state /* good|warn|bad */, string detail, bool showAction = false)
        {
            row.Dot.Fill = (Brush)FindResource(state == "good" ? "Good" : state == "warn" ? "Warn" : "Bad");
            row.Detail.Text = detail;
            if (row.Action != null)
                row.Action.Visibility = showAction ? Visibility.Visible : Visibility.Collapsed;
        }

        private void RefreshChecks()
        {
            var snap = DiagnosticsService.Inspect();

            if (snap.Profiles.Count == 0)
                SetRow(_rowProfile, "warn", "Couldn't read the network profile.");
            else if (snap.AnyPublicProfile)
                SetRow(_rowProfile, "bad",
                    string.Join(", ", snap.Profiles.Where(p => p.IsPublic).Select(p => $"“{p.Name}”")) +
                    " is set to Public, which blocks discovery — your iPhone won’t see this PC.",
                    showAction: true);
            else
                SetRow(_rowProfile, "good", string.Join(", ", snap.Profiles.Select(p => $"{p.Name} (Private)")));

            if (snap.VirtualAdapterWarnings.Count == 0)
                SetRow(_rowVpn, "good", "None detected.");
            else
                SetRow(_rowVpn, "warn", snap.VirtualAdapterWarnings[0]);

            bool fwOk = FirewallHelper.RulesExist();
            SetRow(_rowFirewall, fwOk ? "good" : "warn",
                fwOk ? "Inbound rules are in place."
                     : "No LibrePlay rules found. If Windows already prompted you to allow LibrePlay, that also works.",
                showAction: !fwOk);

            RefreshPipelineRows();
        }

        /// <summary>Video/audio rows only — in-process reads, safe to call on every state change
        /// (unlike the system checks, which shell out to PowerShell/netsh).</summary>
        private void RefreshPipelineRows()
        {
            if (_controller == null) return;
            SetRow(_rowVideo, _controller.VideoAvailable ? "good" : "bad",
                _controller.VideoAvailable ? _controller.Video.RendererDescription
                                           : "Unavailable: " + _controller.VideoInitError);
            // Offer the one-click codec install only when audio is off *because the DLL is missing*.
            SetRow(_rowAudio, _controller.AudioAvailable ? "good" : "warn", _controller.AudioStatus,
                showAction: !_controller.AudioAvailable && _controller.AudioCodecMissing);
        }

        private void OnRefreshDiag(object sender, RoutedEventArgs e) => RefreshChecks();

        private void OnFixProfile(object sender, RoutedEventArgs e)
        {
            var pub = NetworkProfileHelper.GetProfiles().FirstOrDefault(p => p.IsPublic);
            if (pub == null) { RefreshChecks(); return; }
            var (ok, msg) = NetworkProfileHelper.SetPrivate(pub.InterfaceAlias);
            MessageBox.Show(this, msg, "Network profile", MessageBoxButton.OK,
                ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
            RefreshChecks();
        }

        private void OnCreateFirewall(object sender, RoutedEventArgs e)
        {
            var r = FirewallHelper.EnsureRules(_controller?.Config.AirTunesPort ?? 5000,
                                               _controller?.Config.AirPlayPort ?? 7000);
            MessageBox.Show(this, r.Message, "Windows Firewall", MessageBoxButton.OK,
                r.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
            RefreshChecks();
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
            // Not elevated: no scary modal on first run — the Firewall check row carries the
            // state and the fix button, and Windows' own allow-prompt usually covers it.
            RefreshChecks();
        }

        // ---- receiver settings ----------------------------------------------------------------

        private void OnNameChanged(object sender, TextChangedEventArgs e)
        {
            if (_suppressNameEvent || _settings == null) return;
            BtnApplyName.Visibility = TxtName.Text.Trim() != (_settings.DeviceName ?? "LibrePlay")
                ? Visibility.Visible : Visibility.Collapsed;
        }

        private async void OnApplyName(object sender, RoutedEventArgs e)
        {
            var name = TxtName.Text.Trim();
            if (string.IsNullOrEmpty(name)) { TxtName.Text = _settings.DeviceName ?? "LibrePlay"; return; }
            _settings.DeviceName = name;
            _settings.Save();
            BtnApplyName.Visibility = Visibility.Collapsed;
            try
            {
                _controller.Receiver.SetInstanceName(name);
                await _controller.RestartMdnsAsync(SelectedAdapterAddress());
                TxtStatus.Text = $"Now advertising as \"{name}\".";
                UpdateHeroState(_controller.State);
            }
            catch (Exception ex) { TxtStatus.Text = "Rename failed: " + ex.Message; }
        }

        private async void OnAdapterChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_controller == null) return;
            var choice = CmbAdapter.SelectedItem as AdapterChoice;
            _settings.PreferredAdapter = choice?.Address?.ToString();
            try { await _controller.RestartMdnsAsync(choice?.Address); TxtStatus.Text = "Re-advertising on the selected network…"; }
            catch (Exception ex) { TxtStatus.Text = "mDNS restart failed: " + ex.Message; }
        }

        private sealed record ResOption(string Label, int W, int H) { public override string ToString() => Label; }

        private void PopulateResolutions()
        {
            var opts = new[]
            {
                new ResOption("1080p — 1920 × 1080", 1920, 1080),
                new ResOption("720p — 1280 × 720", 1280, 720),
                new ResOption("1440p — 2560 × 1440", 2560, 1440),
                new ResOption("4K — 3840 × 2160", 3840, 2160),
                new ResOption("Portrait 1080 — 1080 × 1920", 1080, 1920),
            };
            CmbResolution.ItemsSource = opts;
            CmbResolution.SelectedItem =
                opts.FirstOrDefault(o => o.W == _settings.DisplayWidth && o.H == _settings.DisplayHeight) ?? opts[0];
        }

        private void OnResolutionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_controller == null || CmbResolution.SelectedItem is not ResOption r) return;
            _settings.DisplayWidth = r.W;
            _settings.DisplayHeight = r.H;
            _settings.Save();
            _controller.Receiver.SetDisplaySize(r.W, r.H);
            // /info is read by iOS on connect, so this applies to the NEXT mirroring session.
            TxtStatus.Text = _controller.State == ConnectionState.Connected
                ? $"Resolution set to {r.W}×{r.H} — reconnect the iPhone to apply."
                : $"Advertising {r.W}×{r.H}.";
        }

        private async void OnTogglePin(object sender, RoutedEventArgs e)
        {
            if (_controller == null) return;
            bool on = TglPin.IsChecked == true;
            _settings.RequirePin = on;
            _settings.Save();
            _controller.Receiver.PinRequired = on;
            if (!on) HidePin();
            try
            {
                // The pw/flags advertising changes, so re-advertise for iOS to pick it up.
                await _controller.RestartMdnsAsync(SelectedAdapterAddress());
                TxtStatus.Text = on
                    ? "PIN pairing on — your iPhone will ask for a code (experimental)."
                    : "PIN pairing off.";
            }
            catch (Exception ex) { TxtStatus.Text = "Couldn't re-advertise: " + ex.Message; }
        }

        private void ShowPin(string pin)
        {
            TxtPin.Text = pin;
            TxtPin2.Text = "Waiting for the iPhone to accept…";
            PinCard.Visibility = Visibility.Visible;
            Activate();   // bring the hub forward so the user sees the PIN
        }

        private void HidePin() => PinCard.Visibility = Visibility.Collapsed;

        private IPAddress SelectedAdapterAddress() => (CmbAdapter.SelectedItem as AdapterChoice)?.Address;

        private void SelectSavedAdapter()
        {
            var items = CmbAdapter.ItemsSource.Cast<AdapterChoice>().ToList();
            var match = items.FirstOrDefault(a => a.Address?.ToString() == _settings.PreferredAdapter);
            CmbAdapter.SelectedItem = match ?? items.FirstOrDefault();
        }

        // ---- viewer -----------------------------------------------------------------------

        private void OnOpenViewer(object sender, RoutedEventArgs e)
        {
            _viewer.Show();
            _viewer.Activate();
            BtnOpenViewer.Visibility = Visibility.Collapsed;
        }

        private void OnViewerRotate()
        {
            _settings.RotationDegrees = (_settings.RotationDegrees + 90) % 360;
            _viewer.ApplyRotation(_settings.RotationDegrees);
            // Swapchain present can't rotate; non-zero rotation routes frames to the Image path.
            _controller.Video.RotationDegrees = _settings.RotationDegrees;
        }

        // ---- chrome / lifecycle --------------------------------------------------------------

        private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
        private void OnClose(object sender, RoutedEventArgs e) => Close();

        private void OnOpenLog(object sender, RoutedEventArgs e)
        {
            try
            {
                var dir = System.IO.Path.GetDirectoryName(Log.LogPath);
                if (dir != null)
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
            }
            catch { }
        }

        private void ApplyWindowSettings()
        {
            if (!double.IsNaN(_settings.WindowLeft)) Left = _settings.WindowLeft;
            if (!double.IsNaN(_settings.WindowTop)) Top = _settings.WindowTop;
        }

        private void OnClosingWindow(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (WindowState == WindowState.Normal)
            {
                _settings.WindowLeft = Left;
                _settings.WindowTop = Top;
            }
            _viewer?.SavePlacement();
            _settings.Save();
            _iosControl?.Dispose();
            _controller?.Dispose();
        }

        // ---- iOS remote control ---------------------------------------------------------------

        private void SetupIosControl()
        {
            _iosControl = new IosControl.IosControlManager(Dispatcher, _settings, _viewer);
            _iosControl.StateChanged += (state, detail) => Dispatcher.BeginInvoke(() => UpdateIosStatus(state, detail));

            // The phone's AirPlay IP feeds WDA's target — control "just works" once set up.
            _controller.Receiver.MirroringClientAddressChanged += addr =>
                Dispatcher.BeginInvoke(() => _iosControl.OnAirPlayClientAddress(addr));
            if (_controller.Receiver.MirroringClientAddress != null)
                _iosControl.OnAirPlayClientAddress(_controller.Receiver.MirroringClientAddress);

            TglIosControl.IsChecked = _settings.IosControlEnabled;
            if (!_iosControl.ToolsPresent)
            {
                TglIosControl.IsEnabled = false;
                BtnIosSetup.IsEnabled = false;
                BtnIosRepair.IsEnabled = false;
                SetIosDot("bad");
                TxtIosStatus.Text = "Remote-control tools aren't bundled with this build " +
                    "(ios-control folder missing). The AirPlay viewer is unaffected.";
            }
            else if (_settings.IosControlEnabled)
            {
                _ = _iosControl.SetEnabledAsync(true);
            }
            else
            {
                UpdateIosStatus(LibrePlay.IosControl.IosControlState.Disabled, "Off.");
            }
            UpdateIosExpiry();
            RefreshIosSignerButton();
        }

        private void UpdateIosStatus(LibrePlay.IosControl.IosControlState state, string detail)
        {
            string dot = state switch
            {
                LibrePlay.IosControl.IosControlState.Connected => "good",
                LibrePlay.IosControl.IosControlState.Degraded => "warn",
                LibrePlay.IosControl.IosControlState.Failed => "bad",
                LibrePlay.IosControl.IosControlState.NeedsSetup => "warn",
                LibrePlay.IosControl.IosControlState.Disabled => "off",
                _ => "accent",
            };
            SetIosDot(dot);
            TxtIosStatus.Text = string.IsNullOrEmpty(detail) ? state.ToString() : detail;
            BtnIosSetup.Content = state == LibrePlay.IosControl.IosControlState.Connected
                ? "Re-run setup" : "Set up remote control";
            UpdateIosExpiry();
        }

        private void SetIosDot(string state)
        {
            IosDot.Fill = (Brush)FindResource(state switch
            {
                "good" => "Good", "warn" => "Warn", "bad" => "Bad",
                "accent" => "Accent", _ => "TextTertiary",
            });
        }

        private void UpdateIosExpiry()
        {
            var exp = _iosControl?.SignatureExpiresUtc;
            if (exp == null) { IosExpiryBar.Visibility = Visibility.Collapsed; return; }
            var left = exp.Value.ToUniversalTime() - DateTime.UtcNow;
            IosExpiryBar.Visibility = Visibility.Visible;
            if (left <= TimeSpan.Zero)
                TxtIosExpiry.Text = "WebDriverAgent signature has EXPIRED — re-sign to keep controlling the phone.";
            else if (left.TotalDays < 30)
                TxtIosExpiry.Text = $"Signature valid for {left.Days}d {left.Hours}h (re-sign before it lapses).";
            else
                TxtIosExpiry.Text = $"Signature valid until {exp.Value.ToLocalTime():yyyy-MM-dd}.";
        }

        private async void OnToggleIosControl(object sender, RoutedEventArgs e)
        {
            if (_iosControl == null) return;
            bool on = TglIosControl.IsChecked == true;
            if (on && _iosControl.SignatureExpiresUtc == null && string.IsNullOrEmpty(_settings.IosSignedIpaPath))
            {
                // Never set up — send the user to the wizard instead of silently failing.
                TglIosControl.IsChecked = false;
                OnIosSetup(sender, e);
                return;
            }
            await _iosControl.SetEnabledAsync(on);
        }

        private void OnIosSetup(object sender, RoutedEventArgs e)
        {
            if (_iosControl == null || !_iosControl.ToolsPresent) return;
            var win = new IosControl.IosSetupWindow(_iosControl) { Owner = this };
            win.ShowDialog();
            TglIosControl.IsChecked = _settings.IosControlEnabled;
            UpdateIosExpiry();
        }

        private void OnIosDiagnostics(object sender, RoutedEventArgs e)
        {
            if (_iosControl == null || !_iosControl.ToolsPresent) return;
            new IosControl.IosDiagnosticsWindow(_iosControl) { Owner = this }.ShowDialog();
        }

        private async void OnIosGetSigner(object sender, RoutedEventArgs e)
        {
            if (_iosControl == null) return;
            var proceed = MessageBox.Show(this,
                "This downloads Sideloader (GPL-3.0) from its official GitHub release so you can sign " +
                "with a free Apple ID. It's fetched as a separate tool, not bundled into LibrePlay.\n\n" +
                "Continue?", "Download signer", MessageBoxButton.OKCancel, MessageBoxImage.Information);
            if (proceed != MessageBoxResult.OK) return;

            BtnIosGetSigner.IsEnabled = false;
            var (ok, detail) = await _iosControl.DownloadSignerAsync(p => Dispatcher.BeginInvoke(() => TxtStatus.Text = p));
            BtnIosGetSigner.IsEnabled = true;
            TxtStatus.Text = detail;
            MessageBox.Show(this, detail, "Download signer",
                MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
            RefreshIosSignerButton();
        }

        private void RefreshIosSignerButton()
        {
            if (BtnIosGetSigner == null || _iosControl == null) return;
            // Show the download button only when tools are present but the free-ID signer isn't.
            BtnIosGetSigner.Visibility = _iosControl.ToolsPresent && !_iosControl.AppleIdAvailable
                ? Visibility.Visible : Visibility.Collapsed;
        }

        private async void OnInstallAudioCodec(object sender, RoutedEventArgs e)
        {
            if (_controller == null) return;
            var spec = IosControl.DependencySources.AudioCodec(_controller.AacLibraryPath);
            if (spec == null)
            {
                MessageBox.Show(this,
                    "Automatic codec install isn't wired to a source yet. For now: install MSYS2 and run " +
                    "`pacman -S mingw-w64-x86_64-fdk-aac`, then copy libfdk-aac-2.dll next to LibrePlay.exe. " +
                    "See TESTING.md.", "Install codec", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (_rowAudio.Action != null) _rowAudio.Action.IsEnabled = false;
            var installer = new IosControl.DependencyInstaller();
            var (ok, detail) = await installer.InstallAsync(spec, p => Dispatcher.BeginInvoke(() => TxtStatus.Text = p));
            if (_rowAudio.Action != null) _rowAudio.Action.IsEnabled = true;
            TxtStatus.Text = detail;
            MessageBox.Show(this, ok
                    ? detail + "\n\nRestart LibrePlay to enable mirroring audio."
                    : detail,
                "Install codec", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
            RefreshChecks();
        }

        private async void OnIosRepair(object sender, RoutedEventArgs e) => await ResignReinstallAsync();
        private async void OnIosResign(object sender, RoutedEventArgs e) => await ResignReinstallAsync();

        private async System.Threading.Tasks.Task ResignReinstallAsync()
        {
            if (_iosControl == null) return;
            var udid = _settings.IosDeviceUdid;
            if (string.IsNullOrEmpty(udid))
            {
                var devices = await _iosControl.Device.ListDevicesAsync();
                if (devices.Count == 0)
                {
                    MessageBox.Show(this, "Plug the iPhone in via USB first.", "Repair WebDriverAgent",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                udid = devices[0].Udid;
            }
            TxtStatus.Text = "Re-signing and reinstalling WebDriverAgent…";
            var (ok, detail) = await _iosControl.SignAndInstallAsync(udid,
                progress: p => Dispatcher.BeginInvoke(() => TxtStatus.Text = p));
            TxtStatus.Text = detail;
            UpdateIosExpiry();
            if (ok && _settings.IosControlEnabled) await _iosControl.Session.NotifySetupCompletedAsync();
        }

        // ---- demo mode (screenshots / UI work without a phone) --------------------------------

        private void MaybeStartDemo()
        {
            if (Environment.GetEnvironmentVariable("LIBREPLAY_DEMO") != "1") return;
            Log.Info("DEMO mode: feeding synthetic frames (LIBREPLAY_DEMO=1)");
            var aus = Video.DecodeSelfTest.EncodeSampleAus();
            if (aus.Count == 0) return;
            int i = 0;
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
            t.Tick += (s, e) =>
            {
                _controller.InjectDemoFrame(new AirPlay.Models.H264Data
                {
                    Data = aus[i % aus.Count], Width = 640, Height = 360,
                    FrameType = i % aus.Count == 0 ? 5 : 1,
                });
                i++;
            };
            t.Start();
        }
    }
}
