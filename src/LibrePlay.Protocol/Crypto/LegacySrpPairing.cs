using System;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;

namespace AirPlay.Crypto
{
    /// <summary>
    /// Server side of AirPlay "legacy" PIN pairing (device verification): the SRP6a exchange used
    /// by /pair-setup-pin, plus the AES-GCM Ed25519-key exchange that follows. This is the classic
    /// AirPlay-1 password flow that iOS also drives for screen mirroring when the receiver
    /// advertises pw=true.
    ///
    /// Apple's variant of SRP6a, matched byte-for-byte against two device-verified
    /// implementations (UxPlay lib/srp.c server, pair_ap pair_fruit.c client):
    ///   group   = RFC 5054 2048-bit, g = 2
    ///   hash    = SHA-1
    ///   I       = the client's `user` value from step 1 (its device id), P = the displayed PIN
    ///   x       = SHA1(s | SHA1(I | ":" | P))
    ///   v       = g^x mod N
    ///   k       = SHA1(PAD(N) | PAD(g))                                   (padded — RFC 5054 style)
    ///   B       = (k*v + g^b) mod N
    ///   u       = SHA1(PAD(A) | PAD(B))                                   (padded)
    ///   S       = (A * v^u)^b mod N
    ///   K       = SHA1(S | {0,0,0,0}) | SHA1(S | {0,0,0,1})               (Apple 40B interleave,
    ///                                                                      S minimal-length)
    ///   M1      = SHA1((SHA1(N) XOR SHA1(g)) | SHA1(I) | s | A | B | K)   (N, g, A, B ALL
    ///                                                                      minimal-length — g is
    ///                                                                      the single byte 0x02)
    ///   M2      = SHA1(A | M1 | K)                                        (A minimal-length)
    /// then the Ed25519 keys are exchanged AES-GCM-encrypted under keys derived from K.
    /// The mix of padded (k, u) and minimal-length (K, M1, M2) serialisations is Apple's, not
    /// ours — an earlier draft padded everything uniformly and real iPhones rejected the proof.
    /// </summary>
    public sealed class LegacySrpPairing
    {
        // RFC 5054 Appendix A — 2048-bit group.
        private const string N_HEX =
            "AC6BDB41324A9A9BF166DE5E1389582FAF72B6651987EE07FC3192943DB56050" +
            "A37329CBB4A099ED8193E0757767A13DD52312AB4B03310DCD7F48A9DA04FD50" +
            "E8083969EDB767B0CF6095179A163AB3661A05FBD5FAAAE82918A9962F0B93B8" +
            "55F97993EC975EEAA80D740ADBF4FF747359D041D5C33EA71D281E446B14773B" +
            "CA97B43A23FB801676BD207A436C6481F1D2B9078717461A5B9D32E688F87748" +
            "544523B524B0D57D5EA77A2775D2ECFA032CFBDBF52FB3786160279004E57AE6" +
            "AF874E7303CE53299CCC041C7BC308D82A5698F3A8D0C38271AE35F8E9DBFBB6" +
            "94B5C803D89F7AE435DE236D525F54759B65E372FCD68EF20FA7111F9E4AFF73";

        private static readonly BigInteger N = ParseHex(N_HEX);
        private static readonly BigInteger g = 2;
        private static readonly int PadLen = N_HEX.Length / 2;   // 256 bytes

        public string Username { get; }
        public string Pin { get; }

        private readonly byte[] _salt;
        private readonly BigInteger _v;      // verifier
        private BigInteger _b;               // server private
        private BigInteger _B;               // server public
        private byte[] _K;                   // 40-byte shared hash

        public byte[] Salt => _salt;

        public LegacySrpPairing(string pin, string username = "Pair-Setup", byte[] salt = null)
        {
            Pin = pin;
            Username = username;
            _salt = salt ?? RandomNumberGenerator.GetBytes(16);
            byte[] x = ComputeX(_salt, username, pin);
            _v = BigInteger.ModPow(g, FromBytes(x), N);
        }

