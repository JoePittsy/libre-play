using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace LibrePlay.IosControl.Signing
{
    /// <summary>
    /// Backend A: re-sign the bundled pristine WDA IPA with a user-supplied signing
    /// identity (.p12 + .mobileprovision) via the bundled zsign CLI. Idempotent by
    /// construction — every run starts from the pristine IPA, so Repair/Reinstall and
    /// the 7-day re-sign are the same code path.
    /// </summary>
    public sealed class ZsignWdaSigner : IWdaSigner
    {
        private readonly string _zsignPath;
        private readonly string _p12Path;
        private readonly string _p12Password;
        private readonly string _provisionPath;
        private readonly Action<string> _log;

        public string DisplayName => "Certificate + provisioning profile (zsign)";
        public MobileProvision Provision { get; }
        public DateTime? SignatureExpiresUtc => Provision?.ExpirationDate;

        public ZsignWdaSigner(string zsignPath, string p12Path, string p12Password,
            string provisionPath, Action<string> log = null)
        {
            _zsignPath = zsignPath;
            _p12Path = p12Path;
            _p12Password = p12Password ?? "";
            _provisionPath = provisionPath;
            _log = log ?? (_ => { });

            // Parse eagerly: a bad profile should fail at import time in the wizard, not
            // mid-install. Expiry/team/devices also feed the UI before any signing runs.
            Provision = MobileProvision.ParseFile(provisionPath);
        }

        /// <summary>Preflight without signing: expired profile / missing device / missing
        /// files produce actionable messages for the wizard and diagnostics.</summary>
        public string Preflight(string deviceUdid, DateTime utcNow)
        {
            if (!File.Exists(_zsignPath)) return $"zsign not found at '{_zsignPath}' — reinstall the app.";
            if (!File.Exists(_p12Path)) return $"Certificate not found: {_p12Path}";
            if (!File.Exists(_provisionPath)) return $"Provisioning profile not found: {_provisionPath}";
            if (Provision.IsExpired(utcNow))
                return $"The provisioning profile expired {Provision.ExpirationDate:yyyy-MM-dd}. " +
                       "Export a fresh one and re-sign.";
            if (Provision.ProvisionedDevices.Count > 0 && deviceUdid != null &&
                !Provision.ContainsDevice(deviceUdid))
                return $"This phone (UDID {deviceUdid}) is not in the provisioning profile — add the " +
                       "device in your Apple Developer account and re-export the profile.";
            return null;
        }

        public async Task<SignResult> SignAsync(string sourceIpaPath, string outputIpaPath,
            CancellationToken ct = default)
        {
            if (!File.Exists(sourceIpaPath))
                return Fail($"Pristine WDA IPA not found at '{sourceIpaPath}'.");
            var preflight = Preflight(null, DateTime.UtcNow);
            if (preflight != null) return Fail(preflight);

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputIpaPath)));
            try { File.Delete(outputIpaPath); } catch { }

            // Free-account profiles are single-app-id: the signed bundle id MUST match the
            // profile's app id, so we let the profile dictate it (-b). Wildcard/paid
            // profiles return null and keep WDA's original bundle id.
            string bundleId = Provision.RequiredBundleId();
            string bundleArg = bundleId != null ? $" -b \"{bundleId}\"" : "";

            var psi = new ProcessStartInfo
            {
                FileName = _zsignPath,
                Arguments = $"-k \"{_p12Path}\" -p \"{_p12Password}\" -m \"{_provisionPath}\"" +
                            $"{bundleArg} -z 3 -o \"{outputIpaPath}\" \"{sourceIpaPath}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            var output = new System.Text.StringBuilder();
            using var p = new Process { StartInfo = psi };
            p.OutputDataReceived += (s, e) => { if (e.Data != null) { lock (output) output.AppendLine(e.Data); _log("[zsign] " + e.Data); } };
            p.ErrorDataReceived += (s, e) => { if (e.Data != null) { lock (output) output.AppendLine(e.Data); _log("[zsign] " + e.Data); } };

            try { p.Start(); }
            catch (Exception ex) { return Fail("zsign failed to start: " + ex.Message); }
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMinutes(3));
            try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return Fail("zsign timed out after 3 minutes.");
            }

            if (p.ExitCode != 0 || !File.Exists(outputIpaPath))
            {
                var text = output.ToString();
                string hint = text.IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0
                    ? " (wrong .p12 password?)" : "";
                return Fail($"zsign exit {p.ExitCode}{hint}: {Trunc(text)}");
            }

            _log($"[zsign] signed OK → {outputIpaPath} (bundle id {(bundleId ?? "unchanged")}, " +
                 $"expires {Provision.ExpirationDate:yyyy-MM-dd})");
            return new SignResult
            {
                Success = true,
                SignedIpaPath = outputIpaPath,
                BundleId = bundleId,
                SignatureExpiresUtc = Provision.ExpirationDate,
                Detail = "Signed.",
            };
        }

        private static SignResult Fail(string detail) => new SignResult { Success = false, Detail = detail };

        private static string Trunc(string s)
        {
            s = (s ?? "").Trim();
            return s.Length <= 400 ? s : s.Substring(s.Length - 400);   // zsign errors come last
        }
    }
}
