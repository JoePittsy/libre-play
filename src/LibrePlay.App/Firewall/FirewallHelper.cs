using System;
using System.Diagnostics;
using System.Security.Principal;
using System.Text;

namespace LibrePlay.App.Firewall
{
    public sealed class FirewallResult
    {
        public bool Success { get; set; }
        public bool NeedsElevation { get; set; }
        public string Message { get; set; }
    }

    /// <summary>
    /// Creates inbound Windows Firewall rules for AirPlay: mDNS (UDP 5353) plus the AirPlay
    /// control/data TCP+UDP ports. Rule creation needs elevation; when the app is not elevated
    /// this reports that clearly instead of failing silently.
    /// </summary>
    public static class FirewallHelper
    {
        private const string RulePrefix = "LibrePlay";

        public static bool IsElevated()
        {
            try
            {
                using var id = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        public static bool RulesExist()
        {
            var (code, output) = RunNetsh($"advfirewall firewall show rule name=\"{RulePrefix} mDNS (UDP 5353)\"");
            return code == 0 && output.IndexOf("Rule Name", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static FirewallResult EnsureRules(ushort airTunesPort, ushort airPlayPort)
        {
            if (!IsElevated())
            {
                return new FirewallResult
                {
                    Success = false,
                    NeedsElevation = true,
                    Message = "Firewall rules could not be created because LibrePlay is not running as " +
                              "Administrator. Either re-launch as Administrator, or add inbound rules " +
                              $"manually for: UDP 5353 (mDNS), TCP+UDP {airTunesPort} and {airPlayPort} (AirPlay)."
                };
            }

            var sb = new StringBuilder();
            bool ok = true;

            ok &= AddRule($"{RulePrefix} mDNS (UDP 5353)", "UDP", 5353, sb);
            ok &= AddRule($"{RulePrefix} AirTunes TCP {airTunesPort}", "TCP", airTunesPort, sb);
            ok &= AddRule($"{RulePrefix} AirTunes UDP {airTunesPort}", "UDP", airTunesPort, sb);
            ok &= AddRule($"{RulePrefix} AirPlay TCP {airPlayPort}", "TCP", airPlayPort, sb);
            ok &= AddRule($"{RulePrefix} AirPlay UDP {airPlayPort}", "UDP", airPlayPort, sb);

            return new FirewallResult
            {
                Success = ok,
                NeedsElevation = false,
                Message = ok ? "Windows Firewall inbound rules for AirPlay are in place."
                             : "Some firewall rules could not be created:\n" + sb
            };
        }

        private static bool AddRule(string name, string protocol, int port, StringBuilder log)
        {
            // Delete any stale rule of the same name first (idempotent), then add.
            RunNetsh($"advfirewall firewall delete rule name=\"{name}\"");
            var (code, output) = RunNetsh(
                $"advfirewall firewall add rule name=\"{name}\" dir=in action=allow " +
                $"protocol={protocol} localport={port} profile=private,domain");
            if (code != 0) log.AppendLine($"  {name}: {output.Trim()}");
            return code == 0;
        }

        private static (int code, string output) RunNetsh(string args)
        {
            try
            {
                var psi = new ProcessStartInfo("netsh", args)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                using var p = Process.Start(psi);
                string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                p.WaitForExit(10000);
                return (p.ExitCode, output);
            }
            catch (Exception ex)
            {
                return (-1, ex.Message);
            }
        }
    }
}