        /// <summary>Step 1 response: generate B from the verifier. Returns the 256-byte server
        /// public key to send as `pk`.</summary>
        public byte[] GenerateB(byte[] serverPrivate = null)
        {
            _b = serverPrivate != null ? FromBytes(serverPrivate)
                                       : FromBytes(RandomNumberGenerator.GetBytes(32));
            BigInteger k = FromBytes(Sha1(Pad(N), Pad(g)));
            _B = (k * _v + BigInteger.ModPow(g, _b, N)) % N;
            return Pad(_B);
        }

        /// <summary>Step 2: given the client's public key A, compute the shared secret and both
        /// proofs. Returns true and the server proof M2 iff the client proof M1 verifies.</summary>
        public bool VerifyClientProof(byte[] A_bytes, byte[] clientM1, out byte[] serverM2)
        {
            serverM2 = null;
            BigInteger A = FromBytes(A_bytes);
            if (A % N == 0) return false;   // reject A ≡ 0

            BigInteger u = FromBytes(Sha1(Pad(A), Pad(_B)));
            BigInteger S = BigInteger.ModPow(A * BigInteger.ModPow(_v, u, N) % N, _b, N);
            byte[] sMin = Min(S);
            _K = Concat(Sha1(sMin, new byte[] { 0, 0, 0, 0 }), Sha1(sMin, new byte[] { 0, 0, 0, 1 }));

            // M1/M2 use MINIMAL-length serialisations (csrp's bn2bin): H(g) is SHA1(0x02).
            byte[] hN = Sha1(Min(N));
            byte[] hg = Sha1(Min(g));
            byte[] hNg = new byte[hN.Length];
            for (int i = 0; i < hN.Length; i++) hNg[i] = (byte)(hN[i] ^ hg[i]);
            byte[] expectedM1 = Sha1(hNg, Sha1(Encoding.ASCII.GetBytes(Username)), _salt, Min(A), Min(_B), _K);

            if (!FixedEquals(expectedM1, clientM1)) return false;
            serverM2 = Sha1(Min(A), expectedM1, _K);
            return true;
        }

        /// <summary>The 40-byte shared hash K (available after a successful VerifyClientProof).</summary>
        public byte[] SharedK => _K;

        // ---- AES-GCM Ed25519-key exchange (step 3) ------------------------------------------

        /// <summary>Derive the 16-byte AES-GCM key and base IV from K, per Apple's labels.</summary>
        public void DeriveGcmKeys(out byte[] aesKey, out byte[] aesIv)
        {
            aesKey = Sha512Prefix("Pair-Setup-AES-Key", _K, 16);
            aesIv = Sha512Prefix("Pair-Setup-AES-IV", _K, 16);
        }

        // NB: BouncyCastle GCM, not System.Security.Cryptography.AesGcm — Apple's legacy pairing
        // uses a 16-byte GCM IV, which the BCL AesGcm rejects (it only allows the 12-byte NIST
        // nonce). GCM is defined for any IV length; BC implements the GHASH-based derivation.
        private const int TagBits = 128;

        /// <summary>Decrypt the client's AES-GCM-wrapped Ed25519 public key (`epk`+`authTag`).</summary>
        public static byte[] GcmDecrypt(byte[] key, byte[] iv, byte[] cipher, byte[] tag)
        {
            var gcm = new GcmBlockCipher(new AesEngine());
            gcm.Init(false, new AeadParameters(new KeyParameter(key), TagBits, iv));
            var input = Concat(cipher, tag);
            var outBuf = new byte[gcm.GetOutputSize(input.Length)];
            int n = gcm.ProcessBytes(input, 0, input.Length, outBuf, 0);
            n += gcm.DoFinal(outBuf, n);
            if (n == outBuf.Length) return outBuf;
            var trimmed = new byte[n];
            Array.Copy(outBuf, trimmed, n);
            return trimmed;
        }

