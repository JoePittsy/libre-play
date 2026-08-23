using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;

namespace LibrePlay.App.Diagnostics
{
    public sealed class NetworkProfileInfo
    {
        public string Name { get; set; }
        public string InterfaceAlias { get; set; }
        public string Category { get; set; } // Public / Private / DomainAuthenticated
        public bool IsPublic => string.Equals(Category, "Public", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Reads and (with elevation) changes the Windows network-connection profile category.
    /// A "Public" profile blocks inbound mDNS and kills AirPlay discovery; this is the single
    /// most common real-world failure, so the diagnostics panel surfaces and can fix it.
    ///
    /// Uses the built-in NetConnectionProfile PowerShell cmdlets to avoid COM interop.
    /// </summary>
    public static class NetworkProfileHelper
    {
        public static List<NetworkProfileInfo> GetProfiles()
        {
            var list = new List<NetworkProfileInfo>();
            var (code, output) = RunPowerShell(
                "Get-NetConnectionProfile | ForEach-Object { \"$($_.Name)`t$($_.InterfaceAlias)`t$($_.NetworkCategory)\" }");
            if (code != 0) return list;

            foreach (var line in output.Split('\n'))
            {
                var t = line.Trim();
                if (t.Length == 0) continue;
                var parts = t.Split('\t');
                if (parts.Length >= 3)
                {
                    list.Add(new NetworkProfileInfo
                    {
                        Name = parts[0].Trim(),
                        InterfaceAlias = parts[1].Trim(),
                        Category = parts[2].Trim(),
                    });
                }
            }
            return list;
        }

        /// <summary>Set the given interface's profile to Private. Requires elevation.</summary>
        public static (bool ok, string message) SetPrivate(string interfaceAlias)
        {
            if (!Firewall.FirewallHelper.IsElevated())
            {
                return (false, "Changing the network profile to Private requires Administrator rights. " +
                               "Re-launch LibrePlay as Administrator, or set it manually in " +
                               "Windows Settings ▸ Network & Internet.");
            }
            var (code, output) = RunPowerShell(
                $"Set-NetConnectionProfile -InterfaceAlias '{interfaceAlias.Replace("'", "''")}' -NetworkCategory Private");
            return code == 0
                ? (true, $"Network profile for '{interfaceAlias}' set to Private.")
                : (false, "Failed to change network profile: " + output.Trim());
        }

        private static (int code, string output) RunPowerShell(string script)
        {
            try
            {
                var psi = new ProcessStartInfo("powershell.exe",
                    $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"{script.Replace("\"", "\\\"")}\"")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                using var p = Process.Start(psi);
                string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                p.WaitForExit(15000);
                return (p.ExitCode, output);
            }
            catch (Exception ex)
            {
                return (-1, ex.Message);
            }
        }
    }
}
