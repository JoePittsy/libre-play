using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using LibrePlay.App.Settings;
using LibrePlay.IosControl;
using LibrePlay.IosControl.Signing;

namespace LibrePlay.App.IosControl
{
    /// <summary>
    /// App-side coordinator for the iOS remote-control feature: owns the device service and
    /// control session, associates them with the AirPlay-connected phone, drives the viewer
    /// input controller and hardware buttons, and performs the sign+install flow the wizard
    /// calls. Everything here is additive — if it never runs, the AirPlay viewer is unchanged.
    /// </summary>
    public sealed class IosControlManager : IDisposable
    {
        private readonly Dispatcher _dispatcher;
        private readonly AppSettings _settings;
        private readonly ViewerWindow _viewer;

        public IosDeviceService Device { get; }
        public IosControlSession Session { get; }
        public IosControlConfig Config { get; }
        public bool ToolsPresent => IosControlPaths.ToolsPresent;

        /// <summary>Raised (on the UI dispatcher) whenever the control state or detail changes.</summary>
        public event Action<IosControlState, string> StateChanged;

        public IosControlManager(Dispatcher dispatcher, AppSettings settings, ViewerWindow viewer)
        {
            _dispatcher = dispatcher;
            _settings = settings;
            _viewer = viewer;

            try { Directory.CreateDirectory(IosControlPaths.DataDir); } catch { }

            Device = new IosDeviceService(IosControlPaths.GoIosExe, IosControlPaths.DataDir, Log.Info);
            Config = new IosControlConfig
            {
                Udid = settings.IosDeviceUdid,
                HostOverride = settings.IosWdaHostOverride,
                WdaPort = settings.IosWdaPort <= 0 ? 8100 : settings.IosWdaPort,
                MjpegPort = settings.IosMjpegPort <= 0 ? 9100 : settings.IosMjpegPort,
                SignedIpaPath = File.Exists(settings.IosSignedIpaPath ?? "") ? settings.IosSignedIpaPath : null,
            };
            Session = new IosControlSession(Device, Config, log: Log.Info);
            Session.StateChanged += (s, d) => _dispatcher.BeginInvoke(() => OnSessionState(s, d));

            // Auto input over the viewer + hardware buttons.
            new ViewerInputController(_viewer, Session);
            _viewer.HomeRequested += () => _ = Session.GoHomeAsync();
            _viewer.LockRequested += () => _ = Session.LockAsync();
            _viewer.AppSwitcherRequested += () => _ = OpenAppSwitcherAsync();
        }

        /// <summary>App switcher on Face-ID phones: a slow swipe up from the very bottom edge
        /// with a pause partway (WDA has no dedicated endpoint for this). Home-button phones
        /// fall back to a double home press.</summary>
        private async Task OpenAppSwitcherAsync()
        {
            var (w, h) = Session.PointsSize;
            if (w <= 0 || h <= 0) { await Session.GoHomeAsync().ConfigureAwait(false); return; }
            double x = w / 2.0;
            // Up from the home indicator to ~55% height, held, so iOS shows the switcher
            // rather than just going home.
            var path = new System.Collections.Generic.List<LibrePlay.IosControl.DragPoint>
            {
                new LibrePlay.IosControl.DragPoint(x, h * 0.75, 120),
                new LibrePlay.IosControl.DragPoint(x, h * 0.55, 160),
                new LibrePlay.IosControl.DragPoint(x, h * 0.55, 500),   // hold
            };
            await Session.DragAsync(x, h - 1, path).ConfigureAwait(false);
        }

        private void OnSessionState(IosControlState state, string detail)
        {
            _viewer.SetControlAvailable(state == IosControlState.Connected, detail);
            StateChanged?.Invoke(state, detail);
        }

        /// <summary>The phone's AirPlay IP just changed — point WDA at the same device.</summary>
        public void OnAirPlayClientAddress(System.Net.IPAddress addr)
        {
            if (addr == null) return;
            Session.SetPhoneAddress(addr.ToString());
        }

        /// <summary>Enable/disable at startup and from the hub toggle.</summary>
        public async Task SetEnabledAsync(bool enabled)
        {
            _settings.IosControlEnabled = enabled;
            _settings.Save();
            if (enabled) await Session.EnableAsync().ConfigureAwait(false);
            else Session.Disable();
        }