        /// <summary>Encrypt the receiver's Ed25519 public key to return as `epk`+`authTag`.</summary>
        public static (byte[] cipher, byte[] tag) GcmEncrypt(byte[] key, byte[] iv, byte[] plain)
        {
            var gcm = new GcmBlockCipher(new AesEngine());
            gcm.Init(true, new AeadParameters(new KeyParameter(key), TagBits, iv));
            var outBuf = new byte[gcm.GetOutputSize(plain.Length)];
            int n = gcm.ProcessBytes(plain, 0, plain.Length, outBuf, 0);
            gcm.DoFinal(outBuf, n);
            // BC appends the 16-byte tag after the ciphertext.
            var cipher = new byte[plain.Length];
            var tag = new byte[16];
            Array.Copy(outBuf, 0, cipher, 0, plain.Length);
            Array.Copy(outBuf, plain.Length, tag, 0, 16);
            return (cipher, tag);
        }

        /// <summary>Increment ONLY the last byte of the IV, wrapping within that byte and never
        /// carrying (Apple's `iv[15]++`, per UxPlay/pair_ap — the client encrypts its epk with
        /// IV+1 and expects our reply under IV+2).</summary>
        public static byte[] IncrementIv(byte[] iv)
        {
            var next = (byte[])iv.Clone();
            next[next.Length - 1]++;
            return next;
        }

        // ---- helpers ------------------------------------------------------------------------

        /// <summary>x = SHA1(salt | SHA1(user | ":" | password)) — the SRP private key. Exposed so
        /// a test can pin it to the RFC 5054 Appendix B known-answer (this is the group-independent
        /// part of the math and the most format-sensitive, so it's the one worth a hard vector).</summary>
        public static byte[] ComputeX(byte[] salt, string user, string pin)
        {
            byte[] inner = Sha1(Encoding.ASCII.GetBytes(user + ":" + pin));
            return Sha1(salt, inner);
        }

        private static byte[] Sha1(params byte[][] parts)
        {
            using var sha = SHA1.Create();
            foreach (var p in parts) sha.TransformBlock(p, 0, p.Length, null, 0);
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return sha.Hash;
        }

        private static byte[] Sha512Prefix(string label, byte[] k, int take)
        {
            using var sha = SHA512.Create();
            var lbl = Encoding.ASCII.GetBytes(label);
            sha.TransformBlock(lbl, 0, lbl.Length, null, 0);
            sha.TransformBlock(k, 0, k.Length, null, 0);
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            var outp = new byte[take];
            Array.Copy(sha.Hash, outp, take);
            return outp;
        }

        private static BigInteger ParseHex(string hex)
        {
            var bytes = new byte[hex.Length / 2];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            return FromBytes(bytes);
        }

        // Big-endian, unsigned <-> BigInteger.
        private static BigInteger FromBytes(byte[] be) =>
            new BigInteger(be, isUnsigned: true, isBigEndian: true);

        /// <summary>Minimal-length big-endian serialisation (csrp bn2bin: no leading zeros).</summary>
        private static byte[] Min(BigInteger v) =>
            v.ToByteArray(isUnsigned: true, isBigEndian: true);

        private static byte[] Pad(BigInteger v)
        {
            byte[] raw = v.ToByteArray(isUnsigned: true, isBigEndian: true);
            if (raw.Length == PadLen) return raw;
            var padded = new byte[PadLen];
            Array.Copy(raw, 0, padded, PadLen - raw.Length, raw.Length);
            return padded;
        }

        private static byte[] Concat(byte[] a, byte[] b)
        {
            var r = new byte[a.Length + b.Length];
            Array.Copy(a, 0, r, 0, a.Length);
            Array.Copy(b, 0, r, a.Length, b.Length);
            return r;
        }

        private static bool FixedEquals(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }
    }
}
