using System;
using AirPlay.Utils;
using Xunit;

namespace LibrePlay.Tests
{
    /// <summary>
    /// Locks in the audio buffering strategy contract (see AudioPlayer/AudioStrategy):
    ///  - LiveEdge (mirroring): at most LiveEdgeLimit samples queued, OLDEST dropped — this is
    ///    what fixed the ~1s audio-behind-video lag.
    ///  - Buffered (/play URL): NOTHING trimmed; when physically full the newest wait — trimming
    ///    the reader's bursts was what made URL audio stutter and gap.
    /// </summary>
    public class PcmRingTests
    {
        private static byte[] Pcm16(params short[] samples)
        {
            var b = new byte[samples.Length * 2];
            for (int i = 0; i < samples.Length; i++)
            {
                b[i * 2] = (byte)(samples[i] & 0xFF);
                b[i * 2 + 1] = (byte)((samples[i] >> 8) & 0xFF);
            }
            return b;
        }

        private static short[] Sequence(int start, int count)
        {
            var s = new short[count];
            for (int i = 0; i < count; i++) s[i] = (short)(start + i);
            return s;
        }

        private static float F(short s) => s / 32768f;

        [Fact]
        public void RoundTrips_Pcm16_To_Float()
        {
            var ring = new PcmRing(16);
            ring.WritePcm16(Pcm16(100, -200, 32767, -32768), 8);
            var dst = new float[4];
            int n = ring.Read(dst);
            Assert.Equal(4, n);
            Assert.Equal(F(100), dst[0], 5);
            Assert.Equal(F(-200), dst[1], 5);
            Assert.Equal(F(32767), dst[2], 5);
            Assert.Equal(F(-32768), dst[3], 5);
        }

        [Fact]
        public void LiveEdge_TrimsToLimit_KeepingFreshest()
        {
            var ring = new PcmRing(100) { LiveEdgeLimit = 4 };
            var pcm = Pcm16(Sequence(1, 10));           // samples 1..10
            ring.WritePcm16(pcm, pcm.Length);
            Assert.Equal(4, ring.Count);                 // trimmed to the limit...
            var dst = new float[4];
            ring.Read(dst);
            Assert.Equal(F(7), dst[0], 5);               // ...keeping the FRESHEST (7,8,9,10)
            Assert.Equal(F(10), dst[3], 5);
        }

        [Fact]
        public void LiveEdge_StandingDepth_NeverExceedsLimit()
        {
            // The 1s-lag bug: the old ring only shed when physically full, so it settled deep.
            var ring = new PcmRing(1000) { LiveEdgeLimit = 50 };
            for (int burst = 0; burst < 20; burst++)
            {
                var pcm = Pcm16(Sequence(burst * 30, 30));
                ring.WritePcm16(pcm, pcm.Length);
                Assert.True(ring.Count <= 50, $"standing depth {ring.Count} exceeded live-edge limit");
            }
        }

        [Fact]
        public void Buffered_NeverTrims_PreservesEverything()
        {
            var ring = new PcmRing(100) { LiveEdgeLimit = 0 };   // Buffered
            var pcm = Pcm16(Sequence(1, 60));
            ring.WritePcm16(pcm, pcm.Length);
            Assert.Equal(60, ring.Count);                        // no trim, full depth kept
            var dst = new float[60];
            ring.Read(dst);
            Assert.Equal(F(1), dst[0], 5);                       // oldest first — continuity
            Assert.Equal(F(60), dst[59], 5);
        }

        [Fact]
        public void Buffered_WhenPhysicallyFull_NewestWaits_QueuedAudioIsNeverLost()
        {
            var ring = new PcmRing(8) { LiveEdgeLimit = 0 };
            var pcm = Pcm16(Sequence(1, 12));                    // 12 samples into capacity 8
            ring.WritePcm16(pcm, pcm.Length);
            Assert.Equal(8, ring.Count);
            var dst = new float[8];
            ring.Read(dst);
            Assert.Equal(F(1), dst[0], 5);                       // the OLDEST survived (9..12 waited)
            Assert.Equal(F(8), dst[7], 5);
        }

        [Fact]
        public void LiveEdge_WhenPhysicallyFull_OldestIsOverwritten()
        {
            var ring = new PcmRing(8) { LiveEdgeLimit = 8 };
            var pcm = Pcm16(Sequence(1, 12));
            ring.WritePcm16(pcm, pcm.Length);
            Assert.Equal(8, ring.Count);
            var dst = new float[8];
            ring.Read(dst);
            Assert.Equal(F(5), dst[0], 5);                       // the FRESHEST survived (5..12)
            Assert.Equal(F(12), dst[7], 5);
        }

        [Fact]
        public void Read_Underrun_FillsSilence()
        {
            var ring = new PcmRing(16);
            ring.WritePcm16(Pcm16(500), 2);
            var dst = new float[4];
            int n = ring.Read(dst);
            Assert.Equal(1, n);
            Assert.Equal(F(500), dst[0], 5);
            Assert.Equal(0f, dst[1]);                            // shortfall zeroed
            Assert.Equal(0f, dst[3]);
        }

        [Fact]
        public void Reset_Empties()
        {
            var ring = new PcmRing(16);
            ring.WritePcm16(Pcm16(1, 2, 3), 6);
            ring.Reset();
            Assert.Equal(0, ring.Count);
        }
    }
}
