using System;
using AirPlay;
using AirPlay.SelfTest;
using Xunit;

namespace LibrePlay.Tests
{
    /// <summary>
    /// Known-answer tests for the FairPlay AES-key decryption (OmgHax), the single most
    /// security-critical and hardest-to-verify path in the receiver. The 20 vectors are
    /// generated verbatim from openairplay/airplay2-receiver's fp_decrypt.py
    /// (see FairPlayVectors.g.cs). If the ported OmgHax / OmgHaxHex tables were transcribed
    /// incorrectly, these fail.
    /// </summary>
    public class FairPlayKatTests
    {
        [Fact]
        public void All_twenty_vectors_are_present()
        {
            Assert.Equal(20, FairPlayVectors.All.Length);
        }

        [Fact]
        public void DecryptAesKey_matches_reference_vectors()
        {
            var omgHax = new OmgHax();
            for (int i = 0; i < FairPlayVectors.All.Length; i++)
            {
                var (keyMsgHex, eKeyB64, expectedHex) = FairPlayVectors.All[i];

                byte[] keyMsg = Convert.FromHexString(keyMsgHex);
                byte[] eKey = Convert.FromBase64String(eKeyB64);
                byte[] expected = Convert.FromHexString(expectedHex);

                Assert.Equal(164, keyMsg.Length);
                Assert.Equal(72, eKey.Length);
                Assert.Equal(16, expected.Length);

                var keyOut = new byte[16];
                omgHax.DecryptAesKey(keyMsg, eKey, keyOut);

                Assert.True(
                    expected.AsSpan().SequenceEqual(keyOut),
                    $"Vector {i}: expected {expectedHex}, got {Convert.ToHexString(keyOut).ToLowerInvariant()}");
            }
        }
    }
}
