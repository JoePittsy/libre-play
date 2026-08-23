using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using AirPlay;

namespace LibrePlay.App.Diagnostics
{
    public sealed class AdapterChoice
    {
        public string Display { get; set; }
        public IPAddress Address { get; set; }   // null => advertise on all adapters
        public bool IsVirtual { get; set; }
        public override string ToString() => Display;
    }

    public sealed class DiagnosticsSnapshot
    {
        public List<NetworkProfileInfo> Profiles { get; set; } = new();
        public bool AnyPublicProfile { get; set; }
        public List<string> VirtualAdapterWarnings { get; set; } = new();
        public bool FirewallElevated { get; set; }
        public string FirewallStatus { get; set; }
    }

    /// <summary>
    /// Aggregates the environment checks the diagnostics panel needs. These are the real-world
    /// failure causes for AirPlay discovery, explained in plain English by the UI.
    /// </summary>
    public static class DiagnosticsService
    {
        public static List<AdapterChoice> GetAdapterChoices()
        {
            var list = new List<AdapterChoice>
            {
                new AdapterChoice { Display = "All adapters (default)", Address = null, IsVirtual = false }
            };
            foreach (var (name, addr, isVirtual) in AirPlayReceiver.GetAdapters())
            {
                list.Add(new AdapterChoice
                {
                    Display = $"{addr} — {name}{(isVirtual ? "  [virtual/VPN]" : "")}",
                    Address = addr,
                    IsVirtual = isVirtual,
                });
            }
            return list;
        }

        public static DiagnosticsSnapshot Inspect()
        {
            var snap = new DiagnosticsSnapshot();

            try
            {
                snap.Profiles = NetworkProfileHelper.GetProfiles();
                snap.AnyPublicProfile = snap.Profiles.Any(p => p.IsPublic);
            }
            catch { }

            try
            {
                foreach (var (name, addr, isVirtual) in AirPlayReceiver.GetAdapters())
                {
                    if (isVirtual)
                    {
                        snap.VirtualAdapterWarnings.Add(
                            $"{name} ({addr}) looks like a VPN/virtual adapter. If your iPhone can't " +
                            "see LibrePlay, this adapter may be hijacking the mDNS advertisement — " +
                            "select your real Wi-Fi adapter above, or disable the VPN.");
                    }
                }
            }
            catch { }

            snap.FirewallElevated = Firewall.FirewallHelper.IsElevated();
            snap.FirewallStatus = snap.FirewallElevated
                ? (Firewall.FirewallHelper.RulesExist() ? "Firewall rules present." : "Firewall rules not yet created.")
                : "Not elevated — cannot create firewall rules automatically.";

            return snap;
        }
    }
}
