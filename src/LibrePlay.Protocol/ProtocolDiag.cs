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

        public static void Log(string message)
        {
            var s = Sink;
            if (s != null) { try { s(message); } catch { } }
        }
    }
}
