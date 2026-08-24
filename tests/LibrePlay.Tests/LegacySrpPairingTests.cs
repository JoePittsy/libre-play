using System;
using System.Numerics;
using System.Security.Cryptography;
using AirPlay.Crypto;
using Xunit;

namespace LibrePlay.Tests
{
    /// <summary>
    /// Verifies the legacy PIN-pairing SRP two ways:
    ///  1. A hard known-answer for x against RFC 5054 Appendix B (the group-independent,
    ///     format-sensitive part — catches salt/identity/hash byte-order bugs).
    ///  2. A full synthetic-client round-trip against the server, proving the whole
    ///     B/A/S/K/M1/M2 + AES-GCM Ed25519 exchange is internally consistent.
    /// (Apple-wire acceptance is device-only; see UNKNOWNS.)
    /// </summary>
    public class LegacySrpPairingTests
    {
        // RFC 5054 Appendix B test data.
        private static readonly byte[] RfcSalt = FromHex("BEB25379D1A8581EB5A727673A2441EE");
        private const string RfcUser = "alice";
        private const string RfcPass = "password123";
        private static readonly byte[] RfcExpectedX = FromHex("94B7555AABE9127CC58CCF4993DB6CF84D16C124");

        [Fact]
        public void ComputeX_MatchesRfc5054Vector()
        {
            byte[] x = LegacySrpPairing.ComputeX(RfcSalt, RfcUser, RfcPass);
            Assert.Equal(RfcExpectedX, x);
        }

        [Fact]
        public void FullPinExchange_RoundTrips()
        {
            const string pin = "3987";
            const string user = "366B4165DD64AD3A";   // iOS sends its device id as the SRP identity
            var salt = RandomNumberGenerator.GetBytes(16);

            // Server side (device under test).
            var server = new LegacySrpPairing(pin, user, salt);
            byte[] B = server.GenerateB();

            // Synthetic client using the same Apple formulas (independent instance of the math).
            var client = new SyntheticSrpClient(pin, user, salt);
            byte[] A = client.GenerateA();
            byte[] m1 = client.ComputeClientProof(A, B);

            Assert.True(server.VerifyClientProof(A, m1, out byte[] m2), "server rejected a valid client proof");
            Assert.True(client.VerifyServerProof(A, m1, m2), "client rejected the server proof");

            // Both sides derived the same K → same GCM keys → epk round-trips.
            server.DeriveGcmKeys(out byte[] key, out byte[] iv);
            var clientKey = client.DeriveGcmKey(out byte[] clientIv);
            Assert.Equal(key, clientKey);
            Assert.Equal(iv, clientIv);

            // iOS encrypts its epk under IV+1; the receiver replies under IV+2 (as the listener does).
            var iv1 = LegacySrpPairing.IncrementIv(iv);
            var iv2 = LegacySrpPairing.IncrementIv(iv1);
            var edPub = RandomNumberGenerator.GetBytes(32);
            var (cipher, tag) = LegacySrpPairing.GcmEncrypt(clientKey, LegacySrpPairing.IncrementIv(clientIv), edPub);
            byte[] round = LegacySrpPairing.GcmDecrypt(key, iv1, cipher, tag);
            Assert.Equal(edPub, round);
            var (replyCipher, replyTag) = LegacySrpPairing.GcmEncrypt(key, iv2, edPub);
            byte[] replyRound = LegacySrpPairing.GcmDecrypt(clientKey,
                LegacySrpPairing.IncrementIv(LegacySrpPairing.IncrementIv(clientIv)), replyCipher, replyTag);
            Assert.Equal(edPub, replyRound);
        }

        [Fact]
        public void WrongPin_IsRejected()
        {
            var salt = RandomNumberGenerator.GetBytes(16);
            var server = new LegacySrpPairing("1234", "366B4165DD64AD3A", salt);
            byte[] B = server.GenerateB();
            var attacker = new SyntheticSrpClient("9999", "366B4165DD64AD3A", salt);  // wrong PIN
            byte[] A = attacker.GenerateA();
            byte[] m1 = attacker.ComputeClientProof(A, B);
            Assert.False(server.VerifyClientProof(A, m1, out _), "server accepted a wrong PIN");
        }

        // --- a minimal, independent SRP client mirroring Apple's formulas ---
        private sealed class SyntheticSrpClient
        {
            private static readonly BigInteger N = Np();
            private static readonly BigInteger g = 2;
            private const int PadLen = 256;
            private readonly byte[] _salt; private readonly string _user, _pin;
            private BigInteger _a, _A, _B; private byte[] _K;

            public SyntheticSrpClient(string pin, string user, byte[] salt) { _pin = pin; _user = user; _salt = salt; }

