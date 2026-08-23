using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.Serialization.Plists;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AirPlay.Crypto;
using AirPlay.Utils;
using Org.BouncyCastle.Crypto;

namespace AirPlay.SelfTest
{
    /// <summary>
    /// A headless, synthetic AirPlay *sender*. It speaks the exact wire contract that the
    /// lifted SteeBono receiver implements: pair-setup, pair-verify (Ed25519 + X25519),
    /// fp-setup (FairPlay), RTSP SETUP for a screen-mirroring (type 110) session, and finally
    /// streams AES-CTR-encrypted H.264 over the mirroring data channel.
    ///
    /// This is the primary regression harness: no real iPhone is available, so this drives the
    /// receiver end-to-end over loopback and asserts each stage. Because it is written against
    /// the receiver's own contract rather than a captured iOS trace, it validates the receiver's
    /// state machine + crypto + framing — not Apple-wire-format fidelity (see UNKNOWNS.md).
    /// </summary>
    public sealed class SyntheticSender : IDisposable
    {
        private readonly string _host;
        private readonly ushort _rtspPort;
        private readonly ushort _dataPort;
        private readonly string _activeRemote = "3729";

        private TcpClient _client;
        private NetworkStream _stream;
        private int _cseq = 0;

        // Sender key material.
        private X25519KeyPair _ecdh;               // sender ephemeral ECDH
        private byte[] _edSeed;                     // sender Ed25519 seed
        private byte[] _edPub;                      // sender Ed25519 public key
        private byte[] _receiverEcdhPub;            // learned during pair-verify
        private byte[] _ecdhShared;                 // derived DH secret

        // FairPlay material chosen for the session (one of the reference KAT vectors).
        private byte[] _keyMsg;                     // 164-byte FPLY block (fp-setup #2 body)
        private byte[] _ekey;                        // 72-byte encrypted AES key (SETUP ekey)
        private byte[] _eiv;                         // 16-byte IV (SETUP eiv)
        private long _streamConnectionId = 0x1122334455667788L; // forces 8-byte plist int

        public SyntheticSender(string host, ushort rtspPort, ushort dataPort,
            byte[] keyMsg, byte[] ekey, byte[] eiv)
        {
            _host = host;
            _rtspPort = rtspPort;
            _dataPort = dataPort;
            _keyMsg = keyMsg;
            _ekey = ekey;
            _eiv = eiv;
        }

        public long StreamConnectionId => _streamConnectionId;
        public byte[] EcdhShared => _ecdhShared;

        public async Task ConnectAsync(CancellationToken ct)
        {
            _client = new TcpClient();
            await _client.ConnectAsync(_host, _rtspPort, ct).ConfigureAwait(false);
            _stream = _client.GetStream();

            _ecdh = X25519Crypto.GenerateKeyPair();
            _edSeed = Enumerable.Range(64, 32).Select(i => (byte)i).ToArray();
            Ed25519Crypto.KeyPairFromSeed(out _edPub, out _edSeed, _edSeed);
        }

        /// <summary>POST /pair-setup — receiver returns its 32-byte Ed25519 public key.</summary>
        public async Task<byte[]> PairSetupAsync(CancellationToken ct)
        {
            var resp = await SendAsync("POST", "/pair-setup", "application/octet-stream", new byte[32], ct)
                .ConfigureAwait(false);
            if (resp.Body.Length != 32)
                throw new ProtocolAssertException($"pair-setup: expected 32-byte pubkey, got {resp.Body.Length}");
            return resp.Body;
        }

