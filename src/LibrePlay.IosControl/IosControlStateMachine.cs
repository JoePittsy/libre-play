using System;

namespace LibrePlay.IosControl
{
    public enum IosControlState
    {
        /// <summary>Feature off (never set up, or user disabled it). Viewer is view-only.</summary>
        Disabled,
        /// <summary>Looking for the phone (go-ios list / matching the AirPlay client IP).</summary>
        Discovering,
        /// <summary>Device found but not usable yet: unpaired, WDA missing, signature
        /// expired, or Developer Mode off. The wizard resolves this.</summary>
        NeedsSetup,
        /// <summary>Starting the tunnel and runwda child processes.</summary>
        Launching,
        /// <summary>runwda is up; polling http://phone:8100/status until it answers.</summary>
        WaitingForWda,
        /// <summary>WDA healthy, session open — input flows.</summary>
        Connected,
        /// <summary>Health check failed; auto-relaunch with backoff is in progress.
        /// Viewer stays usable (view-only) throughout.</summary>
        Degraded,
        /// <summary>Relaunch attempts exhausted — needs the user (often: plug in USB).</summary>
        Failed,
    }

    public enum IosControlTrigger
    {
        Enable,            // user turned the feature on / app start with setup done
        Disable,           // user turned it off
        DeviceReady,       // discovered + paired + WDA installed + dev mode on
        DeviceNeedsSetup,  // discovered but something above is missing
        DeviceLost,        // phone vanished from discovery / AirPlay dropped
        LaunchStarted,     // tunnel + runwda spawning
        WdaListening,      // runwda printed its server-ready line (or process is up)
        WdaHealthy,        // /status answered
        HealthCheckFailed, // /status failed or runwda died
        RelaunchExhausted, // backoff gave up
        SetupCompleted,    // wizard finished sign+install+devmode
    }

    /// <summary>
    /// Pure transition table for the control session:
    /// Discovering → NeedsSetup → Launching → WaitingForWda → Connected → (Degraded ⇄ relaunch).
    /// No side effects — <see cref="IosControlSession"/> owns processes and HTTP; this class
    /// only answers "given where we are and what happened, where are we now", which makes
    /// the lifecycle unit-testable without a phone.
    /// </summary>
    public static class IosControlStateMachine
    {
        /// <summary>Returns the next state, or the same state when the trigger is
        /// irrelevant (stale health results, duplicate events — never throw mid-session).</summary>
        public static IosControlState Next(IosControlState s, IosControlTrigger t)
        {
            // Global triggers first: these win regardless of state.
            if (t == IosControlTrigger.Disable) return IosControlState.Disabled;
            if (t == IosControlTrigger.DeviceLost)
                return s == IosControlState.Disabled ? s : IosControlState.Discovering;

            switch (s)
            {
                case IosControlState.Disabled:
                    return t == IosControlTrigger.Enable ? IosControlState.Discovering : s;

                case IosControlState.Discovering:
                    return t switch
                    {
                        IosControlTrigger.DeviceReady => IosControlState.Launching,
                        IosControlTrigger.DeviceNeedsSetup => IosControlState.NeedsSetup,
                        _ => s,
                    };

                case IosControlState.NeedsSetup:
                    return t switch
                    {
                        IosControlTrigger.SetupCompleted => IosControlState.Discovering,
                        IosControlTrigger.DeviceReady => IosControlState.Launching,
                        _ => s,
                    };

                case IosControlState.Launching:
                    return t switch
                    {
                        IosControlTrigger.WdaListening => IosControlState.WaitingForWda,
                        IosControlTrigger.HealthCheckFailed => IosControlState.Degraded,
                        IosControlTrigger.DeviceNeedsSetup => IosControlState.NeedsSetup,
                        _ => s,
                    };

                case IosControlState.WaitingForWda:
                    return t switch
                    {
                        IosControlTrigger.WdaHealthy => IosControlState.Connected,
                        IosControlTrigger.HealthCheckFailed => IosControlState.Degraded,
                        _ => s,
                    };

                case IosControlState.Connected:
                    return t == IosControlTrigger.HealthCheckFailed ? IosControlState.Degraded : s;

                case IosControlState.Degraded:
                    return t switch
                    {
                        IosControlTrigger.LaunchStarted => IosControlState.Launching,
                        IosControlTrigger.WdaHealthy => IosControlState.Connected,   // it came back by itself
                        IosControlTrigger.RelaunchExhausted => IosControlState.Failed,
                        _ => s,
                    };

                case IosControlState.Failed:
                    return t switch
                    {
                        IosControlTrigger.Enable => IosControlState.Discovering,     // user hit "retry"
                        IosControlTrigger.SetupCompleted => IosControlState.Discovering,
                        _ => s,
                    };

                default:
                    return s;
            }
        }

        /// <summary>Input is only dispatched here; everywhere else the viewer is view-only.</summary>
        public static bool CanSendInput(IosControlState s) => s == IosControlState.Connected;
    }

    /// <summary>Exponential backoff for the auto-relaunch loop: 2 s doubling to a 60 s cap,
    /// giving up after <see cref="MaxAttempts"/>. Reset on every healthy connection so a
    /// week-long session with occasional WDA crashes never runs out of retries.</summary>
    public sealed class RelaunchBackoff
    {
        public const int MaxAttempts = 8;
        private int _attempt;

        public int Attempt => _attempt;
        public bool Exhausted => _attempt >= MaxAttempts;

        public TimeSpan NextDelay()
        {
            int a = Math.Min(_attempt, 5);           // 2,4,8,16,32,60,60,…
            _attempt++;
            double seconds = Math.Min(60, 2 * Math.Pow(2, a));
            return TimeSpan.FromSeconds(seconds);
        }

        public void Reset() => _attempt = 0;
    }
}