            public byte[] GenerateA()
            {
                _a = FromBytes(RandomNumberGenerator.GetBytes(32));
                _A = BigInteger.ModPow(g, _a, N);
                return Pad(_A);
            }

            public byte[] ComputeClientProof(byte[] A, byte[] B)
            {
                _B = FromBytes(B);
                var x = FromBytes(LegacySrpPairing.ComputeX(_salt, _user, _pin));
                BigInteger k = FromBytes(H(Pad(N), Pad(g)));
                BigInteger u = FromBytes(H(Pad(_A), Pad(_B)));
                // S = (B - k*g^x)^(a + u*x) mod N
                BigInteger bx = BigInteger.ModPow(g, x, N);
                BigInteger baseVal = (((_B - k * bx) % N) + N) % N;
                BigInteger S = BigInteger.ModPow(baseVal, _a + u * x, N);
                // Apple: K from MINIMAL-length S; M1/M2 use minimal N/g/A/B (H(g) = SHA1(0x02)).
                byte[] sMin = Min(S);
                _K = Concat(H(sMin, new byte[] {0,0,0,0}), H(sMin, new byte[] {0,0,0,1}));
                byte[] hN = H(Min(N)), hg = H(Min(g)); var hNg = new byte[hN.Length];
                for (int i = 0; i < hN.Length; i++) hNg[i] = (byte)(hN[i] ^ hg[i]);
                return H(hNg, H(System.Text.Encoding.ASCII.GetBytes(_user)), _salt, Min(_A), Min(_B), _K);
            }

            public bool VerifyServerProof(byte[] A, byte[] m1, byte[] m2) =>
                Cmp(H(Min(_A), m1, _K), m2);

            public byte[] DeriveGcmKey(out byte[] iv)
            {
                iv = Sha512Prefix("Pair-Setup-AES-IV", _K, 16);
                return Sha512Prefix("Pair-Setup-AES-Key", _K, 16);
            }

            private static BigInteger Np()
            {
                string h = "AC6BDB41324A9A9BF166DE5E1389582FAF72B6651987EE07FC3192943DB56050A37329CBB4A099ED8193E0757767A13DD52312AB4B03310DCD7F48A9DA04FD50E8083969EDB767B0CF6095179A163AB3661A05FBD5FAAAE82918A9962F0B93B855F97993EC975EEAA80D740ADBF4FF747359D041D5C33EA71D281E446B14773BCA97B43A23FB801676BD207A436C6481F1D2B9078717461A5B9D32E688F87748544523B524B0D57D5EA77A2775D2ECFA032CFBDBF52FB3786160279004E57AE6AF874E7303CE53299CCC041C7BC308D82A5698F3A8D0C38271AE35F8E9DBFBB694B5C803D89F7AE435DE236D525F54759B65E372FCD68EF20FA7111F9E4AFF73";
                var b = new byte[h.Length/2];
                for (int i=0;i<b.Length;i++) b[i]=Convert.ToByte(h.Substring(i*2,2),16);
                return FromBytes(b);
            }
            private static BigInteger FromBytes(byte[] be) => new BigInteger(be, true, true);
            private static byte[] Min(BigInteger v) => v.ToByteArray(true, true);
            private static byte[] Pad(BigInteger v){var r=v.ToByteArray(true,true); if(r.Length==PadLen)return r; var p=new byte[PadLen]; Array.Copy(r,0,p,PadLen-r.Length,r.Length); return p;}
            private static byte[] H(params byte[][] parts){using var s=SHA1.Create();foreach(var p in parts)s.TransformBlock(p,0,p.Length,null,0);s.TransformFinalBlock(Array.Empty<byte>(),0,0);return s.Hash;}
            private static byte[] Sha512Prefix(string label, byte[] k, int take){using var s=SHA512.Create();var l=System.Text.Encoding.ASCII.GetBytes(label);s.TransformBlock(l,0,l.Length,null,0);s.TransformBlock(k,0,k.Length,null,0);s.TransformFinalBlock(Array.Empty<byte>(),0,0);var o=new byte[take];Array.Copy(s.Hash,o,take);return o;}
            private static byte[] Concat(byte[] a, byte[] b){var r=new byte[a.Length+b.Length];Array.Copy(a,0,r,0,a.Length);Array.Copy(b,0,r,a.Length,b.Length);return r;}
            private static bool Cmp(byte[] a, byte[] b){if(a.Length!=b.Length)return false;int d=0;for(int i=0;i<a.Length;i++)d|=a[i]^b[i];return d==0;}
        }

        private static byte[] FromHex(string h)
        {
            var b = new byte[h.Length / 2];
            for (int i = 0; i < b.Length; i++) b[i] = Convert.ToByte(h.Substring(i * 2, 2), 16);
            return b;
        }
    }
}