        /// <summary>Build a signer from the stored identity, or null with a reason.</summary>
        public (ZsignWdaSigner Signer, string Error) BuildSignerFromSettings()
        {
            if (string.IsNullOrEmpty(_settings.IosP12Path) || string.IsNullOrEmpty(_settings.IosProvisionPath))
                return (null, "No signing identity imported yet.");
            var pwd = P12Protector.Unprotect(_settings.IosP12PasswordProtected);
            try
            {
                var signer = new ZsignWdaSigner(IosControlPaths.ZsignExe, _settings.IosP12Path,
                    pwd, _settings.IosProvisionPath, Log.Info);
                return (signer, null);
            }
            catch (Exception ex) { return (null, "Couldn't read the signing identity: " + ex.Message); }
        }

        /// <summary>Persist an imported identity (password protected with DPAPI).</summary>
        public string ImportIdentity(string p12Path, string p12Password, string provisionPath)
        {
            try
            {
                var signer = new ZsignWdaSigner(IosControlPaths.ZsignExe, p12Path, p12Password, provisionPath, Log.Info);
                _settings.IosP12Path = p12Path;
                _settings.IosProvisionPath = provisionPath;
                _settings.IosP12PasswordProtected = P12Protector.Protect(p12Password);
                _settings.IosSignatureExpiresUtc = signer.SignatureExpiresUtc?.ToUniversalTime().ToString("o");
                _settings.Save();
                return null;
            }
            catch (Exception ex) { return "Invalid identity: " + ex.Message; }
        }

        /// <summary>Idempotent sign + install: re-sign the pristine IPA and push it. Used by
        /// both first-time setup and "Repair/Reinstall WDA".</summary>
        public async Task<(bool Ok, string Detail)> SignAndInstallAsync(string udid,
            Action<string> progress = null, CancellationToken ct = default)
        {
            progress?.Invoke("Checking tools…");
            var missing = IosControlPaths.MissingToolsMessage();
            if (missing != null) return (false, missing);

            var (signer, err) = BuildSignerFromSettings();
            if (signer == null) return (false, err);

            var pre = signer.Preflight(udid, DateTime.UtcNow);
            if (pre != null) return (false, pre);

            progress?.Invoke("Signing WebDriverAgent…");
            var sign = await signer.SignAsync(IosControlPaths.PristineWdaIpa, IosControlPaths.SignedWdaIpa, ct)
                .ConfigureAwait(false);
            if (!sign.Success) return (false, sign.Detail);

            _settings.IosSignedIpaPath = sign.SignedIpaPath;
            _settings.IosSignatureExpiresUtc = sign.SignatureExpiresUtc?.ToUniversalTime().ToString("o");
            _settings.IosDeviceUdid = udid;
            _settings.Save();
            Config.SignedIpaPath = sign.SignedIpaPath;
            Config.Udid = udid;
            if (sign.BundleId != null)
            {
                // Free-account bundle id override — go-ios must launch the same id.
                Config.WdaBundleId = sign.BundleId + ".xctrunner";
                Config.TestRunnerBundleId = Config.WdaBundleId;
            }

            progress?.Invoke("Installing to the iPhone…");
            var install = await Device.InstallAppAsync(udid, sign.SignedIpaPath, ct).ConfigureAwait(false);
            if (!install.Success) return (false, "Install failed: " + install.Combined);

            return (true, $"WebDriverAgent installed. Signature valid until " +
                          $"{sign.SignatureExpiresUtc:yyyy-MM-dd}.");
        }

        /// <summary>Signature expiry from settings, for the hub countdown.</summary>
        public DateTime? SignatureExpiresUtc =>
            DateTime.TryParse(_settings.IosSignatureExpiresUtc, null,
                System.Globalization.DateTimeStyles.RoundtripKind, out var dt) ? dt : (DateTime?)null;

        public IosControlDiagnostics CreateDiagnostics() =>
            new IosControlDiagnostics(Device, Config, () => Session.PhoneHost);

        // ---- Backend B: free Apple ID via Sideloader (experimental) ---------------------------

        /// <summary>Whether the free-Apple-ID path is available (Sideloader fetched). Absent = the
        /// option simply doesn't show; manual signing and AirPlay are unaffected.</summary>
        public bool AppleIdAvailable => IosControlPaths.SideloaderPresent;

        /// <summary>Remembered Apple ID email (never the password) for pre-filling the login.</summary>
        public string RememberedAppleId => _settings.IosAppleIdEmail;