        /// <summary>POST /pair-verify (two round-trips) establishing the shared secret + signature.</summary>
        public async Task PairVerifyAsync(CancellationToken ct)
        {
            // --- Round 1 (flag=1): send our ECDH+Ed public keys, receive receiver ECDH + enc sig.
            var msg1 = new byte[4 + 32 + 32];
            msg1[0] = 0x01;
            Array.Copy(_ecdh.PublicKey, 0, msg1, 4, 32);
            Array.Copy(_edPub, 0, msg1, 36, 32);

            var r1 = await SendAsync("POST", "/pair-verify", "application/octet-stream", msg1, ct)
                .ConfigureAwait(false);
            if (r1.Body.Length != 96)
                throw new ProtocolAssertException($"pair-verify #1: expected 96 bytes, got {r1.Body.Length}");

            _receiverEcdhPub = r1.Body.Take(32).ToArray();
            _ecdhShared = X25519Crypto.CalculateAgreement(_ecdh.PrivateKey, _receiverEcdhPub);

            // --- Round 2 (flag=0): sign (our_ecdh || receiver_ecdh), encrypt with the CTR keystream
            // advanced by 64 bytes (mirrors the receiver's ProcessBytes(zeros64) + DoFinal).
            var dataToSign = new byte[64];
            Array.Copy(_ecdh.PublicKey, 0, dataToSign, 0, 32);
            Array.Copy(_receiverEcdhPub, 0, dataToSign, 32, 32);
            var signature = Ed25519Crypto.Sign(dataToSign, _edSeed);

            IBufferedCipher cipher = Utilities.InitializeChiper(_ecdhShared);
            cipher.ProcessBytes(new byte[64]);              // advance keystream 4 blocks
            byte[] encryptedSig = cipher.DoFinal(signature); // 64 bytes

            var msg2 = new byte[4 + 64];
            msg2[0] = 0x00;
            Array.Copy(encryptedSig, 0, msg2, 4, 64);

            await SendAsync("POST", "/pair-verify", "application/octet-stream", msg2, ct).ConfigureAwait(false);
        }

        /// <summary>POST /fp-setup — two messages; validates FairPlay negotiation lengths.</summary>
        public async Task FpSetupAsync(CancellationToken ct)
        {
            // fp-setup #1: 16-byte request → 142-byte reply. body[4]=0x03, mode=body[14].
            var fp1 = new byte[16];
            byte[] fplyHeader = { 0x46, 0x50, 0x4c, 0x59, 0x03, 0x01, 0x02, 0x00, 0x00, 0x00, 0x00, 0x02 };
            Array.Copy(fplyHeader, fp1, fplyHeader.Length);
            fp1[14] = 0x00; // mode 0

            var r1 = await SendAsync("POST", "/fp-setup", "application/octet-stream", fp1, ct)
                .ConfigureAwait(false);
            if (r1.Body.Length != 142)
                throw new ProtocolAssertException($"fp-setup #1: expected 142 bytes, got {r1.Body.Length}");

            // fp-setup #2: 164-byte request → 32-byte reply. Sends the reference FPLY key block.
            var r2 = await SendAsync("POST", "/fp-setup", "application/octet-stream", _keyMsg, ct)
                .ConfigureAwait(false);
            if (r2.Body.Length != 32)
                throw new ProtocolAssertException($"fp-setup #2: expected 32 bytes, got {r2.Body.Length}");
        }

        /// <summary>
        /// The two SETUP requests for a mirroring session:
        /// #1 carries ekey/eiv/isScreenMirroringSession; #2 carries the type-110 stream.
        /// Reaching a 200 here is the M1 milestone ("pair-setup through RTSP SETUP").
        /// </summary>
        public async Task SetupMirroringAsync(CancellationToken ct)
        {
            // SETUP #1
            var setup1 = new Hashtable
            {
                ["et"] = (short)0,
                ["ekey"] = _ekey,
                ["eiv"] = _eiv,
                ["isScreenMirroringSession"] = true,
                ["timingPort"] = (short)0,
            };
            var r1 = await SendAsync("SETUP", "rtsp://libreplay/stream", "application/x-apple-binary-plist",
                WritePlist(setup1), ct).ConfigureAwait(false);
            AssertPlist(r1, "SETUP #1");

            // SETUP #2 — one stream, type 110 (mirroring).
            var stream = new Hashtable
            {
                ["type"] = (short)110,
                ["streamConnectionID"] = _streamConnectionId,
            };
            var streams = new Hashtable { ["streams"] = new ArrayList { stream } };
            var r2 = await SendAsync("SETUP", "rtsp://libreplay/stream", "application/x-apple-binary-plist",
                WritePlist(streams), ct).ConfigureAwait(false);
            AssertPlist(r2, "SETUP #2");
        }

