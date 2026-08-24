using System;
using AirPlay;
using AirPlay.Listeners;
using AirPlay.Models;
using Xunit;

namespace LibrePlay.Tests
{
    /// <summary>
    /// Regression test for the 12GB RAM leak (heap dump: a single List&lt;PcmData&gt; backing
    /// PcmData[] reached ~12.9GB). Root cause: on a lost/late audio packet, RaopBufferDequeue
    /// returned a NON-null buffer without advancing FirstSeqNum, so the caller's
    /// `while (Dequeue() != null)` loop span forever, appending a PcmData every iteration.
    ///
    /// These tests drive the real RaopBufferDequeue against a hand-built buffer and assert the
    /// caller loop TERMINATES (bounded output) both when the head packet is missing and in the
    /// normal all-present case.
    /// </summary>
    public class AudioDequeueLeakTests
    {
        private sealed class NullReceiver : IRtspReceiver
        {
            public void OnSetVolume(decimal volume) { }
            public void OnData(H264Data data) { }
            public void OnPCMData(PcmData data) { }
            public void OnStartVideo(string contentLocation, double startPosition) { }
            public void OnStopVideo() { }
            public void OnSetPlaybackRate(double rate) { }
            public void OnScrub(double positionSeconds) { }
            public PlaybackInfo GetPlaybackInfo() => default;
        }

        // Build a listener on ephemeral UDP ports (0 = OS-assigned; fixed ports land in Windows
        // reserved ranges on some machines and fail to bind, killing the test environmentally).
        private static AudioListener NewListener(ushort cport, ushort dport) =>
            new AudioListener(new NullReceiver(), "test-session", cport, dport, aacLibPath: null);

        private static RaopBuffer BufferWith(int first, int last, Func<int, bool> available)
        {
            var rb = new RaopBuffer { IsEmpty = false, FirstSeqNum = (ushort)first, LastSeqNum = (ushort)last };
            for (int i = 0; i < AudioListener.RAOP_BUFFER_LENGTH; i++)
                rb.Entries[i] = new RaopBufferEntry { AudioBufferSize = 960, AudioBuffer = new byte[960] };
            for (int seq = first; seq <= last; seq++)
            {
                int idx = seq % AudioListener.RAOP_BUFFER_LENGTH;
                var e = rb.Entries[idx];
                e.SeqNum = (ushort)seq;
                e.Available = available(seq);
                e.AudioBufferLen = e.Available ? 960 : 0;
                rb.Entries[idx] = e;
            }
            return rb;
        }

        // Runs the exact caller loop shape, but with a hard trip-count so a regression FAILS the
        // test instead of hanging it / OOMing the runner.
        private static int DrainCount(AudioListener listener, RaopBuffer rb)
        {
            const int TripWire = 5_000_000; // pre-fix this loop never terminated
            int len = 0; uint ts = 0, count = 0;
            while (count < TripWire &&
                   listener.RaopBufferDequeue(rb, ref len, ref ts, noResend: false) != null)
            {
                count++;
            }
            Assert.True(count < TripWire, $"dequeue loop did not terminate (leak regression): {count} iterations");
            return (int)count;
        }

        [Fact]
        public void MissingHeadPacket_DoesNotSpinForever()
        {
            var listener = NewListener(0, 0);
            try
            {
                // seq 0 missing, 1..5 present. buflen = 6 < RAOP_BUFFER_LENGTH.
                var rb = BufferWith(0, 5, seq => seq != 0);
                int drained = DrainCount(listener, rb);
                // Head is missing → nothing may be dequeued yet (wait for resend). Must be bounded.
                Assert.True(drained <= AudioListener.RAOP_BUFFER_LENGTH, $"unexpected drain {drained}");
            }
            finally { listener.StopAsync().Wait(); }
        }

        [Fact]
        public void AllPresent_DrainsThenStops()
        {
            var listener = NewListener(0, 0);
            try
            {
                var rb = BufferWith(0, 5, _ => true);
                int drained = DrainCount(listener, rb);
                Assert.True(drained >= 1 && drained <= AudioListener.RAOP_BUFFER_LENGTH,
                    $"expected a small bounded drain, got {drained}");
            }
            finally { listener.StopAsync().Wait(); }
        }

        [Fact]
        public void MissingHeadBeyondResendWindow_SkipsGapAndDeliversRest()
        {
            var listener = NewListener(0, 0);
            try
            {
                // Head (seq 0) missing but a large backlog (1..200) has piled up behind it — well
                // beyond the resend window. Audio must not stall: skip the gap and deliver the rest,
                // so playback keeps flowing through packet loss (the TikTok "video, no audio" case).
                var rb = BufferWith(0, 200, seq => seq != 0);
                int drained = DrainCount(listener, rb);
                Assert.True(drained >= 190, $"expected the backlog to drain past the gap, got {drained}");
            }
            finally { listener.StopAsync().Wait(); }
        }
    }
}
