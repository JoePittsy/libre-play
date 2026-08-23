using System;

namespace AirPlay
{
    /// <summary>
    /// Lightweight diagnostic sink so a host app can capture protocol-layer events (mirroring
    /// payload types/sizes, decrypt milestones) without the protocol library taking a logging
    /// dependency. Off unless a sink is attached.
    /// </summary>
    public static class ProtocolDiag
    {
        public static Action<string> Sink;

        /// <summary>
        /// Per-frame diagnostics (mirror packet types, emitted frames) are gated behind this and
        /// OFF by default. When mirroring runs at 60fps each of these calls builds a string, writes
        /// a log line to disk and does a Console.WriteLine — ~10k lines and a wave of short-lived
        /// allocations per session. That churn (on top of the LOH-sized video buffers) is what made
        /// the managed heap balloon to multiple GB during a live session. Milestone events still use
        /// <see cref="Log"/> unconditionally.
        /// </summary>
        public static bool Verbose;

        public static void Log(string message)
        {
            var s = Sink;
            if (s != null) { try { s(message); } catch { } }
        }

        /// <summary>High-frequency (per-frame) diagnostics; emitted only when <see cref="Verbose"/>.</summary>
        public static void LogVerbose(string message)
        {
            if (!Verbose) return;
            var s = Sink;
            if (s != null) { try { s(message); } catch { } }
        }
    }
}