        /// <summary>
        /// Open the mirroring data channel and stream a known H.264 elementary stream:
        /// one type-1 avcC (SPS/PPS) config packet followed by AES-CTR-encrypted type-0 frames.
        /// The receiver decrypts + reframes to Annex-B and raises OnH264DataReceived.
        /// </summary>
        public async Task StreamH264Async(H264TestStream clip, CancellationToken ct)
        {
            using var dataClient = new TcpClient();
            await dataClient.ConnectAsync(_host, _dataPort, ct).ConfigureAwait(false);
            using var dataStream = dataClient.GetStream();

            // Derive the same AES-CTR stream key the receiver derives (see MirroringListener).
            var decryptedAesKey = new byte[16];
            new OmgHax().DecryptAesKey(_keyMsg, _ekey, decryptedAesKey);

            var connId = ((ulong)_streamConnectionId).ToString();
            byte[] eaesKey = Utilities.Hash(decryptedAesKey, _ecdhShared);
            byte[] hash1 = Utilities.Hash(Encoding.UTF8.GetBytes($"AirPlayStreamKey{connId}"), Utilities.CopyOfRange(eaesKey, 0, 16));
            byte[] hash2 = Utilities.Hash(Encoding.UTF8.GetBytes($"AirPlayStreamIV{connId}"), Utilities.CopyOfRange(eaesKey, 0, 16));
            byte[] aesKey = Utilities.CopyOfRange(hash1, 0, 16);
            byte[] aesIv = Utilities.CopyOfRange(hash2, 0, 16);

            var cipher = Org.BouncyCastle.Security.CipherUtilities.GetCipher("AES/CTR/NoPadding");
            var keyParam = Org.BouncyCastle.Security.ParameterUtilities.CreateKeyParameter("AES", aesKey);
            cipher.Init(true, new Org.BouncyCastle.Crypto.Parameters.ParametersWithIV(keyParam, aesIv, 0, aesIv.Length));

            // type-1 config packet (not encrypted)
            await SendMirroringPacketAsync(dataStream, 1, clip.AvccConfig, ct).ConfigureAwait(false);

            // type-0 frames (AES-CTR encrypted, each a multiple of 16 bytes)
            foreach (var frame in clip.Frames)
            {
                if (frame.Length % 16 != 0)
                    throw new ProtocolAssertException("Frame length must be a multiple of 16 for clean CTR streaming");
                var enc = new byte[frame.Length];
                cipher.ProcessBytes(frame, 0, frame.Length, enc, 0);
                await SendMirroringPacketAsync(dataStream, 0, enc, ct).ConfigureAwait(false);
            }
        }

        private static async Task SendMirroringPacketAsync(NetworkStream s, ushort payloadType, byte[] payload, CancellationToken ct)
        {
            var header = new byte[128];
            // bytes 0-3: payload size (uint32 little-endian)
            header[0] = (byte)(payload.Length & 0xFF);
            header[1] = (byte)((payload.Length >> 8) & 0xFF);
            header[2] = (byte)((payload.Length >> 16) & 0xFF);
            header[3] = (byte)((payload.Length >> 24) & 0xFF);
            // bytes 4-5: payload type
            header[4] = (byte)(payloadType & 0xFF);
            header[5] = 0;
            // For type 1 the receiver reads width/height as floats at offsets 40/56; leave 0.
            await s.WriteAsync(header, ct).ConfigureAwait(false);
            await s.WriteAsync(payload, ct).ConfigureAwait(false);
            await s.FlushAsync(ct).ConfigureAwait(false);
        }

