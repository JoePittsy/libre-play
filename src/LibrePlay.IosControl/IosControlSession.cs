using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LibrePlay.IosControl
{
    /// <summary>Everything the orchestrator needs to know, persisted by the app.</summary>
    public sealed class IosControlConfig
    {
        public string Udid { get; set; }
        /// <summary>Manual host override; normally null — the AirPlay client IP wins.</summary>
        public string HostOverride { get; set; }
        public int WdaPort { get; set; } = 8100;
        /// <summary>Config hook only: WDA's MJPEG stream, a potential display fallback
        /// if AirPlay coordinate alignment ever proves unreliable. Unused for video today.</summary>
        public int MjpegPort { get; set; } = 9100;
        public string WdaBundleId { get; set; } = "com.facebook.WebDriverAgentRunner.xctrunner";
        public string TestRunnerBundleId { get; set; } = "com.facebook.WebDriverAgentRunner.xctrunner";
        public string XctestConfig { get; set; } = "WebDriverAgentRunner.xctest";
        public string SignedIpaPath { get; set; }
    }

    /// <summary>
    /// Orchestrates the whole control lifecycle around the pure state machine:
    /// discovery (preferring the AirPlay client IP), tunnel + runwda launch, /status
    /// health loop, session + window-size caching for the mapper, gesture dispatch,
    /// and crash-driven auto-relaunch with backoff. Never touches the AirPlay path —
    /// when anything here is down, the viewer simply stays view-only.
    /// </summary>
    public sealed class IosControlSession : IDisposable
    {
        private readonly IIosDeviceService _device;
        private readonly IosControlConfig _config;
        private readonly Func<string, int, IWdaClient> _clientFactory;
        private readonly Action<string> _log;
        private readonly SemaphoreSlim _lifecycle = new SemaphoreSlim(1, 1);
        private readonly RelaunchBackoff _backoff = new RelaunchBackoff();

        private IWdaClient _client;
        private string _wdaSessionId;
        private string _phoneHost;              // AirPlay client IP (authoritative) or runwda-reported
        private Timer _healthTimer;
        private volatile bool _disposed;
        private int _healthBusy;
        private int _relaunchBusy;

        public IosControlState State { get; private set; } = IosControlState.Disabled;
        public string StateDetail { get; private set; } = "";
        public (double W, double H) PointsSize { get; private set; }
        public string PhoneHost => _phoneHost;
        public bool CanSendInput => IosControlStateMachine.CanSendInput(State);

        /// <summary>Raised on a threadpool thread — UI marshals to its dispatcher.</summary>
        public event Action<IosControlState, string> StateChanged;

        public IosControlSession(IIosDeviceService device, IosControlConfig config,
            Func<string, int, IWdaClient> clientFactory = null, Action<string> log = null)
        {
            _device = device;
            _config = config;
            _clientFactory = clientFactory ?? ((host, port) => new WdaClient(host, port, null, log));
            _log = log ?? (_ => { });
        }

        // ---- lifecycle ------------------------------------------------------------------

        /// <summary>AirPlay session started: this IP is the phone. Sets/updates the WDA
        /// target and kicks discovery if the feature is enabled and idle.</summary>
        public void SetPhoneAddress(string host)
        {
            if (string.IsNullOrEmpty(host)) return;
            if (!string.IsNullOrEmpty(_config.HostOverride)) host = _config.HostOverride;
            if (_phoneHost == host) return;
            _phoneHost = host;
            _log($"[ios-control] phone address: {host}");
            if (State == IosControlState.Discovering || State == IosControlState.Failed)
                _ = TryConnectAsync();
        }

        public async Task EnableAsync()
        {
            Fire(IosControlTrigger.Enable, "Looking for your iPhone…");
            await TryConnectAsync().ConfigureAwait(false);
        }

        public void Disable()
        {
            Fire(IosControlTrigger.Disable, "Remote control off.");
            StopHealthLoop();
            _ = CloseClientAsync();
            _device.StopWda();
        }

        /// <summary>Wizard finished (signed + installed + dev mode) — go again.</summary>
        public async Task NotifySetupCompletedAsync()
        {
            _backoff.Reset();
            Fire(IosControlTrigger.SetupCompleted, "Setup complete — connecting…");
            await TryConnectAsync().ConfigureAwait(false);
        }

        /// <summary>Full connect pass. Fast path: WDA already answering on the phone's IP
        /// (survives app restarts, needs no USB). Slow path: launch via go-ios.</summary>
        public async Task TryConnectAsync(CancellationToken ct = default)
        {
            if (_disposed || State == IosControlState.Disabled) return;
            if (!await _lifecycle.WaitAsync(0, ct).ConfigureAwait(false)) return;   // one pass at a time
            try
            {
                // Fast path — is WDA simply still running?
                if (_phoneHost != null && await ProbeAsync(ct).ConfigureAwait(false))
                {
                    Fire(IosControlTrigger.DeviceReady, "WDA already running.");
                    Fire(IosControlTrigger.WdaListening, "WDA already running.");
                    await OnWdaUpAsync(ct).ConfigureAwait(false);
                    return;
                }

                // Slow path — need go-ios and (for launch) USB visibility.
                if (!_device.ToolAvailable)
                {
                    Fire(IosControlTrigger.DeviceNeedsSetup, "go-ios is missing — reinstall the app.");
                    return;
                }
                var devices = await _device.ListDevicesAsync(ct).ConfigureAwait(false);
                IosDevice match = null;
                foreach (var d in devices)
                {
                    if (_config.Udid == null ||
                        string.Equals(d.Udid, _config.Udid, StringComparison.OrdinalIgnoreCase))
                    { match = d; break; }
                }
                if (match == null)
                {
                    SetDetail(devices.Count == 0
                        ? "Phone not visible over USB. If WDA was running it would connect wirelessly — plug in the cable to (re)start it."
                        : "The configured iPhone isn't connected — plug it in via USB.");
                    return;   // stay in Discovering; AirPlay/probe events retrigger us
                }
                _config.Udid = match.Udid;

                var (paired, pairDetail) = await _device.CheckPairedAsync(match.Udid, ct).ConfigureAwait(false);
                if (!paired) { Fire(IosControlTrigger.DeviceNeedsSetup, "Not paired: " + pairDetail); return; }

                if (string.IsNullOrEmpty(_config.SignedIpaPath) ||
                    !await _device.IsAppInstalledAsync(match.Udid, _config.WdaBundleId, ct).ConfigureAwait(false))
                {
                    Fire(IosControlTrigger.DeviceNeedsSetup,
                        "WebDriverAgent isn't installed — run Set up remote control.");
                    return;
                }

                var (devMode, devDetail) = await _device.CheckDeveloperModeAsync(match.Udid, ct).ConfigureAwait(false);
                if (devMode == false) { Fire(IosControlTrigger.DeviceNeedsSetup, devDetail); return; }

                Fire(IosControlTrigger.DeviceReady, $"Found {match.Name ?? match.Udid}.");
                await LaunchAsync(match.Udid, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log("[ios-control] connect pass failed: " + ex.Message);
                SetDetail("Connect failed: " + ex.Message);
            }
            finally { _lifecycle.Release(); }
        }

        private async Task LaunchAsync(string udid, CancellationToken ct)
        {
            SetDetail("Starting tunnel…");
            var (major, _) = await _device.GetIosMajorVersionAsync(udid, ct).ConfigureAwait(false);
            if (major is null or >= 17)
            {
                var (tunnelOk, tunnelDetail) = await _device.EnsureTunnelAsync(udid, ct).ConfigureAwait(false);
                if (!tunnelOk)
                {
                    Fire(IosControlTrigger.HealthCheckFailed, tunnelDetail);
                    ScheduleRelaunch(udid);
                    return;
                }
            }

            SetDetail("Launching WebDriverAgent…");
            var (ok, detail) = await _device.StartWdaAsync(udid, _config.WdaBundleId,
                _config.TestRunnerBundleId, _config.XctestConfig,
                onExited: () => OnWdaProcessExited(udid),
                onServerUrl: url => { if (_phoneHost == null) _phoneHost = url.Host; },
                ct: ct).ConfigureAwait(false);
            if (!ok)
            {
                Fire(IosControlTrigger.HealthCheckFailed, detail);
                ScheduleRelaunch(udid);
                return;
            }

            Fire(IosControlTrigger.WdaListening, "WDA launched — waiting for it to answer…");

            // Poll /status up to ~15 s.
            for (int i = 0; i < 15 && !ct.IsCancellationRequested; i++)
            {
                if (await ProbeAsync(ct).ConfigureAwait(false))
                {
                    await OnWdaUpAsync(ct).ConfigureAwait(false);
                    return;
                }
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
            Fire(IosControlTrigger.HealthCheckFailed,
                _phoneHost == null
                    ? "WDA is running but the phone's IP is unknown — start AirPlay mirroring (or set a host override)."
                    : $"WDA launched but http://{_phoneHost}:{_config.WdaPort}/status isn't answering — check that PC and phone share a network.");
            ScheduleRelaunch(udid);
        }

        private async Task<bool> ProbeAsync(CancellationToken ct)
        {
            if (_phoneHost == null) return false;
            try
            {
                EnsureClient();
                var status = await _client.GetStatusAsync(ct).ConfigureAwait(false);
                return status.Ready;
            }
            catch { return false; }
        }

        private async Task OnWdaUpAsync(CancellationToken ct)
        {
            try
            {
                EnsureClient();
                _wdaSessionId = await _client.CreateSessionAsync(ct).ConfigureAwait(false);
                PointsSize = await _client.GetWindowSizeAsync(_wdaSessionId, ct).ConfigureAwait(false);
                _backoff.Reset();
                Fire(IosControlTrigger.WdaHealthy,
                    $"Connected — screen is {PointsSize.W:F0}×{PointsSize.H:F0} points.");
                StartHealthLoop();
            }
            catch (Exception ex)
            {
                Fire(IosControlTrigger.HealthCheckFailed, "WDA session failed: " + ex.Message);
                ScheduleRelaunch(_config.Udid);
            }
        }

        private void EnsureClient()
        {
            if (_client != null && _client.BaseAddress.Host == _phoneHost) return;
            _client?.Dispose();
            _client = _clientFactory(_phoneHost, _config.WdaPort);
        }

        // ---- health + relaunch ---------------------------------------------------------

        private void StartHealthLoop()
        {
            StopHealthLoop();
            _healthTimer = new Timer(async _ => await HealthTickAsync().ConfigureAwait(false),
                null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3));
        }

        private void StopHealthLoop()
        {
            try { _healthTimer?.Dispose(); } catch { }
            _healthTimer = null;
        }

        private async Task HealthTickAsync()
        {
            if (_disposed || State != IosControlState.Connected) return;
            if (Interlocked.Exchange(ref _healthBusy, 1) == 1) return;
            try
            {
                if (!await ProbeAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    // One retry before declaring it down — Wi-Fi hiccups are routine.
                    await Task.Delay(1000).ConfigureAwait(false);
                    if (await ProbeAsync(CancellationToken.None).ConfigureAwait(false)) return;
                    Fire(IosControlTrigger.HealthCheckFailed, "WDA stopped answering — restarting it…");
                    StopHealthLoop();
                    ScheduleRelaunch(_config.Udid);
                }
            }
            finally { Interlocked.Exchange(ref _healthBusy, 0); }
        }

        private void OnWdaProcessExited(string udid)
        {
            if (_disposed || State == IosControlState.Disabled) return;
            if (State == IosControlState.Connected || State == IosControlState.WaitingForWda)
            {
                Fire(IosControlTrigger.HealthCheckFailed, "WDA process died — restarting it…");
                StopHealthLoop();
                ScheduleRelaunch(udid);
            }
        }

        /// <summary>The core crash-recovery loop: backoff delay, then relaunch via go-ios.
        /// Exhaustion → Failed with a human cause; any healthy connection resets the budget.</summary>
        private void ScheduleRelaunch(string udid)
        {
            if (_disposed || State == IosControlState.Disabled || udid == null) return;
            if (Interlocked.Exchange(ref _relaunchBusy, 1) == 1) return;

            if (_backoff.Exhausted)
            {
                Interlocked.Exchange(ref _relaunchBusy, 0);
                Fire(IosControlTrigger.RelaunchExhausted,
                    "Couldn't bring WDA back after several attempts. Plug the phone in via USB and press Retry.");
                return;
            }

            var delay = _backoff.NextDelay();
            SetDetail($"Reconnecting in {delay.TotalSeconds:F0}s (attempt {_backoff.Attempt}/{RelaunchBackoff.MaxAttempts})…");
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delay).ConfigureAwait(false);
                    if (_disposed || State == IosControlState.Disabled) return;

                    // It may have come back on its own (WDA crashes often self-recover
                    // when iOS relaunches the runner) — probe before a full relaunch.
                    if (await ProbeAsync(CancellationToken.None).ConfigureAwait(false))
                    {
                        await OnWdaUpAsync(CancellationToken.None).ConfigureAwait(false);
                        return;
                    }
                    Fire(IosControlTrigger.LaunchStarted, "Relaunching WDA…");
                    await LaunchAsync(udid, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) { _log("[ios-control] relaunch failed: " + ex.Message); }
                finally { Interlocked.Exchange(ref _relaunchBusy, 0); }
            });
        }

        // ---- input dispatch --------------------------------------------------------------
        // All of these swallow WdaException: a rejected tap (passcode screen, DRM surface,
        // stale session) must never take the session — let alone the viewer — down.

        public Task<bool> TapAsync(double px, double py) =>
            DispatchAsync("tap", c => c.PerformActionsAsync(_wdaSessionId, WdaActions.Tap(px, py)));

        public Task<bool> DoubleTapAsync(double px, double py) =>
            DispatchAsync("double-tap", c => c.PerformActionsAsync(_wdaSessionId, WdaActions.DoubleTap(px, py)));

        public Task<bool> LongPressAsync(double px, double py) =>
            DispatchAsync("long-press", c => c.PerformActionsAsync(_wdaSessionId, WdaActions.LongPress(px, py)));

        public Task<bool> DragAsync(double startX, double startY, IReadOnlyList<DragPoint> path) =>
            DispatchAsync("drag", c => c.PerformActionsAsync(_wdaSessionId, WdaActions.Drag(startX, startY, path)));

        public Task<bool> SwipeAsync(double fromX, double fromY, double toX, double toY, int durationMs = 250) =>
            DispatchAsync("swipe", c => c.PerformActionsAsync(_wdaSessionId,
                WdaActions.Swipe(fromX, fromY, toX, toY, durationMs)));

        public Task<bool> SendTextAsync(string text) =>
            DispatchAsync("keys", c => c.SendKeysAsync(_wdaSessionId, text));

        public Task<bool> PressButtonAsync(string name) =>
            DispatchAsync("button:" + name, c => c.PressButtonAsync(_wdaSessionId, name));

        public Task<bool> GoHomeAsync() => DispatchAsync("home", c => c.GoHomeAsync());
        public Task<bool> LockAsync() => DispatchAsync("lock", c => c.LockAsync());

        public async Task<byte[]> TryScreenshotAsync(CancellationToken ct = default)
        {
            if (!CanSendInput || _client == null) return null;
            try { return await _client.GetScreenshotPngAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) { _log("[ios-control] screenshot failed: " + ex.Message); return null; }
        }

        /// <summary>Refresh the cached window size (stream dimensions changed = phone
        /// rotated). Cheap enough to call on every stream-size event.</summary>
        public async Task RefreshWindowSizeAsync()
        {
            if (!CanSendInput || _client == null || _wdaSessionId == null) return;
            try { PointsSize = await _client.GetWindowSizeAsync(_wdaSessionId).ConfigureAwait(false); }
            catch (Exception ex) { _log("[ios-control] window/size refresh failed: " + ex.Message); }
        }

        private async Task<bool> DispatchAsync(string what, Func<IWdaClient, Task> action)
        {
            if (!CanSendInput || _client == null || _wdaSessionId == null) return false;
            try
            {
                await action(_client).ConfigureAwait(false);
                return true;
            }
            catch (WdaException ex) when (ex.ErrorCode == "invalid session id")
            {
                // Session evaporated (WDA restarted underneath us) — make a new one once.
                _log($"[ios-control] {what}: session gone, recreating");
                try
                {
                    _wdaSessionId = await _client.CreateSessionAsync().ConfigureAwait(false);
                    PointsSize = await _client.GetWindowSizeAsync(_wdaSessionId).ConfigureAwait(false);
                    await action(_client).ConfigureAwait(false);
                    return true;
                }
                catch (Exception ex2) { _log($"[ios-control] {what} retry failed: {ex2.Message}"); return false; }
            }
            catch (WdaException ex) when (ex.ErrorCode == "unreachable" || ex.ErrorCode == "timeout")
            {
                _log($"[ios-control] {what}: {ex.Message}");
                _ = HealthTickAsync();   // fold into the normal degrade path
                return false;
            }
            catch (Exception ex)
            {
                // Rejected by iOS (secure surface, alert in the way, …) — log and move on.
                _log($"[ios-control] {what} rejected: {ex.Message}");
                return false;
            }
        }

        // ---- plumbing --------------------------------------------------------------------

        private void Fire(IosControlTrigger t, string detail)
        {
            var next = IosControlStateMachine.Next(State, t);
            bool changed = next != State || detail != StateDetail;
            State = next;
            StateDetail = detail;
            if (changed)
            {
                _log($"[ios-control] {t} → {next}: {detail}");
                try { StateChanged?.Invoke(next, detail); } catch { }
            }
        }

        private void SetDetail(string detail)
        {
            if (detail == StateDetail) return;
            StateDetail = detail;
            try { StateChanged?.Invoke(State, detail); } catch { }
        }

        private async Task CloseClientAsync()
        {
            var client = _client;
            var sid = _wdaSessionId;
            _wdaSessionId = null;
            if (client != null && sid != null)
            {
                try { await client.DeleteSessionAsync(sid).ConfigureAwait(false); } catch { }
            }
        }

        public void Dispose()
        {
            _disposed = true;
            StopHealthLoop();
            try { CloseClientAsync().Wait(TimeSpan.FromSeconds(2)); } catch { }
            try { _client?.Dispose(); } catch { }
            _lifecycle.Dispose();
        }
    }
}
