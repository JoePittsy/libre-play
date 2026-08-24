using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LibrePlay.IosControl.AppleId
{
    /// <summary>Credentials + 2FA supplier for a Sideloader run. TwoFactor is async because it
    /// pops a UI dialog; returning null cancels the login.</summary>
    public sealed class AppleIdCredentials
    {
        public string AppleId { get; set; }
        public string Password { get; set; }
        /// <summary>Called when Sideloader asks for the 2FA code; return the code, or null to abort.</summary>
        public Func<Task<string>> RequestTwoFactorAsync { get; set; }
    }

    public sealed class SideloaderResult
    {
        public bool Success { get; set; }
        public int ExitCode { get; set; }
        public string Detail { get; set; }
        public string Transcript { get; set; }
    }

    /// <summary>
    /// Drives the GPL-3.0 Sideloader CLI as a shell-out sidecar (separate process — never linked)
    /// to sign+install WebDriverAgent with a free Apple ID. Sideloader is interactive-only, so we
    /// redirect stdin/stdout and answer its "Apple ID:" / "Password:" / 2FA prompts as they appear,
    /// via <see cref="SideloaderPromptDriver"/>. The per-machine anisette identity persists under
    /// SIDELOADER_CONFIG_DIR (which we pin into %APPDATA%\LibrePlay), so it stays Apple-trusted
    /// across runs — the basis for (mostly) unattended weekly re-signs.
    /// </summary>
    public sealed class SideloaderClient
    {
        private readonly string _exePath;
        private readonly string _configDir;
        private readonly Action<string> _log;
        private readonly string _transcriptPath;
        private readonly object _transcriptLock = new object();
        private System.IO.StreamWriter _transcript;

        /// <param name="transcriptPath">If set, every byte Sideloader writes (stdout AND stderr)
        /// is mirrored here, flushed per line — the reliable place to see what it's doing, since
        /// signing is mostly silent on stderr and Serilog rolls/buffers.</param>
        public SideloaderClient(string exePath, string configDir, Action<string> log = null,
            string transcriptPath = null)
        {
            _exePath = exePath;
            _configDir = configDir;
            _log = log ?? (_ => { });
            _transcriptPath = transcriptPath;
        }

        public bool Available => !string.IsNullOrEmpty(_exePath) && File.Exists(_exePath);

        /// <summary>Log in and list teams — the minimal proof that Apple ID auth + anisette work
        /// on this machine (the Phase 1 checkpoint), without touching the phone.</summary>
        public Task<SideloaderResult> LoginAndListTeamsAsync(AppleIdCredentials creds,
            Action<string> progress = null, CancellationToken ct = default) =>
            // -i (--interactive) is a flag ON the subcommand, not global: it must follow the
            // command chain (`team list -i`), or argparse rejects it as "unrecognized argument -i".
            // Generous timeout: the FIRST run downloads Apple's ~100MB+ APK to extract the anisette
            // libraries (one-time, cached), which can take several minutes on a slow link.
            RunAsync(new[] { "team", "list", "-i" }, creds, TimeSpan.FromMinutes(15), progress, ct);

        /// <summary>End-to-end: log in, register the device, issue cert + profile, sign the given
        /// IPA and install it to the connected phone. Sideloader does the whole thing (no zsign
        /// on this path). Needs the phone connected (libimobiledevice/usbmux).</summary>
        public Task<SideloaderResult> InstallAsync(string ipaPath, string udid,
            AppleIdCredentials creds, Action<string> progress = null, CancellationToken ct = default)
        {
            // -i is a flag of `install`, so it follows the subcommand (see LoginAndListTeamsAsync).
            var args = udid != null
                ? new[] { "install", "-i", "--udid", udid, ipaPath }
                : new[] { "install", "-i", ipaPath };
            return RunAsync(args, creds, TimeSpan.FromMinutes(15), progress, ct);
        }

        private async Task<SideloaderResult> RunAsync(string[] args, AppleIdCredentials creds,
            TimeSpan timeout, Action<string> progress, CancellationToken ct)
        {
            if (!Available)
                return Fail(-1, $"Sideloader isn't installed at '{_exePath}'. Run tools/fetch-sideloader.ps1.");
            if (creds == null || string.IsNullOrEmpty(creds.AppleId))
                return Fail(-1, "No Apple ID supplied.");

            var psi = new ProcessStartInfo
            {
                FileName = _exePath,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(_exePath),
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            // Pin the anisette identity + provisioning under our control so it persists between runs.
            psi.EnvironmentVariables["SIDELOADER_CONFIG_DIR"] = _configDir;
            try { Directory.CreateDirectory(_configDir); } catch { }

            var log = new StringBuilder();               // meaningful (newline-terminated) lines, both streams
            var logLock = new object();
            bool armed2fa = false;                       // login reached — safe to watch for the 2FA idle
            OpenTranscript(args);

            void RecordLine(string line)
            {
                if (line.Trim().Length == 0) return;
                _log("[sideloader] " + line.TrimEnd());
                lock (logLock) log.AppendLine(line.TrimEnd());
                // The Apple ID prompt is preceded by this FLUSHED log line; once we've seen it,
                // login is underway and a subsequent stall means it's blocked on the (unflushed)
                // 2FA prompt.
                if (line.IndexOf("account informations", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    line.IndexOf("Logging in", StringComparison.OrdinalIgnoreCase) >= 0)
                    armed2fa = true;
                ReportStage(line, progress);
            }

            using var p = new Process { StartInfo = psi };
            try { p.Start(); }
            catch (Exception ex) { CloseTranscript(); return Fail(-1, "Sideloader failed to start: " + ex.Message); }

            // CREDENTIALS UP-FRONT. Sideloader prints its prompts with a bare write() and no
            // newline; on a redirected (non-TTY) stdout those never flush, so we can NEVER see
            // "Apple ID:" / "Password:" to answer them — waiting deadlocks (the exact hang users
            // hit). Instead we queue the answers in the stdin pipe now; Sideloader's readln /
            // readPasswordLine consume them in order when it reaches the login step. Proven: piping
            // input up-front works end-to-end.
            try
            {
                await p.StandardInput.WriteLineAsync(creds.AppleId).ConfigureAwait(false);
                await p.StandardInput.WriteLineAsync(creds.Password ?? "").ConfigureAwait(false);
                await p.StandardInput.FlushAsync().ConfigureAwait(false);
            }
            catch { }

            var stderrPump = Task.Run(async () =>
            {
                var b = new char[1024];
                int n;
                while ((n = await p.StandardError.ReadAsync(b, 0, b.Length).ConfigureAwait(false)) > 0)
                {
                    var s = new string(b, 0, n);
                    WriteTranscript(s);
                    foreach (var line in s.Split('\n')) RecordLine(line);
                }
            });

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);

            // 2FA strategy — no prompt detection (Sideloader's 2FA prompt never flushes over a
            // pipe, and ConPTY buffers it too). Instead, the moment login starts we REVEAL the
            // 2FA field and let the user type the code that arrives on their phone. Sideloader's
            // (blocked, invisible) readln consumes whatever we write, whenever it's ready. If the
            // account has no 2FA, the field is simply never used. Robust and timing-free.
            Task<string> twoFaTask = null;
            bool sent2fa = false;
            var lineBuf = new StringBuilder();
            try
            {
                var buf = new char[512];
                while (true)
                {
                    var readTask = p.StandardOutput.ReadAsync(buf, 0, buf.Length);
                    var tick = Task.Delay(TimeSpan.FromSeconds(1), cts.Token);
                    var done = await Task.WhenAny(readTask, tick).ConfigureAwait(false);
                    if (cts.IsCancellationRequested) throw new OperationCanceledException();

                    if (done == readTask)
                    {
                        int n = await readTask.ConfigureAwait(false);
                        if (n == 0) break;   // stdout closed → process finishing
                        var chunk = new string(buf, 0, n);
                        WriteTranscript(chunk);
                        ReportPercent(chunk, progress);   // APK download bar (no newlines)
                        lineBuf.Append(chunk);
                        int nl;
                        while ((nl = FindNewline(lineBuf)) >= 0)
                        {
                            RecordLine(lineBuf.ToString(0, nl));
                            lineBuf.Remove(0, nl + 1);
                        }
                    }

                    // Once login has begun, offer the 2FA field (one time).
                    if (armed2fa && twoFaTask == null && creds.RequestTwoFactorAsync != null)
                    {
                        _log("[sideloader] login reached — 2FA code field available");
                        progress?.Invoke("Signing in… if Apple sends a code to your phone, type it in the box above.");
                        twoFaTask = creds.RequestTwoFactorAsync();
                    }
                    // When the user submits a code, type it into Sideloader's waiting stdin.
                    if (twoFaTask != null && !sent2fa && twoFaTask.IsCompleted)
                    {
                        string code = null;
                        try { code = twoFaTask.Result; } catch { }
                        if (!string.IsNullOrEmpty(code))
                        {
                            sent2fa = true;
                            _log("[sideloader] submitting 2FA code");
                            progress?.Invoke("Verifying code…");
                            try
                            {
                                await p.StandardInput.WriteLineAsync(code).ConfigureAwait(false);
                                await p.StandardInput.FlushAsync().ConfigureAwait(false);
                            }
                            catch { }
                        }
                    }
                }

                await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                TryKill(p);
                return Fail(-1, ct.IsCancellationRequested ? "Cancelled." :
                    $"Sideloader timed out after {timeout.TotalMinutes:F0} min (stuck waiting on the phone, " +
                    "the network, or a two-factor code).", log.ToString());
            }
            finally { try { await stderrPump.ConfigureAwait(false); } catch { } CloseTranscript(); }

            int code2 = SafeExit(p);
            bool ok = code2 == 0;
            return new SideloaderResult
            {
                Success = ok,
                ExitCode = code2,
                Detail = ok ? "Success." : SummariseFailure(log.ToString(), log.ToString()),
                Transcript = log.ToString(),
            };
        }

        private static int FindNewline(StringBuilder sb)
        {
            for (int i = 0; i < sb.Length; i++) if (sb[i] == '\n') return i;
            return -1;
        }

        // ---- transcript + stage reporting -----------------------------------------------

        private void OpenTranscript(string[] args)
        {
            if (string.IsNullOrEmpty(_transcriptPath)) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_transcriptPath));
                _transcript = new StreamWriter(_transcriptPath, append: false) { AutoFlush = true };
                _transcript.WriteLine($"=== sideloader {string.Join(' ', args)} ===");
            }
            catch { _transcript = null; }
        }

        private void WriteTranscript(string s)
        {
            if (_transcript == null) return;
            lock (_transcriptLock) { try { _transcript.Write(s); } catch { } }
        }

        private void CloseTranscript()
        {
            lock (_transcriptLock)
            {
                try { _transcript?.Flush(); _transcript?.Dispose(); } catch { }
                _transcript = null;
            }
        }

        /// <summary>Map Sideloader's slf4d log lines to friendly progress so the UI shows what
        /// stage it's on (signing is otherwise a silent multi-minute wait).</summary>
        private void ReportStage(string line, Action<string> progress)
        {
            if (progress == null) return;
            bool Has(string s) => line.IndexOf(s, StringComparison.OrdinalIgnoreCase) >= 0;
            if (Has("Downloading APK"))
                progress("First-time setup: downloading Apple support files (one-time, can take a few minutes)…");
            else if (Has("DeveloperSession") || Has("Logging in"))
                progress("Signing in to Apple…");
            else if (Has("provisioning") || Has("register") && Has("device"))
                progress("Registering your device with Apple…");
            else if (Has("certificate") || Has("CSR"))
                progress("Creating a signing certificate…");
            else if (Has("Signing"))
                progress("Signing WebDriverAgent (the slow part — a few minutes)…");
            else if (Has("Installing"))
                progress("Installing WebDriverAgent to your iPhone…");
        }

        private double _lastPct = -1;
        /// <summary>Pull the latest "NN.NN % completed" out of a stdout chunk and report it as a
        /// download percentage — only when it moved enough to be worth a UI update.</summary>
        private void ReportPercent(string chunk, Action<string> progress)
        {
            if (progress == null) return;
            int idx = chunk.LastIndexOf("% completed", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return;
            int start = idx;
            while (start > 0 && (char.IsDigit(chunk[start - 1]) || chunk[start - 1] == '.' || chunk[start - 1] == ' '))
                start--;
            var numText = chunk.Substring(start, idx - start).Trim();
            if (double.TryParse(numText, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var pct) &&
                (pct >= _lastPct + 1 || pct >= 99.9))
            {
                _lastPct = pct;
                progress($"Downloading Apple support files… {pct:F0}% (one-time setup)");
            }
        }

        /// <summary>Pull a human-usable reason out of Sideloader's plain-text output. Its errors
        /// surface as thrown-exception text; grab the most telling line.</summary>
        public static string SummariseFailure(string stdout, string stderr)
        {
            string[] needles = { "error", "invalid", "incorrect", "failed", "denied",
                                 "not found", "expired", "locked", "exception" };
            foreach (var src in new[] { stdout ?? "", stderr ?? "" })
                foreach (var line in src.Split('\n'))
                {
                    var t = line.Trim();
                    if (t.Length == 0) continue;
                    foreach (var nkey in needles)
                        if (t.IndexOf(nkey, StringComparison.OrdinalIgnoreCase) >= 0)
                            return Trim(t);
                }
            return "Sideloader reported a failure (see the log for details).";
        }

        private static string Trim(string s) => s.Length <= 300 ? s : s.Substring(0, 300) + "…";

        private static SideloaderResult Fail(int code, string detail, string transcript = null) =>
            new SideloaderResult { Success = false, ExitCode = code, Detail = detail, Transcript = transcript };

        private static int SafeExit(Process p) { try { return p.ExitCode; } catch { return -1; } }
        private static void TryKill(Process p) { try { if (!p.HasExited) p.Kill(true); } catch { } }
    }
}
