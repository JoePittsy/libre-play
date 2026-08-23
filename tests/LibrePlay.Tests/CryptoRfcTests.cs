using System;
using AirPlay.Crypto;
using Xunit;

namespace LibrePlay.Tests
{
    /// <summary>
    /// Known-answer tests for the pairing primitives, validating that the BouncyCastle port of
    /// Ed25519 (RFC 8032) and X25519 (RFC 7748) produces the canonical results the original
    /// Chaos.NaCl / curve25519 packages did. If these pass, iOS pair-verify math is sound.
    /// </summary>
    public class CryptoRfcTests
    {
        // RFC 8032 Ed25519 test vector 2.
        [Fact]
        public void Ed25519_rfc8032_vector()
        {
            byte[] seed = Convert.FromHexString("4ccd089b28ff96da9db6c346ec114e0f5b8a319f35aba624da8cf6ed4fb8a6fb");
            byte[] expectedPub = Convert.FromHexString("3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c");
            byte[] message = { 0x72 };
            byte[] expectedSig = Convert.FromHexString(
                "92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da" +
                "085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00");

            Ed25519Crypto.KeyPairFromSeed(out var pub, out _, seed);
            Assert.Equal(expectedPub, pub);

            var sig = Ed25519Crypto.Sign(message, seed);
            Assert.Equal(expectedSig, sig);
            Assert.True(Ed25519Crypto.Verify(sig, message, pub));

            // A tampered message must not verify.
            Assert.False(Ed25519Crypto.Verify(sig, new byte[] { 0x73 }, pub));
        }

        // RFC 7748 section 6.1 X25519 Diffie-Hellman example.
        [Fact]
        public void X25519_rfc7748_shared_secret()
        {
            byte[] alicePriv = Convert.FromHexString("77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a");
            byte[] bobPub = Convert.FromHexString("de9edb7d7b7dc1b4d35b61c2ece435373f8343c85b78674dadfc7e146f882b4f");
            byte[] expected = Convert.FromHexString("4a5d9d5ba4ce2de1728e3bf480350f25e07e21c947d19e3376f09b3c1e161742");

            var shared = X25519Crypto.CalculateAgreement(alicePriv, bobPub);
            Assert.Equal(expected, shared);
        }

        [Fact]
        public void X25519_roundtrip_dh_agrees()
        {
            var a = X25519Crypto.GenerateKeyPair();
            var b = X25519Crypto.GenerateKeyPair();
            var s1 = X25519Crypto.CalculateAgreement(a.PrivateKey, b.PublicKey);
            var s2 = X25519Crypto.CalculateAgreement(b.PrivateKey, a.PublicKey);
            Assert.Equal(s1, s2);
        }
    }
}
