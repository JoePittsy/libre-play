using System;
using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LibrePlay.IosControl
{
    public sealed class WdaStatus
    {
        public bool Ready { get; set; }
        public string Message { get; set; }
        public string SessionId { get; set; }
        public string IosVersion { get; set; }
        public string DeviceName { get; set; }
    }

    public interface IWdaClient : IDisposable
    {
        Uri BaseAddress { get; }
        Task<WdaStatus> GetStatusAsync(CancellationToken ct = default);
        Task<string> CreateSessionAsync(CancellationToken ct = default);
        Task DeleteSessionAsync(string sessionId, CancellationToken ct = default);
        Task<(double W, double H)> GetWindowSizeAsync(string sessionId, CancellationToken ct = default);
        Task PerformActionsAsync(string sessionId, string actionsJson, CancellationToken ct = default);
        Task SendKeysAsync(string sessionId, string text, CancellationToken ct = default);
        Task PressButtonAsync(string sessionId, string buttonName, CancellationToken ct = default);
        Task GoHomeAsync(CancellationToken ct = default);
        Task LockAsync(CancellationToken ct = default);
        Task<byte[]> GetScreenshotPngAsync(CancellationToken ct = default);
    }

    /// <summary>
    /// Thin client for WebDriverAgent's HTTP API (port 8100 on the phone). Pure
    /// HttpClient + System.Text.Json — no WebDriver NuGet. Every call logs its
    /// round-trip latency; WDA over Wi-Fi runs 50–200 ms per call, which is why
    /// gestures are batched into single /actions dispatches upstream.
    /// </summary>
    public sealed class WdaClient : IWdaClient
    {
        private readonly HttpClient _http;
        private readonly Action<string> _log;

        /// <summary>Health checks use a short timeout so a dead WDA is diagnosed in
        /// ~2 s; command calls get longer because slow gestures legitimately take it.</summary>
        public static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(2);
        public static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(15);

        public Uri BaseAddress { get; }

        public WdaClient(string host, int port = 8100, HttpMessageHandler handler = null, Action<string> log = null)
        {
            BaseAddress = new Uri($"http://{host}:{port}/");
            _http = handler == null ? new HttpClient() : new HttpClient(handler);
            _http.BaseAddress = BaseAddress;
            _http.Timeout = Timeout.InfiniteTimeSpan;   // per-call timeouts via CTS
            _log = log ?? (_ => { });   // the app passes Log.Info; tests stay silent
        }

        public async Task<WdaStatus> GetStatusAsync(CancellationToken ct = default)
        {
            var value = await CallAsync(HttpMethod.Get, "status", null, StatusTimeout, ct).ConfigureAwait(false);
            var status = new WdaStatus();
            if (value.ValueKind == JsonValueKind.Object)
            {
                if (value.TryGetProperty("ready", out var r) &&
                    (r.ValueKind == JsonValueKind.True || r.ValueKind == JsonValueKind.False))
                    status.Ready = r.GetBoolean();
                else
                    status.Ready = true;   // some WDA builds omit "ready"; a 200 /status is alive
                if (value.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                    status.Message = m.GetString();
                if (value.TryGetProperty("sessionId", out var sid) && sid.ValueKind == JsonValueKind.String)
                    status.SessionId = sid.GetString();
                if (value.TryGetProperty("os", out var os) && os.ValueKind == JsonValueKind.Object)
                {
                    if (os.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String)
                        status.IosVersion = v.GetString();
                    if (os.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                        status.DeviceName = n.GetString();
                }
            }
            return status;
        }

        public async Task<string> CreateSessionAsync(CancellationToken ct = default)
        {
            // Minimal W3C capabilities; WDA fills in defaults and attaches to whatever is
            // foreground. No bundleId — we control the phone, not one app.
            var (value, sessionId) = await CallCoreAsync(HttpMethod.Post, "session",
                "{\"capabilities\":{\"alwaysMatch\":{}}}", CommandTimeout, ct)
                .ConfigureAwait(false);
            if (sessionId == null && value.ValueKind == JsonValueKind.Object &&
                value.TryGetProperty("sessionId", out var sid) && sid.ValueKind == JsonValueKind.String)
                sessionId = sid.GetString();
            if (string.IsNullOrEmpty(sessionId))
                throw new WdaException("no session id", "WDA created a session but returned no sessionId.");
            return sessionId;
        }

        public Task DeleteSessionAsync(string sessionId, CancellationToken ct = default) =>
            CallAsync(HttpMethod.Delete, $"session/{sessionId}", null, CommandTimeout, ct);

        public async Task<(double W, double H)> GetWindowSizeAsync(string sessionId, CancellationToken ct = default)
        {
            var value = await CallAsync(HttpMethod.Get, $"session/{sessionId}/window/size", null,
                CommandTimeout, ct).ConfigureAwait(false);
            if (value.ValueKind != JsonValueKind.Object ||
                !value.TryGetProperty("width", out var w) || !value.TryGetProperty("height", out var h))
                throw new WdaException("bad window size", "window/size did not return {width, height}.");
            return (w.GetDouble(), h.GetDouble());
        }

        public Task PerformActionsAsync(string sessionId, string actionsJson, CancellationToken ct = default) =>
            CallAsync(HttpMethod.Post, $"session/{sessionId}/actions", actionsJson, CommandTimeout, ct);

        public Task SendKeysAsync(string sessionId, string text, CancellationToken ct = default)
        {
            // /wda/keys types into whatever has focus — no element lookup needed.
            string body = JsonSerializer.Serialize(new { value = new[] { text } });
            return CallAsync(HttpMethod.Post, $"session/{sessionId}/wda/keys", body, CommandTimeout, ct);
        }

        public Task PressButtonAsync(string sessionId, string buttonName, CancellationToken ct = default)
        {
            string body = JsonSerializer.Serialize(new { name = buttonName });
            return CallAsync(HttpMethod.Post, $"session/{sessionId}/wda/pressButton", body, CommandTimeout, ct);
        }

        public Task GoHomeAsync(CancellationToken ct = default) =>
            CallAsync(HttpMethod.Post, "wda/homescreen", "{}", CommandTimeout, ct);

        public Task LockAsync(CancellationToken ct = default) =>
            CallAsync(HttpMethod.Post, "wda/lock", "{}", CommandTimeout, ct);

        public async Task<byte[]> GetScreenshotPngAsync(CancellationToken ct = default)
        {
            var value = await CallAsync(HttpMethod.Get, "screenshot", null, CommandTimeout, ct).ConfigureAwait(false);
            if (value.ValueKind != JsonValueKind.String)
                throw new WdaException("bad screenshot", "GET /screenshot did not return a base64 string.");
            return Convert.FromBase64String(value.GetString());
        }

        // ---- plumbing -----------------------------------------------------------------

        private async Task<JsonElement> CallAsync(HttpMethod method, string path, string body,
            TimeSpan timeout, CancellationToken ct)
        {
            var (value, _) = await CallCoreAsync(method, path, body, timeout, ct).ConfigureAwait(false);
            return value;
        }

        private async Task<(JsonElement Value, string SessionId)> CallCoreAsync(HttpMethod method,
            string path, string body, TimeSpan timeout, CancellationToken ct)
        {
            using var req = new HttpRequestMessage(method, path);
            if (body != null)
                req.Content = new StringContent(body, Encoding.UTF8, "application/json");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);

            var sw = Stopwatch.StartNew();
            string json;
            HttpResponseMessage resp = null;
            try
            {
                resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token)
                    .ConfigureAwait(false);
                json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                _log($"[wda] {method} /{path} timed out after {timeout.TotalMilliseconds:F0}ms");
                throw new WdaException("timeout",
                    $"WDA did not answer {method} /{path} within {timeout.TotalSeconds:F0}s.");
            }
            catch (HttpRequestException ex)
            {
                _log($"[wda] {method} /{path} unreachable: {ex.Message}");
                throw new WdaException("unreachable", $"WDA unreachable at {BaseAddress}: {ex.Message}");
            }
            finally { resp?.Dispose(); }

            sw.Stop();
            _log($"[wda] {method} /{path} {sw.ElapsedMilliseconds}ms");

            // Errors arrive as HTTP 500 with a WebDriver error envelope — Unwrap throws the
            // typed WdaException either way, so status code handling collapses into parsing.
            var value = WdaEnvelope.Unwrap(json, out var sid);
            return (value, sid);
        }

        public void Dispose() => _http.Dispose();
    }
}
