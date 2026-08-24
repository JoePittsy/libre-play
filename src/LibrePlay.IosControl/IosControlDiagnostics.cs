using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LibrePlay.IosControl
{
    public enum DiagStatus { Pending, Running, Pass, Warn, Fail, Skipped }

    public sealed class DiagStep
    {
        public string Name { get; }
        public DiagStatus Status { get; set; } = DiagStatus.Pending;
        public string Detail { get; set; } = "";
        public DiagStep(string name) => Name = name;
    }

    /// <summary>
    /// The remote-control self-test, mirroring the AirPlay diagnostics panel: each step
    /// reports ✓/✗ with an actionable message, and a failure short-circuits the steps that
    /// depend on it (there's no point creating a session if WDA isn't responding). Runs the
    /// live device/HTTP checks; the calibration confirm is driven by the UI (needs the user).
    /// </summary>
    public sealed class IosControlDiagnostics
    {
        private readonly IIosDeviceService _device;
        private readonly IosControlConfig _config;
        private readonly Func<string> _phoneHost;
        private readonly Func<string, int, IWdaClient> _clientFactory;

        public IReadOnlyList<DiagStep> Steps { get; }
        private readonly DiagStep _usbmux, _pair, _devmode, _installed, _tunnel, _responding, _session, _tap, _screenshot;

        /// <summary>Raised as each step changes, so the UI can update live.</summary>
        public event Action<DiagStep> StepChanged;

        public IosControlDiagnostics(IIosDeviceService device, IosControlConfig config,
            Func<string> phoneHost, Func<string, int, IWdaClient> clientFactory = null)
        {
            _device = device;
            _config = config;
            _phoneHost = phoneHost;
            _clientFactory = clientFactory ?? ((h, p) => new WdaClient(h, p));

            Steps = new List<DiagStep>
            {
                (_usbmux = new DiagStep("Apple device service")),
                (_pair = new DiagStep("Pairing (USB trust)")),
                (_devmode = new DiagStep("Developer Mode")),
                (_installed = new DiagStep("WebDriverAgent installed")),
                (_tunnel = new DiagStep("Tunnel (iOS 17+)")),
                (_responding = new DiagStep("WDA responding (port 8100)")),
                (_session = new DiagStep("Create session")),
                (_tap = new DiagStep("Test tap")),
                (_screenshot = new DiagStep("Screenshot")),
            };
        }

        public async Task RunAsync(CancellationToken ct = default)
        {
            foreach (var s in Steps) { s.Status = DiagStatus.Pending; s.Detail = ""; }

            // 1. usbmux (Apple Mobile Device Service on 127.0.0.1:27015).
            Set(_usbmux, DiagStatus.Running);
            bool usbmux = await IosDeviceService.UsbmuxAvailableAsync(ct).ConfigureAwait(false);
            Set(_usbmux, usbmux ? DiagStatus.Pass : DiagStatus.Warn,
                usbmux ? "Apple device service is reachable."
                       : "Can't reach Apple's device service (127.0.0.1:27015). Install the Apple Devices app or iTunes so go-ios can see USB devices.");

            string udid = _config.Udid;
            if (!_device.ToolAvailable)
            {
                Fail(_pair, "go-ios binary is missing — reinstall LibrePlay.");
                SkipRest(_devmode, _installed, _tunnel, _responding, _session, _tap, _screenshot);
                return;
            }
            if (udid == null)
            {
                var devices = await _device.ListDevicesAsync(ct).ConfigureAwait(false);
                if (devices.Count > 0) udid = devices[0].Udid;
            }

            // 2. Pairing.
            Set(_pair, DiagStatus.Running);
            if (udid == null)
            {
                Fail(_pair, "No iPhone detected over USB. Plug it in once and tap Trust.");
                SkipRest(_devmode, _installed, _tunnel, _responding, _session, _tap, _screenshot);
                return;
            }
            var (paired, pairDetail) = await _device.CheckPairedAsync(udid, ct).ConfigureAwait(false);
            Set(_pair, paired ? DiagStatus.Pass : DiagStatus.Fail, pairDetail);

            // 3. Developer Mode (a warn, not a hard fail — iOS <16 has none).
            Set(_devmode, DiagStatus.Running);
            var (devMode, devDetail) = await _device.CheckDeveloperModeAsync(udid, ct).ConfigureAwait(false);
            Set(_devmode, devMode == true ? DiagStatus.Pass : devMode == false ? DiagStatus.Fail : DiagStatus.Warn, devDetail);

            // 4. WDA installed.
            Set(_installed, DiagStatus.Running);
            bool installed = await _device.IsAppInstalledAsync(udid, _config.WdaBundleId, ct).ConfigureAwait(false);
            Set(_installed, installed ? DiagStatus.Pass : DiagStatus.Fail,
                installed ? "WebDriverAgent is installed."
                          : "WebDriverAgent isn't installed — run Set up remote control.");

            // 5. Tunnel (only meaningful on iOS 17+).
            Set(_tunnel, DiagStatus.Running);
            var (major, _) = await _device.GetIosMajorVersionAsync(udid, ct).ConfigureAwait(false);
            if (major is < 17)
            {
                Set(_tunnel, DiagStatus.Skipped, $"Not needed on iOS {major}.");
            }
            else
            {
                Set(_tunnel, _device.TunnelRunning ? DiagStatus.Pass : DiagStatus.Warn,
                    _device.TunnelRunning ? "Tunnel is running."
                                          : "Tunnel isn't running yet — it starts automatically when you connect.");
            }

            // 6–9 need WDA up and the phone's IP.
            string host = _phoneHost();
            if (string.IsNullOrEmpty(host))
            {
                Warn(_responding, "Phone IP unknown — start AirPlay mirroring (or set a host override), then re-run.");
                SkipRest(_session, _tap, _screenshot);
                return;
            }

            using var client = _clientFactory(host, _config.WdaPort);

            Set(_responding, DiagStatus.Running);
            WdaStatus status = null;
            try { status = await client.GetStatusAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) { Fail(_responding, ex.Message); SkipRest(_session, _tap, _screenshot); return; }
            Set(_responding, status.Ready ? DiagStatus.Pass : DiagStatus.Fail,
                status.Ready ? $"WDA is up at http://{host}:{_config.WdaPort}."
                             : "WDA answered but reports not ready.");
            if (!status.Ready) { SkipRest(_session, _tap, _screenshot); return; }

            // 7. Session + window size.
            Set(_session, DiagStatus.Running);
            string sid;
            double pw, ph;
            try
            {
                sid = await client.CreateSessionAsync(ct).ConfigureAwait(false);
                (pw, ph) = await client.GetWindowSizeAsync(sid, ct).ConfigureAwait(false);
            }
            catch (Exception ex) { Fail(_session, ex.Message); SkipRest(_tap, _screenshot); return; }
            Set(_session, DiagStatus.Pass, $"Session open — screen is {pw:F0}×{ph:F0} points.");

            // 8. Test tap (center of the screen — harmless, and the calibration step below
            // asks the user to confirm it landed where expected).
            Set(_tap, DiagStatus.Running);
            try
            {
                await client.PerformActionsAsync(sid, WdaActions.Tap(pw / 2, ph / 2), ct).ConfigureAwait(false);
                Set(_tap, DiagStatus.Pass, $"Tapped the screen centre ({pw / 2:F0}, {ph / 2:F0}). " +
                                           "Use Calibration to confirm it landed correctly.");
            }
            catch (Exception ex) { Fail(_tap, "Tap was rejected: " + ex.Message); }

            // 9. Screenshot (diagnostics only — live video stays AirPlay).
            Set(_screenshot, DiagStatus.Running);
            try
            {
                var png = await client.GetScreenshotPngAsync(ct).ConfigureAwait(false);
                Set(_screenshot, png != null && png.Length > 0 ? DiagStatus.Pass : DiagStatus.Fail,
                    png != null ? $"Captured {png.Length / 1024} KB PNG." : "Empty screenshot.");
            }
            catch (Exception ex) { Fail(_screenshot, ex.Message); }

            try { await client.DeleteSessionAsync(sid, ct).ConfigureAwait(false); } catch { }
        }

        private void Set(DiagStep s, DiagStatus st, string detail = null)
        {
            s.Status = st;
            if (detail != null) s.Detail = detail;
            try { StepChanged?.Invoke(s); } catch { }
        }

        private void Fail(DiagStep s, string detail) => Set(s, DiagStatus.Fail, detail);
        private void Warn(DiagStep s, string detail) => Set(s, DiagStatus.Warn, detail);

        private void SkipRest(params DiagStep[] steps)
        {
            foreach (var s in steps) Set(s, DiagStatus.Skipped, "Skipped — an earlier step failed.");
        }
    }
}