        private static void AssertPlist(RtspResponse resp, string stage)
        {
            if ((int)resp.StatusCode != 200)
                throw new ProtocolAssertException($"{stage}: expected 200 OK, got {(int)resp.StatusCode}");
            if (resp.Body.Length == 0)
                throw new ProtocolAssertException($"{stage}: empty plist body");
        }

        // ---- RTSP request/response plumbing -------------------------------------------------

        private async Task<RtspResponse> SendAsync(string method, string path, string contentType,
            byte[] body, CancellationToken ct)
        {
            _cseq++;
            var sb = new StringBuilder();
            sb.Append($"{method} {path} RTSP/1.0\r\n");
            sb.Append($"CSeq: {_cseq}\r\n");
            sb.Append($"Active-Remote: {_activeRemote}\r\n");
            sb.Append("User-Agent: LibrePlay-SyntheticSender/1.0\r\n");
            if (body != null && body.Length > 0)
            {
                sb.Append($"Content-Type: {contentType}\r\n");
            }
            sb.Append($"Content-Length: {body?.Length ?? 0}\r\n");
            sb.Append("\r\n");

            var head = Encoding.ASCII.GetBytes(sb.ToString());
            var packet = body != null && body.Length > 0 ? head.Concat(body).ToArray() : head;

            await _stream.WriteAsync(packet, ct).ConfigureAwait(false);
            await _stream.FlushAsync(ct).ConfigureAwait(false);

            return await ReadResponseAsync(ct).ConfigureAwait(false);
        }

        private async Task<RtspResponse> ReadResponseAsync(CancellationToken ct)
        {
            // Read until end of headers (\r\n\r\n), then read Content-Length bytes.
            var buffer = new List<byte>();
            var tmp = new byte[1];
            int headerEnd = -1;
            while (headerEnd < 0)
            {
                int n = await _stream.ReadAsync(tmp, ct).ConfigureAwait(false);
                if (n == 0) throw new IOException("Receiver closed connection during header read");
                buffer.Add(tmp[0]);
                if (buffer.Count >= 4 &&
                    buffer[^4] == 0x0D && buffer[^3] == 0x0A && buffer[^2] == 0x0D && buffer[^1] == 0x0A)
                {
                    headerEnd = buffer.Count;
                }
            }

            var headerText = Encoding.ASCII.GetString(buffer.ToArray(), 0, headerEnd);
            var lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
            var statusParts = lines[0].Split(' ');
            int statusCode = statusParts.Length >= 2 && int.TryParse(statusParts[1], out var sc) ? sc : 0;

            int contentLength = 0;
            foreach (var line in lines.Skip(1))
            {
                if (line.StartsWith("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    var idx = line.IndexOf(':');
                    if (idx >= 0) int.TryParse(line.Substring(idx + 1).Trim(), out contentLength);
                }
            }

            var respBody = new byte[contentLength];
            int read = 0;
            while (read < contentLength)
            {
                int n = await _stream.ReadAsync(respBody.AsMemory(read, contentLength - read), ct).ConfigureAwait(false);
                if (n == 0) throw new IOException("Receiver closed connection during body read");
                read += n;
            }

            return new RtspResponse { StatusCode = statusCode, Body = respBody };
        }

        private static byte[] WritePlist(IDictionary dict)
        {
            using var ms = new MemoryStream();
            new BinaryPlistWriter().WriteObject(ms, dict, false);
            return ms.ToArray();
        }

        public void Dispose()
        {
            _stream?.Dispose();
            _client?.Dispose();
        }

        private sealed class RtspResponse
        {
            public int StatusCode { get; set; }
            public byte[] Body { get; set; }
        }
    }

    public sealed class ProtocolAssertException : Exception
    {
        public ProtocolAssertException(string message) : base(message) { }
    }
}