        /// <summary>Fetch the Sideloader binary (and, when available, its native deps) into the
        /// per-user data dir — the button behind the manual fetch-sideloader.ps1 step.</summary>
        public async Task<(bool Ok, string Detail)> DownloadSignerAsync(
            Action<string> progress = null, System.Threading.CancellationToken ct = default)
        {
            var installer = new DependencyInstaller();
            var (ok, detail) = await installer.InstallAsync(DependencySources.Sideloader(), progress, ct)
                .ConfigureAwait(false);
            if (!ok) return (ok, detail);

            var deps = DependencySources.SideloaderNativeDeps(IosControlPaths.SideloaderDir);
            if (deps != null)
            {
                var (dok, ddetail) = await installer.InstallAsync(deps, progress, ct).ConfigureAwait(false);
                if (!dok) return (false, "Sideloader downloaded, but its runtime libraries didn't: " + ddetail);
                return (true, "Signer and its runtime libraries are installed.");
            }
            return (true, "Sideloader installed. It still needs libimobiledevice + libplist + OpenSSL " +
                          "DLLs beside it (see tools/fetch-sideloader.ps1) until in-app fetch of those lands.");
        }

        /// <summary>Full Sideloader output is mirrored here (flushed per line) — the reliable
        /// place to see what a sign-in/install run is doing, independent of the rolling app log.</summary>
        public static string SideloaderTranscriptPath =>
            Path.Combine(IosControlPaths.DataDir, "sideloader-last.log");

        private LibrePlay.IosControl.AppleId.SideloaderClient BuildSideloader() =>
            new LibrePlay.IosControl.AppleId.SideloaderClient(
                IosControlPaths.SideloaderExe, IosControlPaths.SideloaderConfigDir, Log.Info,
                SideloaderTranscriptPath);

        /// <summary>Phase 1 checkpoint: prove Apple ID login + anisette work on this machine by
        /// logging in and listing the team — no phone required.</summary>
        public Task<LibrePlay.IosControl.AppleId.SideloaderResult> TestAppleIdAsync(
            LibrePlay.IosControl.AppleId.AppleIdCredentials creds, Action<string> progress = null,
            System.Threading.CancellationToken ct = default)
            => BuildSideloader().LoginAndListTeamsAsync(creds, progress, ct);

        /// <summary>Sign + install WDA with a free Apple ID (Sideloader does it end-to-end — no
        /// zsign on this path). On success, discover the rewritten bundle id so runwda can launch
        /// it, record an approximate 7-day expiry, and connect.</summary>
        public async Task<(bool Ok, string Detail)> InstallViaAppleIdAsync(string udid,
            LibrePlay.IosControl.AppleId.AppleIdCredentials creds, bool rememberPassword = false,
            Action<string> progress = null, System.Threading.CancellationToken ct = default)
        {
            if (!AppleIdAvailable) return (false, "Sideloader isn't installed — run tools/fetch-sideloader.ps1.");
            if (!File.Exists(IosControlPaths.PristineWdaIpa)) return (false, "The WebDriverAgent IPA is missing.");

            progress?.Invoke("Signing and installing via your Apple ID (this can take a few minutes)…");
            var result = await BuildSideloader()
                .InstallAsync(IosControlPaths.PristineWdaIpa, udid, creds, progress, ct).ConfigureAwait(false);
            if (!result.Success) return (false, result.Detail);

            // Sideloader rewrote the bundle id to a team-specific one; find it so runwda works.
            var realId = await Device.FindInstalledBundleIdAsync(udid, "WebDriverAgentRunner", ct)
                .ConfigureAwait(false);
            if (realId != null)
            {
                Config.WdaBundleId = realId;
                Config.TestRunnerBundleId = realId;
            }
            Config.Udid = udid;

            // Free certs last 7 days; we don't get the exact date from Sideloader, so record an
            // approximate expiry for the countdown and drive the auto-renew off it (Phase 3).
            var approxExpiry = DateTime.UtcNow.AddDays(7);
            _settings.IosDeviceUdid = udid;
            _settings.IosSignatureExpiresUtc = approxExpiry.ToString("o");
            _settings.IosAppleIdEmail = creds.AppleId;
            // Only persisted when the user opted in — enables the Phase 3 unattended renewal.
            _settings.IosAppleIdPasswordProtected = rememberPassword ? P12Protector.Protect(creds.Password) : null;
            _settings.Save();

            return (true, "Installed via your Apple ID. Signature is good for ~7 days; " +
                          "LibrePlay will offer to renew before it lapses.");
        }

        public void Dispose()
        {
            try { Session.Dispose(); } catch { }
            try { Device.Dispose(); } catch { }
        }
    }
}
