using System;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using AirPlay.Models;
using AirPlay.Models.Configs;
using AirPlay.Models.Enums;
using AirPlay.Services.Implementations;
using AirPlay.Utils;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace AirPlay.Listeners
{
    public class AudioListener : BaseUdpListener
    {
        public const int RAOP_PACKET_LENGTH = 50000;
        public const int RAOP_BUFFER_LENGTH = 1024; //512;
        public const ulong OFFSET_1900_TO_1970 = 2208988800UL;

        private readonly IRtspReceiver _receiver;
        private readonly string _sessionId;
        private IBufferedCipher _aesCbcDecrypt;
        private readonly OmgHax _omgHax = new OmgHax();

        private IDecoder _decoder;
        private ulong _sync_time;
        private ulong _sync_timestamp;
        private ushort _controlSequenceNumber = 0;
        private RaopBuffer _raopBuffer;
        private Socket _cSocket;

        private readonly string _aacLibPath;
        private readonly object _audioLock = new object();
        private int _cErrors, _dErrors;
        private long _cPackets, _dPackets;

        // How many packets may queue behind a missing head before we give up waiting for its
        // resend and skip the gap. Small = low latency + keeps flowing through loss (good for
        // lossy streams like TikTok); large = waits longer for perfect audio. ~16 packets of
        // AAC-ELD (480 samples @ 44100) is ~175ms. Overridable via LIBREPLAY_AUDIO_RESEND.
        private static readonly int _resendWindow = ResolveResendWindow();
        private static int ResolveResendWindow()
        {
            var s = Environment.GetEnvironmentVariable("LIBREPLAY_AUDIO_RESEND");
            if (s != null && int.TryParse(s, out var v) && v >= 1 && v <= RAOP_BUFFER_LENGTH) return v;
            return 16;
        }

        // RAOP jitter-buffer diagnostics (packets in vs frames delivered/skipped/waited). Static so
        // the host app can read them without reaching into the per-session listener; one mirroring
        // audio session is active at a time, and the totals are monotonic like quantaServed.
        private static long _audioReceived, _audioDelivered, _audioSkipped, _audioWaited;
        public static long AudioReceived => System.Threading.Interlocked.Read(ref _audioReceived);
        public static long AudioDelivered => System.Threading.Interlocked.Read(ref _audioDelivered);
        public static long AudioSkipped => System.Threading.Interlocked.Read(ref _audioSkipped);
        public static long AudioWaited => System.Threading.Interlocked.Read(ref _audioWaited);

        public AudioListener(IRtspReceiver receiver, string sessionId, ushort cport, ushort dport, string aacLibPath) : base(cport, dport)
        {
            _receiver = receiver ?? throw new ArgumentNullException(nameof(receiver));
            _sessionId = sessionId ?? throw new ArgumentNullException(nameof(sessionId));
            _aacLibPath = aacLibPath;

            _raopBuffer = RaopBufferInit();
            _aesCbcDecrypt = CipherUtilities.GetCipher("AES/CBC/NoPadding");
        }

        public override async Task OnRawCSocketAsync(Socket cSocket, CancellationToken cancellationToken)
        {
            Console.WriteLine("Initializing recevie audio control from socket..");

            _cSocket = cSocket;

            // Get session by active-remove header value
            var session = await SessionManager.Current.GetSessionAsync(_sessionId);

            // If we have not decripted session AesKey
            if (session.DecryptedAesKey == null)
            {
                byte[] decryptedAesKey = new byte[16];
                _omgHax.DecryptAesKey(session.KeyMsg, session.AesKey, decryptedAesKey);
                session.DecryptedAesKey = decryptedAesKey;
            }

            await SessionManager.Current.CreateOrUpdateSessionAsync(_sessionId, session);

            var packet = new byte[RAOP_PACKET_LENGTH];

            do
            {
                int cret;
                try { cret = cSocket.Receive(packet, 0, RAOP_PACKET_LENGTH, SocketFlags.None, out SocketError error);
                      if (error != SocketError.Success) { if (++_cErrors > 50) break; Thread.Sleep(2); continue; } _cErrors = 0; }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) { if (++_cErrors > 50) break; Thread.Sleep(2); continue; }

                long cPktNum = ++_cPackets;
                if (cPktNum <= 8 || cPktNum % 1000 == 0)
                    ProtocolDiag.Log($"raop ctrl pkt#{cPktNum}: len={cret} type=0x{packet[1] & ~0x80:X2}");

                var mem = new MemoryStream(packet);
                using (var reader = new BinaryReader(mem))
                {
                    mem.Position = 1;
                    int type_c = reader.ReadByte() & ~0x80;
                    if (type_c == 0x56)
                    {
                        mem.Position = 4;
                        var data = reader.ReadBytes(cret - 4);

                        // The control and data sockets run on separate threads and share the AES
                        // cipher, RAOP buffer and decoder — serialize to avoid the data race that
                        // corrupted state and crashed the process intermittently.
                        lock (_audioLock)
                        {
                            InitAesCbcCipher(session.DecryptedAesKey, session.EcdhShared, session.AesIv);
                            RaopBufferQueue(_raopBuffer, data, (ushort)data.Length, session);
                        }
                    }
                    else if (type_c == 0x54)
                    {
                        /**
                            * packetlen = 20
                            * bytes	description
                            8	RTP header without SSRC
                            8	current NTP time
                            4	RTP timestamp for the next audio packet
                            */

                        mem.Position = 8;
                        ulong ntp_time = (((ulong)reader.ReadInt32()) * 1000000UL) + ((((ulong)reader.ReadInt32()) * 1000000UL) / Int32.MaxValue);
                        uint rtp_timestamp = (uint)((packet[4] << 24) | (packet[5] << 16) | (packet[6] << 8) | packet[7]);
                        uint next_timestamp = (uint)((packet[16] << 24) | (packet[17] << 16) | (packet[18] << 8) | packet[19]);

                        _sync_time = ntp_time - OFFSET_1900_TO_1970 * 1000000UL;
                        _sync_timestamp = rtp_timestamp;
                    }
                    else
                    {
                        // Only visible in the rolling log, not the (windowless) console.
                        if (cPktNum <= 8 || cPktNum % 1000 == 0)
                            ProtocolDiag.Log($"raop ctrl pkt#{cPktNum}: unknown type 0x{type_c:X2} len={cret}");
                    }
                }
                // Buffer reused; Receive overwrites the region it reports. (The old per-packet
                // 50KB Array.Fill was a pointless cache-thrashing memset.)
            } while (!cancellationToken.IsCancellationRequested);

            Console.WriteLine("Closing audio control socket..");
        }

        public override async Task OnRawDSocketAsync(Socket dSocket, CancellationToken cancellationToken)
        {
            Console.WriteLine("Initializing recevie audio data from socket..");

            // Get current session
            var session = await SessionManager.Current.GetSessionAsync(_sessionId);

            // If we have not decripted session AesKey
            if (session.DecryptedAesKey == null)
            {
                byte[] decryptedAesKey = new byte[16];
                _omgHax.DecryptAesKey(session.KeyMsg, session.AesKey, decryptedAesKey);
                session.DecryptedAesKey = decryptedAesKey;
            }

            // Initialize decoder
            InitializeDecoder(session.AudioFormat);

            await SessionManager.Current.CreateOrUpdateSessionAsync(_sessionId, session);

            var packet = new byte[RAOP_PACKET_LENGTH];

            do
            {
                int dret;
                try { dret = dSocket.Receive(packet, 0, RAOP_PACKET_LENGTH, SocketFlags.None, out SocketError error);
                      if (error != SocketError.Success) { if (++_dErrors > 50) break; Thread.Sleep(2); continue; } _dErrors = 0; }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) { if (++_dErrors > 50) break; Thread.Sleep(2); continue; }

                // RTP payload type
                int type_d = packet[1] & ~0x80;
                long pktNum = ++_dPackets;

                // NB: check the RECEIVED length, not packet.Length (the reusable 50KB buffer,
                // which is always >= 12 — runts used to count as received and queue nothing,
                // which made 'received=N delivered=0' undiagnosable).
                if (dret >= 12)
                {
                    System.Threading.Interlocked.Increment(ref _audioReceived);
                    bool no_resend = false;
                    byte[] audiobuf;
                    int audiobuflen = 0;
                    uint timestamp = 0;
                    int queued;
                    var pcmOut = new System.Collections.Generic.List<PcmData>();

                    // Shared cipher/buffer/decoder — serialize against the control-socket thread.
                    lock (_audioLock)
                    {
                        InitAesCbcCipher(session.DecryptedAesKey, session.EcdhShared, session.AesIv);
                        queued = RaopBufferQueue(_raopBuffer, packet, (ushort)dret, session);

                        // Hard cap on frames dequeued per packet. One packet can only ever release
                        // a handful of buffered frames; a real buffer holds at most RAOP_BUFFER_LENGTH.
                        // This is belt-and-braces so that no dequeue-state-machine bug can ever again
                        // spin this loop and balloon pcmOut (the PcmData[] that hit 12GB).
                        int drained = 0;
                        while (drained < RAOP_BUFFER_LENGTH &&
                               (audiobuf = RaopBufferDequeue(_raopBuffer, ref audiobuflen, ref timestamp, no_resend)) != null)
                        {
                            drained++;
                            if (audiobuf.Length == 0) continue;   // silence/placeholder: nothing to play
                            pcmOut.Add(new PcmData
                            {
                                Length = 960,
                                Data = audiobuf,
                                Pts = (ulong)(timestamp - _sync_timestamp) * 1000000UL / 44100 + _sync_time,
                            });
                        }

                        if (!no_resend)
                            RaopBufferHandleResends(_raopBuffer, _cSocket, _controlSequenceNumber);
                    }

                    if (pktNum <= 8 || pktNum % 1000 == 0)
                        ProtocolDiag.Log($"raop data pkt#{pktNum}: len={dret} type=0x{type_d:X2} " +
                            $"seq={(packet[2] << 8) | packet[3]} queue={queued} pcmOut={pcmOut.Count} " +
                            $"first={_raopBuffer.FirstSeqNum} last={_raopBuffer.LastSeqNum} empty={_raopBuffer.IsEmpty}");

                    // Deliver PCM outside the lock.
                    foreach (var pcm in pcmOut) _receiver.OnPCMData(pcm);
                }
                else if (pktNum <= 8 || pktNum % 1000 == 0)
                {
                    ProtocolDiag.Log($"raop data pkt#{pktNum}: runt len={dret} type=0x{type_d:X2} (ignored)");
                }

                // The packet buffer is REUSED: RaopBufferQueue copies everything it keeps (into
                // `raw` and the entry's AudioBuffer). Allocating 50KB per packet here was ~14MB/s
                // of garbage at mirroring rates — the GC churn showed up as video frame hitches.
            } while (!cancellationToken.IsCancellationRequested);

            Console.WriteLine("Closing audio data socket..");
        }

        public Task FlushAsync(int nextSequence)
        {
            lock (_audioLock) RaopBufferFlush(_raopBuffer, nextSequence);
            return Task.CompletedTask;
        }

        private void InitAesCbcCipher(byte[] aesKey, byte[] ecdhShared, byte[] aesIv)
        {
            byte[] hash = Utilities.Hash(aesKey, ecdhShared);
            byte[] eaesKey = Utilities.CopyOfRange(hash, 0, 16);

            var keyParameter = ParameterUtilities.CreateKeyParameter("AES", eaesKey);
            var cipherParameters = new ParametersWithIV(keyParameter, aesIv, 0, aesIv.Length);

            _aesCbcDecrypt.Init(false, cipherParameters);
        }

        private RaopBuffer RaopBufferInit()
        {
            var audio_buffer_size = 480 * 4;
            var raop_buffer = new RaopBuffer();

            // Each entry gets its own buffer. The lifted code allocated one big 2MB backing array
            // and sliced entries with Buffer.Skip(i).Take(size) — which (a) sliced OVERLAPPING
            // windows (off by i bytes, not i*size) and (b) copied via ToArray() anyway, so the big
            // array was pure waste held for the session's lifetime.
            for (int i = 0; i < RAOP_BUFFER_LENGTH; i++)
            {
                var entry = raop_buffer.Entries[i];
                entry.AudioBufferSize = audio_buffer_size;
                entry.AudioBufferLen = 0;
                entry.AudioBuffer = new byte[audio_buffer_size];
                raop_buffer.Entries[i] = entry;
            }

            raop_buffer.IsEmpty = true;

	        return raop_buffer;
        }

        public int RaopBufferQueue(RaopBuffer raop_buffer, byte[] data, ushort datalen, Session session)
        {
            int encryptedlen;
            RaopBufferEntry entry;

            /* Check packet data length is valid */
            if (datalen < 12 || datalen > RAOP_PACKET_LENGTH)
            {
                return -1;
            }

            var seqnum = (ushort)((data[2] << 8) | data[3]);
            if (datalen == 16 && data[12] == 0x0 && data[13] == 0x68 && data[14] == 0x34 && data[15] == 0x0)
            {
                return 0;
            }

            // Ignore, old
            if (!raop_buffer.IsEmpty && seqnum < raop_buffer.FirstSeqNum && seqnum != 0)
            {
                return 0;
            }

            /* Check that there is always space in the buffer, otherwise flush */
            if (raop_buffer.FirstSeqNum + RAOP_BUFFER_LENGTH < seqnum || seqnum == 0)
            {
                RaopBufferFlush(raop_buffer, seqnum);
            }

            entry = raop_buffer.Entries[seqnum % RAOP_BUFFER_LENGTH];
            if (entry.Available && entry.SeqNum == seqnum)
            {
                /* Packet resent, we can safely ignore */
                return 0;
            }

            entry.Flags = data[0];
            entry.Type = data[1];
            entry.SeqNum = seqnum;

            entry.TimeStamp = (uint)((data[4] << 24) | (data[5] << 16) | (data[6] << 8) | data[7]);
            entry.SSrc = (uint)((data[8] << 24) | (data[9] << 16) | (data[10] << 8) | data[11]);
            entry.Available = true;

            int payloadsize = datalen - 12;
            var raw = new byte[payloadsize];

            encryptedlen = payloadsize / 16 * 16;

            if (encryptedlen > 0)
            {
                _aesCbcDecrypt.ProcessBytes(data, 12, encryptedlen, data, 12);
                Array.Copy(data, 12, raw, 0, encryptedlen);
            }

            Array.Copy(data, 12 + encryptedlen, raw, encryptedlen, payloadsize - encryptedlen);

#if DUMP
            /* RAW -> DUMP */
            var fPath = Path.Combine(_dConfig.Path, "frames/");
            File.WriteAllBytes($"{fPath}raw_{seqnum}", raw);
#endif
            /* RAW -> PCM */
            var length = _decoder.GetOutputStreamLength();
            var output = new byte[length];

            var res = _decoder.DecodeFrame(raw, ref output, length);
            if (res != 0)
            {
                output = new byte[length];
                Console.WriteLine($"Decoding error. Decoder: {_decoder.Type} Code: {res}");
            }

#if DUMP
            var pPath = Path.Combine(_dConfig.Path, "pcm/");
            Console.WriteLine($"RES: {res}");
            Console.WriteLine($"PCM: {output.Length}");
            Console.WriteLine($"LNG: {length}");
            File.WriteAllBytes($"{pPath}raw_{seqnum}", output);
#endif
            Array.Copy(output, 0, entry.AudioBuffer, 0, output.Length);
            entry.AudioBufferLen = output.Length;

            /* Update the raop_buffer seqnums */
            if (raop_buffer.IsEmpty)
            {
                raop_buffer.FirstSeqNum = seqnum;
                raop_buffer.LastSeqNum = seqnum;
                raop_buffer.IsEmpty = false;
            }

            if (raop_buffer.LastSeqNum < seqnum)
            {
                raop_buffer.LastSeqNum = seqnum;
            }

            // Update entries
            raop_buffer.Entries[seqnum % RAOP_BUFFER_LENGTH] = entry;

            return 1;
        }

        public byte[] RaopBufferDequeue(RaopBuffer raop_buffer, ref int length, ref uint pts, bool noResend)
        {
            // Loop so that when we give up on a missing packet we can immediately deliver the next
            // one that DID arrive, in the same call. Bounded by buflen (FirstSeqNum advances each
            // skip until it meets a present entry or catches LastSeqNum), so it always terminates.
            while (true)
            {
                short buflen = (short)(raop_buffer.LastSeqNum - raop_buffer.FirstSeqNum + 1);

                /* Cannot dequeue from an empty / caught-up buffer */
                if (raop_buffer.IsEmpty || buflen <= 0)
                {
                    length = 0;
                    return null;
                }

                var entry = raop_buffer.Entries[raop_buffer.FirstSeqNum % RAOP_BUFFER_LENGTH];

                if (!noResend && !entry.Available)
                {
                    // Head packet is missing. Wait only a SHORT resend window; if more than that
                    // many packets have already queued up behind it, the resend is not coming, so
                    // drop the gap and move on. The old code waited until the buffer was full
                    // (RAOP_BUFFER_LENGTH ~= 11s), so a single lost packet stalled audio for
                    // seconds -- fine on Balatro's near-lossless stream, but TikTok's lossy
                    // high-bitrate stream lost packets constantly and audio was mostly dead.
                    if (buflen <= _resendWindow)
                    {
                        length = 0;
                        _audioWaited++;
                        return null;                  // hold briefly for the resend
                    }

                    // Give up on this packet and re-check the next head in the same call.
                    entry.Available = false;
                    entry.AudioBufferLen = 0;
                    raop_buffer.Entries[raop_buffer.FirstSeqNum % RAOP_BUFFER_LENGTH] = entry;
                    raop_buffer.FirstSeqNum += 1;
                    _audioSkipped++;
                    continue;
                }

                // Deliver the head frame (present, or noResend forcing it out).
                entry.Available = false;
                length = entry.AudioBufferLen;
                pts = entry.TimeStamp;
                entry.AudioBufferLen = 0;
                raop_buffer.Entries[raop_buffer.FirstSeqNum % RAOP_BUFFER_LENGTH] = entry;
                raop_buffer.FirstSeqNum += 1;
                _audioDelivered++;

                if (noResend) return entry.AudioBuffer;
                if (length <= 0) return Array.Empty<byte>();
                // Copy out: entry.AudioBuffer is reused for a later packet while the returned PCM
                // is still queued for delivery. Plain Array.Copy, not LINQ (this runs ~92x/sec).
                var pcmOut = new byte[length];
                Array.Copy(entry.AudioBuffer, pcmOut, length);
                return pcmOut;
            }
        }

        private void RaopBufferFlush(RaopBuffer raop_buffer, int next_seq)
        {
            int i;
            for (i = 0; i < RAOP_BUFFER_LENGTH; i++)
            {
                raop_buffer.Entries[i].Available = false;
                raop_buffer.Entries[i].AudioBufferLen = 0;
            }
            if (next_seq < 0 || next_seq > 0xffff)
            {
                raop_buffer.IsEmpty = true;
            }
            else
            {
                raop_buffer.FirstSeqNum = (ushort)next_seq;
                raop_buffer.LastSeqNum = (ushort)(next_seq - 1);
            }
        }

        private void RaopBufferHandleResends(RaopBuffer raop_buffer, Socket cSocket, ushort control_seqnum)
        {
            RaopBufferEntry entry;

            if (Utilities.SeqNumCmp(raop_buffer.FirstSeqNum, raop_buffer.LastSeqNum) < 0)
            {
                int seqnum, count;

                for (seqnum = raop_buffer.FirstSeqNum; Utilities.SeqNumCmp(seqnum, raop_buffer.LastSeqNum) < 0; seqnum++)
                {
                    entry = raop_buffer.Entries[seqnum % RAOP_BUFFER_LENGTH];
                    if (entry.Available)
                    {
                        break;
                    }
                }
                if (Utilities.SeqNumCmp(seqnum, raop_buffer.FirstSeqNum) == 0)
                {
                    return;
                }
                count = Utilities.SeqNumCmp(seqnum, raop_buffer.FirstSeqNum);
                RaopRtpResendCallback(cSocket, control_seqnum, raop_buffer.FirstSeqNum, (ushort)count);
            }
        }

        private int RaopRtpResendCallback(Socket cSocket, ushort control_seqnum, ushort seqnum, ushort count)
        {
            var packet = new byte[8];
            ushort ourseqnum;

            int ret;
            ourseqnum = control_seqnum++;

            /* Fill the request buffer */
            packet[0] = 0x80;
            packet[1] = 0x55|0x80;
            packet[2] = (byte)(ourseqnum >> 8);
            packet[3] = (byte)ourseqnum;
            packet[4] = (byte)(seqnum >> 8);
            packet[5] = (byte)seqnum;
            packet[6] = (byte)(count >> 8);
            packet[7] = (byte)count;

            ret = cSocket.Send(packet, 0, packet.Length, SocketFlags.None);
            if (ret == -1) {
                Console.WriteLine("Resend packet - failed to send request");
            }

            return 0;
        }

        private void InitializeDecoder (AudioFormat audioFormat)
        {
            if (_decoder != null) return;

            if (audioFormat == AudioFormat.AAC)
            {
                // RTP info: 96 mpeg4-generic/44100/2, 96 mode=AAC-main; constantDuration=1024
                _decoder = new AACDecoder(_aacLibPath, TransportType.TT_MP4_RAW, AudioObjectType.AOT_AAC_MAIN, 1);
                _decoder.Config(44100, 2, 16, 1024);
            }
            else if (audioFormat == AudioFormat.AAC_ELD)
            {
                // RTP info: 96 mpeg4-generic/44100/2, 96 mode=AAC-eld; constantDuration=480
                // This is the format iOS screen mirroring uses; requires libfdk-aac.
                _decoder = new AACDecoder(_aacLibPath, TransportType.TT_MP4_RAW, AudioObjectType.AOT_ER_AAC_ELD, 1);
                _decoder.Config(44100, 2, 16, 480);
            }
            else
            {
                // PCM passthrough (ALAC is not supported — it needs a separate native codec).
                _decoder = new PCMDecoder();
            }
        }
    }
}
