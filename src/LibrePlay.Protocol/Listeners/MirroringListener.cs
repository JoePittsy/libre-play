using System;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AirPlay.Models;
using AirPlay.Services.Implementations;
using AirPlay.Utils;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace AirPlay.Listeners
{
    public class MirroringListener : BaseTcpListener
    {
        public const string AIR_PLAY_STREAM_KEY = "AirPlayStreamKey";
        public const string AIR_PLAY_STREAM_IV = "AirPlayStreamIV";

        private readonly IRtspReceiver _receiver;
        private readonly string _sessionId;
        private readonly IBufferedCipher _aesCtrDecrypt;
        private readonly OmgHax _omgHax = new OmgHax();

        private byte[] _og = new byte[16];
        private int _nextDecryptCount;

        public MirroringListener(IRtspReceiver receiver, string sessionId, ushort port) : base(port, true)
        {
            _receiver = receiver;
            _sessionId = sessionId;

            _aesCtrDecrypt = CipherUtilities.GetCipher("AES/CTR/NoPadding");
        }

        public override async Task OnRawReceivedAsync(TcpClient client, NetworkStream stream, CancellationToken cancellationToken)
        {
            // Get session by active-remove header value
            var session = await SessionManager.Current.GetSessionAsync(_sessionId);

            // If we have not decripted session AesKey
            if (session.DecryptedAesKey == null)
            {
                byte[] decryptedAesKey = new byte[16];
                _omgHax.DecryptAesKey(session.KeyMsg, session.AesKey, decryptedAesKey);
                session.DecryptedAesKey = decryptedAesKey;
            }

            InitAesCtrCipher(session.DecryptedAesKey, session.EcdhShared, session.StreamConnectionId);

            // Blocking exact-length reads, no pacing. The previous loop polled DataAvailable with
            // Task.Delay(1) ticks and slept 10ms after EVERY payload — a hard ~90 payloads/sec
            // ceiling. 60fps content sits at that ceiling, so any hiccup accumulated permanently
            // in the TCP buffer: mirroring drifted seconds behind and never caught up. It could
            // also SKIP a payload whose bytes hadn't arrived yet (`if (stream.DataAvailable)`),
            // desyncing the AES-CTR keystream. Reading exactly what the framing says fixes both.
            var headerBuffer = new byte[128];

            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    if (!await ReadExactAsync(stream, headerBuffer, 0, 4, cancellationToken).ConfigureAwait(false)) break;

                    if ((headerBuffer[0] == 80 && headerBuffer[1] == 79 && headerBuffer[2] == 83 && headerBuffer[3] == 84) || (headerBuffer[0] == 71 && headerBuffer[1] == 69 && headerBuffer[2] == 84))
                    {
                        // Request is POST or GET (skip the 4-byte marker, same as before)
                        continue;
                    }

                    if (!await ReadExactAsync(stream, headerBuffer, 4, 124, cancellationToken).ConfigureAwait(false)) break;

                    var header = new MirroringHeader(headerBuffer);

                    bool sessionDirty = false;
                    if (!session.Pts.HasValue) { session.Pts = header.PayloadPts; sessionDirty = true; }
                    if (!session.WidthSource.HasValue) { session.WidthSource = header.WidthSource; sessionDirty = true; }
                    if (!session.HeightSource.HasValue) { session.HeightSource = header.HeightSource; sessionDirty = true; }

                    if (header.PayloadSize < 0 || header.PayloadSize > 64 * 1024 * 1024)
                    {
                        // A nonsense size means we lost framing; bail so iOS reconnects cleanly.
                        ProtocolDiag.Log($"mirroring framing lost (payloadSize={header.PayloadSize}), closing");
                        break;
                    }

                    // Per-payload allocation is required for type-0: the buffer is handed to the
                    // decoder queue and must stay immutable once emitted.
                    byte[] payload = new byte[header.PayloadSize];
                    if (header.PayloadSize > 0 &&
                        !await ReadExactAsync(stream, payload, 0, header.PayloadSize, cancellationToken).ConfigureAwait(false)) break;

                    try
                    {
                        if (header.PayloadType == 0)
                        {
                            DecryptVideoData(payload, out byte[] output);
                            ProtocolDiag.LogVerbose($"mirror type=0 payloadSize={header.PayloadSize} spsPps={(session.SpsPps?.Length ?? 0)} firstBytes={FirstHex(output, 8)}");
                            ProcessVideo(output, session.SpsPps, session.Pts.Value, session.WidthSource.Value, session.HeightSource.Value);
                        }
                        else if (header.PayloadType == 1)
                        {
                            ProcessSpsPps(payload, out byte[] spsPps);
                            session.SpsPps = spsPps;
                            sessionDirty = true;
                            ProtocolDiag.Log($"mirror type=1 (SPS/PPS) payloadSize={header.PayloadSize} spsPpsLen={(spsPps?.Length ?? 0)}");
                        }
                        else
                        {
                            // type-5 payloads are not video on the type-0 cipher stream
                            // (decrypting them yields garbage), and skipping them never
                            // desyncs type-0. They are heartbeats/other; ignore them.
                            ProtocolDiag.LogVerbose($"mirror type={header.PayloadType} payloadSize={header.PayloadSize} (ignored)");
                        }
                    }
                    catch (Exception e)
                    {
                        Console.WriteLine(e);
                    }

                    // Persist only when something changed — the old per-frame save rebuilt and
                    // replaced the whole Session object 60x/sec for nothing.
                    if (sessionDirty)
                    {
                        await SessionManager.Current.CreateOrUpdateSessionAsync(_sessionId, session).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) { /* stopping */ }
            catch (System.IO.IOException ex)
            {
                ProtocolDiag.Log($"mirroring stream ended: {ex.Message}");
            }

            Console.WriteLine($"Closing mirroring connection..");
        }

        /// <summary>Read exactly <paramref name="count"/> bytes; false on EOF.</summary>
        private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            int read = 0;
            while (read < count)
            {
                int n = await stream.ReadAsync(buffer.AsMemory(offset + read, count - read), cancellationToken).ConfigureAwait(false);
                if (n <= 0) return false;
                read += n;
            }
            return true;
        }

        private void DecryptVideoData(byte[] videoData, out byte[] output)
        {
            if (_nextDecryptCount > 0)
            {
                for (int i = 0; i < _nextDecryptCount; i++)
                {
                    videoData[i] = (byte)(videoData[i] ^ _og[(16 - _nextDecryptCount) + i]);
                }
            }

            int encryptlen = ((videoData.Length - _nextDecryptCount) / 16) * 16;
            _aesCtrDecrypt.ProcessBytes(videoData, _nextDecryptCount, encryptlen, videoData, _nextDecryptCount);
            Array.Copy(videoData, _nextDecryptCount, videoData, _nextDecryptCount, encryptlen);

            int restlen = (videoData.Length - _nextDecryptCount) % 16;
            int reststart = videoData.Length - restlen;
            _nextDecryptCount = 0;
            if (restlen > 0)
            {
                Array.Fill(_og, (byte)0);
                Array.Copy(videoData, reststart, _og, 0, restlen);
                _aesCtrDecrypt.ProcessBytes(_og, 0, 16, _og, 0);
                Array.Copy(_og, 0, videoData, reststart, restlen);
                _nextDecryptCount = 16 - restlen;
            }

            // Decryption is fully in-place, so the input buffer IS the decrypted output. The
            // original code allocated a second ~86KB array here and copied into it every single
            // frame — a large-object-heap allocation per frame, for nothing. Hand the same buffer
            // straight back.
            output = videoData;
        }

        private void InitAesCtrCipher(byte[] aesKey, byte[] ecdhShared, string streamConnectionId)
        {
            byte[] eaesKey = Utilities.Hash(aesKey, ecdhShared);

            byte[] skey = Encoding.UTF8.GetBytes($"{AIR_PLAY_STREAM_KEY}{streamConnectionId}");
            byte[] hash1 = Utilities.Hash(skey, Utilities.CopyOfRange(eaesKey, 0, 16));

            byte[] siv = Encoding.UTF8.GetBytes($"{AIR_PLAY_STREAM_IV}{streamConnectionId}");
            byte[] hash2 = Utilities.Hash(siv, Utilities.CopyOfRange(eaesKey, 0, 16));

            byte[] decryptAesKey = new byte[16];
            byte[] decryptAesIV = new byte[16];
            Array.Copy(hash1, 0, decryptAesKey, 0, 16);
            Array.Copy(hash2, 0, decryptAesIV, 0, 16);

            var keyParameter = ParameterUtilities.CreateKeyParameter("AES", decryptAesKey);
            var cipherParameters = new ParametersWithIV(keyParameter, decryptAesIV, 0, decryptAesIV.Length);

            _aesCtrDecrypt.Init(false, cipherParameters);

            _streamKey = decryptAesKey;
            _streamIv = decryptAesIV;
        }

        private byte[] _streamKey, _streamIv;

        /// <summary>
        /// One-shot decrypt of a payload with a FRESH AES-CTR cipher (counter 0), independent of
        /// the continuous type-0 stream cipher. Used to probe/handle type-5 payloads without ever
        /// disturbing the type-0 keystream.
        /// </summary>
        private byte[] DecryptFresh(byte[] data)
        {
            if (_streamKey == null) return null;
            var cipher = CipherUtilities.GetCipher("AES/CTR/NoPadding");
            var keyParameter = ParameterUtilities.CreateKeyParameter("AES", _streamKey);
            cipher.Init(false, new ParametersWithIV(keyParameter, _streamIv, 0, _streamIv.Length));
            var outp = new byte[data.Length];
            int n = cipher.ProcessBytes(data, 0, data.Length, outp, 0);
            cipher.DoFinal(outp, n);
            return outp;
        }

        private void ProcessVideo(byte[] payload, byte[] spsPps, long pts, int widthSource, int heightSource)
        {
            // Convert AVCC (4-byte big-endian NAL length prefixes) to Annex-B start codes,
            // walking EVERY NAL in the access unit. The original SteeBono loop bailed after the
            // first NAL on any multi-NAL packet, silently dropping the frame; that is fixed here.
            // A malformed first length almost always means the AES-CTR decrypt produced garbage,
            // so we drop the frame rather than feed the decoder junk (which shows as black).
            int pos = 0;
            int nalCount = 0;
            while (pos + 4 <= payload.Length)
            {
                int nc_len = (payload[pos + 3] & 0xFF) | ((payload[pos + 2] & 0xFF) << 8)
                           | ((payload[pos + 1] & 0xFF) << 16) | ((payload[pos] & 0xFF) << 24);
                if (nc_len <= 0 || pos + 4 + (long)nc_len > payload.Length)
                {
                    if (nalCount == 0)
                    {
                        ProtocolDiag.Log($"ProcessVideo: dropping frame, bad NAL length {nc_len} (payload {payload.Length}B) — likely decrypt/framing mismatch");
                        return;
                    }
                    break;
                }
                payload[pos] = 0; payload[pos + 1] = 0; payload[pos + 2] = 0; payload[pos + 3] = 1;
                pos += 4 + nc_len;
                nalCount++;
            }

            if (spsPps.Length != 0)
            {
                var h264Data = new H264Data();
                h264Data.FrameType = payload[4] & 0x1f;
                if (h264Data.FrameType == 5)
                {
                    var payloadOut = (byte[])Array.CreateInstance(typeof(byte), payload.Length + spsPps.Length);

                    Array.Copy(spsPps, 0, payloadOut, 0, spsPps.Length);
                    Array.Copy(payload, 0, payloadOut, spsPps.Length, payload.Length);

                    h264Data.Data = payloadOut;
                    h264Data.Length = payload.Length + spsPps.Length;

                    // Release payload
                    payload = null;
                }
                else
                {
                    h264Data.Data = payload;
                    h264Data.Length = payload.Length;
                }

                h264Data.Pts = pts;
                h264Data.Width = widthSource;
                h264Data.Height = heightSource;

                ProtocolDiag.LogVerbose($"ProcessVideo: emit frameType={h264Data.FrameType} nals={nalCount} len={h264Data.Length} {widthSource}x{heightSource}");
                _receiver.OnData(h264Data);
            }
        }

        private static string FirstHex(byte[] data, int n)
        {
            if (data == null || data.Length == 0) return "(empty)";
            int c = Math.Min(n, data.Length);
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < c; i++) sb.Append(data[i].ToString("X2"));
            return sb.ToString();
        }

        private void ProcessSpsPps(byte[] payload, out byte[] spsPps)
        {
            var h264 = new H264Codec();

            h264.Version = payload[0];
            h264.ProfileHigh = payload[1];
            h264.Compatibility = payload[2];
            h264.Level = payload[3];
            h264.Reserved6AndNal = payload[4];
            h264.Reserved3AndSps = payload[5];
            h264.LengthOfSps = (short)(((payload[6] & 255) << 8) + (payload[7] & 255));

            var sequence = new byte[h264.LengthOfSps];
            Array.Copy(payload, 8, sequence, 0, h264.LengthOfSps);
            h264.SequenceParameterSet = sequence;
            h264.NumberOfPps = payload[h264.LengthOfSps + 8];
            h264.LengthOfPps = (short)(((payload[h264.LengthOfSps + 9] & 2040) + payload[h264.LengthOfSps + 10]) & 255);

            var picture = new byte[h264.LengthOfPps];
            Array.Copy(payload, h264.LengthOfSps + 11, picture, 0, h264.LengthOfPps);
            h264.PictureParameterSet = picture;

            if (h264.LengthOfSps + h264.LengthOfPps < 102400)
            {
                var spsPpsLen = h264.LengthOfSps + h264.LengthOfPps + 8;
                spsPps = new byte[spsPpsLen];

                spsPps[0] = 0;
                spsPps[1] = 0;
                spsPps[2] = 0;
                spsPps[3] = 1;

                Array.Copy(h264.SequenceParameterSet, 0, spsPps, 4, h264.LengthOfSps);

                spsPps[h264.LengthOfSps + 4] = 0;
                spsPps[h264.LengthOfSps + 5] = 0;
                spsPps[h264.LengthOfSps + 6] = 0;
                spsPps[h264.LengthOfSps + 7] = 1;

                Array.Copy(h264.PictureParameterSet, 0, spsPps, h264.LengthOfSps + 8, h264.LengthOfPps);
            }
            else
            {
                spsPps = null;
            }
        }
    }
}
