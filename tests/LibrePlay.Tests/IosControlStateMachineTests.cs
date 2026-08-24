using System;
using LibrePlay.IosControl;
using Xunit;

namespace LibrePlay.Tests
{
    using S = IosControlState;
    using T = IosControlTrigger;

    /// <summary>
    /// The control-session lifecycle contract: the happy path reaches Connected, WDA
    /// crashes degrade (never kill) the session, relaunch loops with backoff, and NOTHING
    /// in this state machine can take the AirPlay viewer down — input is simply gated off
    /// outside Connected.
    /// </summary>
    public class IosControlStateMachineTests
    {
        private static S Run(S start, params T[] triggers)
        {
            var s = start;
            foreach (var t in triggers) s = IosControlStateMachine.Next(s, t);
            return s;
        }

        [Fact]
        public void Happy_Path_Reaches_Connected()
        {
            Assert.Equal(S.Connected, Run(S.Disabled,
                T.Enable, T.DeviceReady, T.WdaListening, T.WdaHealthy));
        }

        [Fact]
        public void Fresh_Device_Routes_Through_Setup()
        {
            Assert.Equal(S.NeedsSetup, Run(S.Disabled, T.Enable, T.DeviceNeedsSetup));
            // Wizard finishes → rediscover → launch.
            Assert.Equal(S.Launching, Run(S.NeedsSetup, T.SetupCompleted, T.DeviceReady));
        }

        [Fact]
        public void Wda_Crash_Degrades_Then_Relaunch_Recovers()
        {
            var s = Run(S.Disabled, T.Enable, T.DeviceReady, T.WdaListening, T.WdaHealthy);
            s = IosControlStateMachine.Next(s, T.HealthCheckFailed);
            Assert.Equal(S.Degraded, s);
            // Auto-relaunch: spawn runwda again, wait, reconnect.
            Assert.Equal(S.Connected, Run(s, T.LaunchStarted, T.WdaListening, T.WdaHealthy));
        }

        [Fact]
        public void Degraded_Can_Selfheal_Without_Relaunch()
        {
            // A transient network blip: /status starts answering again on its own.
            Assert.Equal(S.Connected, IosControlStateMachine.Next(S.Degraded, T.WdaHealthy));
        }

        [Fact]
        public void Exhausted_Backoff_Fails_And_User_Can_Retry()
        {
            Assert.Equal(S.Failed, IosControlStateMachine.Next(S.Degraded, T.RelaunchExhausted));
            Assert.Equal(S.Discovering, IosControlStateMachine.Next(S.Failed, T.Enable));
        }

        [Fact]
        public void Disable_Wins_From_Every_State()
        {
            foreach (S s in Enum.GetValues<S>())
                Assert.Equal(S.Disabled, IosControlStateMachine.Next(s, T.Disable));
        }

        [Fact]
        public void Device_Lost_Returns_To_Discovering_Except_When_Disabled()
        {
            foreach (S s in Enum.GetValues<S>())
            {
                var next = IosControlStateMachine.Next(s, T.DeviceLost);
                Assert.Equal(s == S.Disabled ? S.Disabled : S.Discovering, next);
            }
        }

        [Fact]
        public void Stale_Triggers_Are_Ignored_Not_Fatal()
        {
            // A late health-check success arriving after the user disabled the feature.
            Assert.Equal(S.Disabled, IosControlStateMachine.Next(S.Disabled, T.WdaHealthy));
            // A duplicate ready event while already connected.
            Assert.Equal(S.Connected, IosControlStateMachine.Next(S.Connected, T.WdaHealthy));
        }

        [Fact]
        public void Input_Only_Flows_When_Connected()
        {
            foreach (S s in Enum.GetValues<S>())
                Assert.Equal(s == S.Connected, IosControlStateMachine.CanSendInput(s));
        }

        // ---- backoff ------------------------------------------------------------------

        [Fact]
        public void Backoff_Doubles_And_Caps_At_60s()
        {
            var b = new RelaunchBackoff();
            Assert.Equal(TimeSpan.FromSeconds(2), b.NextDelay());
            Assert.Equal(TimeSpan.FromSeconds(4), b.NextDelay());
            Assert.Equal(TimeSpan.FromSeconds(8), b.NextDelay());
            Assert.Equal(TimeSpan.FromSeconds(16), b.NextDelay());
            Assert.Equal(TimeSpan.FromSeconds(32), b.NextDelay());
            Assert.Equal(TimeSpan.FromSeconds(60), b.NextDelay());
            Assert.Equal(TimeSpan.FromSeconds(60), b.NextDelay());
        }

        [Fact]
        public void Backoff_Exhausts_Then_Reset_Restores_Retries()
        {
            var b = new RelaunchBackoff();
            for (int i = 0; i < RelaunchBackoff.MaxAttempts; i++)
            {
                Assert.False(b.Exhausted);
                b.NextDelay();
            }
            Assert.True(b.Exhausted);
            // Every healthy connection resets the budget — long sessions with occasional
            // WDA crashes must never run out of retries.
            b.Reset();
            Assert.False(b.Exhausted);
            Assert.Equal(TimeSpan.FromSeconds(2), b.NextDelay());
        }
    }
}
