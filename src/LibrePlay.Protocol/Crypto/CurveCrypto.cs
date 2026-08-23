using System;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace AirPlay.Crypto
{
    /// <summary>
    /// Ed25519 signing/verification for AirPlay pair-setup / pair-verify.
    ///
    /// Replaces the abandoned Chaos.NaCl.Core NuGet package with BouncyCastle.Cryptography
    /// (pre-approved). Both implement RFC 8032 Ed25519 deterministically, so signatures and
    /// derived public keys are byte-for-byte identical for the same seed. See DECISIONS.md.
    ///
    /// Note: Chaos.NaCl exposed a 64-byte "expanded private key" (seed || publicKey). BouncyCastle
    /// derives everything from the 32-byte seed, so throughout this project we carry the 32-byte
    /// seed and derive the rest on demand.
    /// </summary>
    public static class Ed25519Crypto
    {
        public const int SeedSize = 32;
        public const int PublicKeySize = 32;
        public const int SignatureSize = 64;

        public static void KeyPairFromSeed(out byte[] publicKey, out byte[] seedOut, byte[] seed)
        {
            if (seed == null || seed.Length != SeedSize)
            {
                throw new ArgumentException($"Ed25519 seed must be {SeedSize} bytes", nameof(seed));
            }

            var priv = new Ed25519PrivateKeyParameters(seed, 0);
            publicKey = priv.GeneratePublicKey().GetEncoded();
            seedOut = (byte[])seed.Clone();
        }

        public static byte[] Sign(byte[] message, byte[] seed)
        {
            var priv = new Ed25519PrivateKeyParameters(seed, 0);
            var signer = new Ed25519Signer();
            signer.Init(true, priv);
            signer.BlockUpdate(message, 0, message.Length);
            return signer.GenerateSignature();
        }

        public static bool Verify(byte[] signature, byte[] message, byte[] publicKey)
        {
            var pub = new Ed25519PublicKeyParameters(publicKey, 0);
            var verifier = new Ed25519Signer();
            verifier.Init(false, pub);
            verifier.BlockUpdate(message, 0, message.Length);
            return verifier.VerifySignature(signature);
        }
    }

    /// <summary>
    /// X25519 (Curve25519) ECDH key agreement for AirPlay pair-verify.
    ///
    /// Replaces the abandoned Curve25519 / curve25519-pcl NuGet packages
    /// (org.whispersystems.curve25519) with BouncyCastle.Cryptography. Both are RFC 7748
    /// X25519 with standard scalar clamping, so the shared secret is identical. See DECISIONS.md.
    /// </summary>
    public sealed class X25519KeyPair
    {
        public byte[] PublicKey { get; }
        public byte[] PrivateKey { get; }

        internal X25519KeyPair(byte[] publicKey, byte[] privateKey)
        {
            PublicKey = publicKey;
            PrivateKey = privateKey;
        }
    }

    public static class X25519Crypto
    {
        private static readonly SecureRandom Random = new SecureRandom();

        public static X25519KeyPair GenerateKeyPair()
        {
            var priv = new X25519PrivateKeyParameters(Random);
            var pub = priv.GeneratePublicKey();
            return new X25519KeyPair(pub.GetEncoded(), priv.GetEncoded());
        }

        public static byte[] CalculateAgreement(byte[] privateKey, byte[] theirPublicKey)
        {
            var priv = new X25519PrivateKeyParameters(privateKey, 0);
            var pub = new X25519PublicKeyParameters(theirPublicKey, 0);
            var agreement = new X25519Agreement();
            agreement.Init(priv);
            var secret = new byte[agreement.AgreementSize];
            agreement.CalculateAgreement(pub, secret, 0);
            return secret;
        }
    }
}
