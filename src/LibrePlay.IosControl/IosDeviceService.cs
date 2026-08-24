using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LibrePlay.IosControl
{
    public sealed class IosDevice
    {
        public string Udid { get; set; }
        public string Name { get; set; }
        public string ProductType { get; set; }     // e.g. iPhone14,5
        public string ProductVersion { get; set; }  // e.g. 17.5.1
        public override string ToString() => $"{Name ?? ProductType ?? "iPhone"} ({Udid})";
    }

    public sealed class GoIosResult
    {
        public int ExitCode { get; set; }
        public string StdOut { get; set; }
        public string StdErr { get; set; }
        public bool Success => ExitCode == 0;
        public string Combined => string.IsNullOrEmpty(StdErr) ? StdOut : StdOut + "\n" + StdErr;
    }

    public interface IIosDeviceService : IDisposable
    {
        bool ToolAvailable { get; }
        string ToolPath { get; }
        Task<List<IosDevice>> ListDevicesAsync(CancellationToken ct = default);
        Task<(bool Paired, string Detail)> CheckPairedAsync(string udid, CancellationToken ct = default);
        Task<string> GetDeviceNameAsync(string udid, CancellationToken ct = default);
        Task<(bool? Enabled, string Detail)> CheckDeveloperModeAsync(string udid, CancellationToken ct = default);
        Task<GoIosResult> InstallAppAsync(string udid, string ipaPath, CancellationToken ct = default);
        Task<bool> IsAppInstalledAsync(string udid, string bundleId, CancellationToken ct = default);
        Task<string> FindInstalledBundleIdAsync(string udid, string substring, CancellationToken ct = default);
        Task<(int? MajorVersion, string Raw)> GetIosMajorVersionAsync(string udid, CancellationToken ct = default);

        bool TunnelRunning { get; }
        Task<(bool Ok, string Detail)> EnsureTunnelAsync(string udid, CancellationToken ct = default);
        void StopTunnel();

        bool WdaProcessRunning { get; }
        /// <summary>Launch WDA via `ios runwda` and wait for its server-ready line. The
        /// process keeps running; <paramref name="onExited"/> fires if it dies (crash
        /// detection); <paramref name="onServerUrl"/> reports the URL WDA printed
        /// (ServerURLHere→…), our fallback for the phone's IP when AirPlay isn't up yet.</summary>
        Task<(bool Ok, string Detail)> StartWdaAsync(string udid, string bundleId,
            string testRunnerBundleId, string xctestConfig, Action onExited,
            Action<Uri> onServerUrl = null, CancellationToken ct = default);
        void StopWda();
    }

    /// <summary>
    /// Wraps the bundled go-ios binary: short-lived JSON queries (list/info/install) and
    /// two lifecycle-managed long-lived children — the iOS 17+ tunnel (userspace mode, so
    /// no admin rights needed) and `ios runwda`. Both are killed on dispose/app exit;
    /// their output flows into the app log with [go-ios]/[tunnel]/[runwda] prefixes.
    /// </summary>
    public sealed class IosDeviceService : IIosDeviceService
    {
        private readonly Action<string> _log;
        private Process _tunnel;
        private Process _runWda;
        private readonly object _procLock = new object();

        public string ToolPath { get; }
        /// <summary>Where go-ios state (pair records) lives — %APPDATA%\LibrePlay in the app.</summary>
        public string DataDir { get; }

        public IosDeviceService(string toolPath, string dataDir = null, Action<string> log = null)
        {
            ToolPath = toolPath;
            DataDir = dataDir ?? Path.GetTempPath();
            _log = log ?? (_ => { });
        }

        public bool ToolAvailable => !string.IsNullOrEmpty(ToolPath) && File.Exists(ToolPath);

        // ---- short-lived queries ------------------------------------------------------

        public async Task<List<IosDevice>> ListDevicesAsync(CancellationToken ct = default)
        {
            var devices = new List<IosDevice>();
            var r = await RunAsync("list --details", TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            if (!r.Success) return devices;
            try
            {
                // {"deviceList":[{"Udid":"...","ProductName":...,"ProductType":...,"ProductVersion":...}]}
                using var doc = JsonDocument.Parse(FirstJsonObject(r.StdOut));
                if (doc.RootElement.TryGetProperty("deviceList", out var list) &&
                    list.ValueKind == JsonValueKind.Array)
                {
                    foreach (var d in list.EnumerateArray())
                    {
                        if (d.ValueKind == JsonValueKind.String)
                        {
                            devices.Add(new IosDevice { Udid = d.GetString() });   // plain `ios list` shape
                            continue;
                        }
                        if (d.ValueKind != JsonValueKind.Object) continue;
                        // --details fields: Udid, ProductName, ProductType, ProductVersion,
                        // ConnectionType. The friendly DeviceName needs `ios info` (see
                        // GetDeviceNameAsync) — ProductName here is just "iPhone OS".
                        devices.Add(new IosDevice
                        {
                            Udid = Str(d, "Udid") ?? Str(d, "udid"),
                            ProductType = Str(d, "ProductType"),
                            ProductVersion = Str(d, "ProductVersion"),
                        });
                    }
                }
            }
            catch (Exception ex) { _log($"[go-ios] list parse failed: {ex.Message} :: {Trunc(r.StdOut)}"); }
            return devices;
        }

        public async Task<(bool Paired, string Detail)> CheckPairedAsync(string udid, CancellationToken ct = default)
        {
            // `ios info` needs a valid lockdown pair record; an unpaired/untrusted device
            // errors out — which is exactly the signal we want.
            var r = await RunAsync($"info --udid={udid}", TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            if (r.Success) return (true, "Paired (lockdown trust established).");
            string err = Trunc(r.Combined);
            return (false, err.Length > 0 ? err : "Device did not answer — plug in via USB once and tap Trust.");
        }

        public async Task<(bool? Enabled, string Detail)> CheckDeveloperModeAsync(string udid, CancellationToken ct = default)
        {
            // `ios devmode get` → {"DeveloperModeEnabled": true|false}. iOS <16 has no
            // Developer Mode at all — an error is reported as unknown, not as a blocker.
            var r = await RunAsync($"devmode get --udid={udid}", TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            var text = r.Combined ?? "";
            try
            {
                using var doc = JsonDocument.Parse(FirstJsonObject(text));
                if (doc.RootElement.TryGetProperty("DeveloperModeEnabled", out var e) &&
                    (e.ValueKind == JsonValueKind.True || e.ValueKind == JsonValueKind.False))
                {
                    return e.GetBoolean()
                        ? ((bool?)true, "Developer Mode is on.")
                        : ((bool?)false, "Developer Mode is OFF — enable it on the phone: Settings › Privacy & Security › Developer Mode (the toggle appears after the first app install; the phone reboots).");
                }
            }
            catch { }
            // Text-mode fallback: "Developer mode enabled: true/false".
            if (text.IndexOf("enabled: true", StringComparison.OrdinalIgnoreCase) >= 0)
                return (true, "Developer Mode is on.");
            if (text.IndexOf("enabled: false", StringComparison.OrdinalIgnoreCase) >= 0)
                return (false, "Developer Mode is OFF — enable it on the phone: Settings › Privacy & Security › Developer Mode (the toggle appears after the first app install; the phone reboots).");
            return (null, "Couldn't read Developer Mode state: " + Trunc(text));
        }

        /// <summary>The friendly name lives in lockdown's GetValues (`ios info`), not in
        /// `ios list --details` — fetched separately for wizard/hub display.</summary>
        public async Task<string> GetDeviceNameAsync(string udid, CancellationToken ct = default)
        {
            var r = await RunAsync($"info --udid={udid}", TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            if (!r.Success) return null;
            try
            {
                using var doc = JsonDocument.Parse(FirstJsonObject(r.StdOut));
                return Str(doc.RootElement, "DeviceName");
            }
            catch { return null; }
        }

        /// <summary>go-ios on Windows talks to Apple's usbmuxd at 127.0.0.1:27015 — served
        /// by the Apple Mobile Device Service (installed with iTunes / Apple Devices).
        /// A refused connection is the #1 setup blocker, so diagnostics check it directly.</summary>
        public static async Task<bool> UsbmuxAvailableAsync(CancellationToken ct = default)
        {
            try
            {
                using var tcp = new System.Net.Sockets.TcpClient();
                var connect = tcp.ConnectAsync("127.0.0.1", 27015);
                var done = await Task.WhenAny(connect, Task.Delay(1500, ct)).ConfigureAwait(false);
                return done == connect && tcp.Connected;
            }
            catch { return false; }
        }

        public async Task<GoIosResult> InstallAppAsync(string udid, string ipaPath, CancellationToken ct = default)
        {
            // Installs run minutes on slow devices; give them room.
            return await RunAsync($"install --path=\"{ipaPath}\" --udid={udid}",
                TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
        }

        public async Task<bool> IsAppInstalledAsync(string udid, string bundleId, CancellationToken ct = default)
        {
            var r = await RunAsync($"apps --udid={udid}", TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            return r.Success && r.StdOut != null &&
                   r.StdOut.IndexOf(bundleId, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>Find an installed bundle id containing <paramref name="substring"/>. Needed
        /// because the free-account path (Sideloader) rewrites WebDriverAgent's bundle id to a
        /// team-specific one, so `runwda` can't assume the default com.facebook…xctrunner.</summary>
        public async Task<string> FindInstalledBundleIdAsync(string udid, string substring,
            CancellationToken ct = default)
        {
            var r = await RunAsync($"apps --udid={udid}", TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            if (!r.Success || string.IsNullOrEmpty(r.StdOut)) return null;
            try
            {
                using var doc = JsonDocument.Parse(FirstJsonToken(r.StdOut));
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    foreach (var app in doc.RootElement.EnumerateArray())
                    {
                        var id = Str(app, "CFBundleIdentifier") ?? Str(app, "bundleId");
                        if (id != null && id.IndexOf(substring, StringComparison.OrdinalIgnoreCase) >= 0)
                            return id;
                    }
            }
            catch { }
            return null;
        }

        public async Task<(int? MajorVersion, string Raw)> GetIosMajorVersionAsync(string udid, CancellationToken ct = default)
        {
            var devices = await ListDevicesAsync(ct).ConfigureAwait(false);
            foreach (var d in devices)
            {
                if (!string.Equals(d.Udid, udid, StringComparison.OrdinalIgnoreCase)) continue;
                var v = d.ProductVersion;
                if (!string.IsNullOrEmpty(v))
                {
                    var dot = v.IndexOf('.');
                    if (int.TryParse(dot > 0 ? v.Substring(0, dot) : v, out var major))
                        return (major, v);
                }
                return (null, v);
            }
            return (null, null);
        }

        // ---- tunnel (iOS 17+) -----------------------------------------------------------

        public bool TunnelRunning
        {
            get { lock (_procLock) return _tunnel != null && !_tunnel.HasExited; }
        }

        /// <summary>Start `ios tunnel start --userspace` if not already running. Userspace
        /// mode needs NO admin rights (go-ios only demands an admin shell for TUN mode) and
        /// keeps the child's output capturable, so this runs as a normal managed process.
        /// Pair records are kept in a stable app dir (go-ios defaults to the CWD otherwise).
        /// iOS &lt; 17 needs no tunnel: callers skip based on GetIosMajorVersionAsync.</summary>
        public async Task<(bool Ok, string Detail)> EnsureTunnelAsync(string udid, CancellationToken ct = default)
        {
            lock (_procLock)
            {
                if (_tunnel != null && !_tunnel.HasExited) return (true, "Tunnel already running.");
                _tunnel = null;
            }

            // Health probe first: another instance (or a previous run) may already serve it.
            if (await TunnelHealthyAsync(ct).ConfigureAwait(false))
                return (true, "Tunnel already up (external).");

            string pairDir = Path.Combine(DataDir, "go-ios-pair-records");
            try { Directory.CreateDirectory(pairDir); } catch { }

            var psi = new ProcessStartInfo
            {
                FileName = ToolPath,
                Arguments = $"tunnel start --userspace --pair-record-path=\"{pairDir}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            Process p;
            var recent = new Queue<string>();
            try
            {
                p = Process.Start(psi);
                if (p == null) return (false, "Tunnel process failed to start.");
            }
            catch (Exception ex)
            {
                return (false, "Couldn't start the tunnel: " + ex.Message);
            }

            void OnLine(string line)
            {
                if (string.IsNullOrEmpty(line)) return;
                _log("[tunnel] " + line);
                lock (recent) { recent.Enqueue(line); while (recent.Count > 3) recent.Dequeue(); }
            }
            p.OutputDataReceived += (s, e) => OnLine(e.Data);
            p.ErrorDataReceived += (s, e) => OnLine(e.Data);
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();

            lock (_procLock) _tunnel = p;
            _log($"[go-ios] tunnel starting (userspace, pid {p.Id})");

            // Give it up to ~20s to come up, polling the tunnel API (port 60105).
            for (int i = 0; i < 20; i++)
            {
                await Task.Delay(1000, ct).ConfigureAwait(false);
                if (p.HasExited)
                {
                    string tail;
                    lock (recent) tail = string.Join(" | ", recent);
                    return (false, "Tunnel exited: " + (tail.Length > 0 ? tail : "(no output)"));
                }
                if (await TunnelHealthyAsync(ct).ConfigureAwait(false))
                    return (true, "Tunnel up (userspace).");
            }
            return (false, "Tunnel didn't report ready within 20s — is the phone plugged in via USB " +
                           "and Apple's device support (iTunes / Apple Devices) installed?");
        }

        /// <summary>`ios tunnel ls` asks the running tunnel daemon over its local API —
        /// works unelevated, and an empty/error answer means no tunnel.</summary>
        private async Task<bool> TunnelHealthyAsync(CancellationToken ct)
        {
            var r = await RunAsync("tunnel ls", TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            if (!r.Success || string.IsNullOrWhiteSpace(r.StdOut)) return false;
            try
            {
                using var doc = JsonDocument.Parse(FirstJsonToken(r.StdOut));
                return doc.RootElement.ValueKind == JsonValueKind.Array
                    ? doc.RootElement.GetArrayLength() > 0
                    : doc.RootElement.ValueKind == JsonValueKind.Object;
            }
            catch { return false; }
        }

        public void StopTunnel()
        {
            lock (_procLock)
            {
                KillTree(ref _tunnel, "tunnel");
            }
        }

        // ---- runwda ---------------------------------------------------------------------

        public bool WdaProcessRunning
        {
            get { lock (_procLock) return _runWda != null && !_runWda.HasExited; }
        }

        public async Task<(bool Ok, string Detail)> StartWdaAsync(string udid, string bundleId,
            string testRunnerBundleId, string xctestConfig, Action onExited,
            Action<Uri> onServerUrl = null, CancellationToken ct = default)
        {
            StopWda();

            // --log-output=- relays the test runner's own log (incl. WDA's ServerURLHere
            // marker) to stdout; go-ios discards it otherwise and prints no ready line itself.
            var args = $"runwda --bundleid={bundleId} --testrunnerbundleid={testRunnerBundleId} " +
                       $"--xctestconfig={xctestConfig} --log-output=- --udid={udid}";
            var psi = new ProcessStartInfo
            {
                FileName = ToolPath,
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            string lastLine = "";

            Process p;
            try { p = Process.Start(psi); }
            catch (Exception ex) { return (false, "runwda failed to start: " + ex.Message); }
            if (p == null) return (false, "runwda failed to start.");

            void OnLine(string line)
            {
                if (string.IsNullOrEmpty(line)) return;
                lastLine = line;
                _log("[runwda] " + line);
                // WDA's own log line, relayed by go-ios: ServerURLHere->http://…:8100<-ServerURLHere.
                // go-ios also prints a "WebDriverAgent started" info line — accept either.
                int urlStart = line.IndexOf("ServerURLHere->", StringComparison.OrdinalIgnoreCase);
                if (urlStart >= 0)
                {
                    var rest = line.Substring(urlStart + "ServerURLHere->".Length);
                    int urlEnd = rest.IndexOf("<-", StringComparison.Ordinal);
                    var urlText = (urlEnd >= 0 ? rest.Substring(0, urlEnd) : rest).Trim();
                    if (Uri.TryCreate(urlText, UriKind.Absolute, out var url))
                    {
                        try { onServerUrl?.Invoke(url); } catch { }
                    }
                    ready.TrySetResult(true);
                }
                else if (line.IndexOf("WebDriverAgent started", StringComparison.OrdinalIgnoreCase) >= 0)
                    ready.TrySetResult(true);
            }

            p.OutputDataReceived += (s, e) => OnLine(e.Data);
            p.ErrorDataReceived += (s, e) => OnLine(e.Data);
            p.EnableRaisingEvents = true;
            p.Exited += (s, e) =>
            {
                _log($"[runwda] exited (code {SafeExitCode(p)})");
                ready.TrySetResult(false);
                onExited?.Invoke();
            };
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();

            lock (_procLock) _runWda = p;
            _log($"[go-ios] runwda started (pid {p.Id}): {args}");

            // Wait for the ready line — first launch on a phone can take ~30s (xctest boot).
            var timeout = Task.Delay(TimeSpan.FromSeconds(60), ct);
            var done = await Task.WhenAny(ready.Task, timeout).ConfigureAwait(false);
            if (done == timeout)
            {
                // No marker but still alive: not fatal — the ServerURLHere line only shows
                // with --log-output relaying working; the caller's /status poll decides.
                if (!p.HasExited)
                    return (true, "runwda is running (no ready marker seen) — polling /status.");
                return (false, "WDA didn't report ready within 60s. Last output: " + Trunc(lastLine));
            }
            if (!ready.Task.Result)
                return (false, "runwda exited before WDA was ready. Last output: " + Trunc(lastLine) +
                               " (is the WDA signature still valid, and Developer Mode on?)");
            return (true, "WDA is up.");
        }

        public void StopWda()
        {
            lock (_procLock)
            {
                KillTree(ref _runWda, "runwda");
            }
        }

        // ---- plumbing -------------------------------------------------------------------

        private async Task<GoIosResult> RunAsync(string args, TimeSpan timeout, CancellationToken ct)
        {
            if (!ToolAvailable)
                return new GoIosResult { ExitCode = -1, StdErr = $"go-ios not found at '{ToolPath}'." };

            var psi = new ProcessStartInfo
            {
                FileName = ToolPath,
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var p = new Process { StartInfo = psi };
            var stdout = new System.Text.StringBuilder();
            var stderr = new System.Text.StringBuilder();
            p.OutputDataReceived += (s, e) => { if (e.Data != null) lock (stdout) stdout.AppendLine(e.Data); };
            p.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (stderr) stderr.AppendLine(e.Data); };

            try { p.Start(); }
            catch (Exception ex)
            {
                return new GoIosResult { ExitCode = -1, StdErr = "go-ios failed to start: " + ex.Message };
            }
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            try
            {
                await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return new GoIosResult
                {
                    ExitCode = -1,
                    StdOut = stdout.ToString(),
                    StdErr = $"go-ios {args.Split(' ')[0]} timed out after {timeout.TotalSeconds:F0}s.",
                };
            }

            var result = new GoIosResult
            {
                ExitCode = p.ExitCode,
                StdOut = stdout.ToString().Trim(),
                StdErr = stderr.ToString().Trim(),
            };
            if (!result.Success)
                _log($"[go-ios] {args.Split(' ')[0]} exit {result.ExitCode}: {Trunc(result.Combined)}");
            return result;
        }

        /// <summary>go-ios mixes log lines (JSON-per-line on stderr, sometimes stdout) with
        /// the payload; grab the first standalone JSON object/array in the text.</summary>
        internal static string FirstJsonObject(string text) => FirstJsonToken(text);

        internal static string FirstJsonToken(string text)
        {
            if (string.IsNullOrEmpty(text)) return "{}";
            int obj = text.IndexOf('{');
            int arr = text.IndexOf('[');
            int start = (obj < 0) ? arr : (arr < 0 ? obj : Math.Min(obj, arr));
            if (start < 0) return "{}";
            char open = text[start], close = open == '{' ? '}' : ']';
            int depth = 0; bool inStr = false;
            for (int i = start; i < text.Length; i++)
            {
                char c = text[i];
                if (inStr)
                {
                    if (c == '\\') i++;
                    else if (c == '"') inStr = false;
                    continue;
                }
                if (c == '"') inStr = true;
                else if (c == open) depth++;
                else if (c == close && --depth == 0) return text.Substring(start, i - start + 1);
            }
            return text.Substring(start);
        }

        private static string Str(JsonElement e, string name) =>
            e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

        private static string Trunc(string s)
        {
            s = (s ?? "").Trim();
            return s.Length <= 300 ? s : s.Substring(0, 300) + "…";
        }

        private static int SafeExitCode(Process p)
        {
            try { return p.ExitCode; } catch { return -1; }
        }

        private void KillTree(ref Process p, string label)
        {
            if (p == null) return;
            try
            {
                if (!p.HasExited)
                {
                    p.Kill(entireProcessTree: true);
                    _log($"[go-ios] {label} killed (pid {p.Id})");
                }
            }
            catch { }
            finally { try { p.Dispose(); } catch { } p = null; }
        }

        public void Dispose()
        {
            StopWda();
            StopTunnel();
        }
    }
}
