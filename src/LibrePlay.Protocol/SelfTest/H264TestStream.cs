using System;
using System.Collections.Generic;
using System.Linq;

namespace AirPlay.SelfTest
{
    /// <summary>
    /// A "known" H.264 elementary stream used by the synthetic sender: an avcC configuration
    /// record (SPS + PPS) plus one or more AVCC-framed access units (4-byte big-endian length
    /// prefix + NAL). Frame lengths are padded to a multiple of 16 so the receiver's AES-CTR
    /// decrypt is a clean block stream with no partial-block carry between packets.
    /// </summary>
    public sealed class H264TestStream
    {
        public byte[] Sps { get; }
        public byte[] Pps { get; }
        public byte[] AvccConfig { get; }
        public IReadOnlyList<byte[]> Frames { get; }

        public H264TestStream(byte[] sps, byte[] pps, IReadOnlyList<byte[]> frames)
        {
            Sps = sps;
            Pps = pps;
            AvccConfig = BuildAvcc(sps, pps);
            Frames = frames;
        }

        /// <summary>Build the avcC record in the exact layout MirroringListener.ProcessSpsPps expects.</summary>
        public static byte[] BuildAvcc(byte[] sps, byte[] pps)
        {
            var o = new List<byte>();
            o.Add(0x01);           // configurationVersion
            o.Add(sps[1]);         // AVCProfileIndication
            o.Add(sps[2]);         // profile_compatibility
            o.Add(sps[3]);         // AVCLevelIndication
            o.Add(0xFF);           // 6 bits reserved + lengthSizeMinusOne (3 => 4-byte NAL lengths)
            o.Add(0xE1);           // 3 bits reserved + numOfSPS (1)
            o.Add((byte)((sps.Length >> 8) & 0xFF));
            o.Add((byte)(sps.Length & 0xFF));
            o.AddRange(sps);
            o.Add(0x01);           // numOfPPS
            o.Add((byte)((pps.Length >> 8) & 0xFF));
            o.Add((byte)(pps.Length & 0xFF));
            o.AddRange(pps);
            return o.ToArray();
        }

        /// <summary>
        /// A known 1920x1080 H.264 stream. The SPS/PPS are valid High-profile 1080p parameter
        /// sets. The IDR access unit's slice bytes are deterministic filler: this stream exercises
        /// the receiver's decrypt + Annex-B reframing byte-for-byte (see SyntheticSender), while
        /// pixel-accurate decoding is validated separately by the WPF app's Media Foundation path.
        /// </summary>
        public static H264TestStream Default1080p(int frameCount = 3)
        {
            // High@4.0 SPS for 1920x1080, PPS. Includes emulation-prevention bytes as on the wire.
            byte[] sps =
            {
                0x67, 0x64, 0x00, 0x28, 0xAC, 0xD9, 0x40, 0x78, 0x02, 0x27, 0xE5, 0x84,
                0x00, 0x00, 0x03, 0x00, 0x04, 0x00, 0x00, 0x03, 0x00, 0xF0, 0x3C, 0x60, 0xC9, 0x20
            };
            byte[] pps = { 0x68, 0xEB, 0xE3, 0xCB, 0x22, 0xC0 };

            var frames = new List<byte[]>();
            for (int f = 0; f < frameCount; f++)
            {
                // NAL: IDR slice header byte 0x65 (nal_ref_idc=3, nal_unit_type=5) + filler.
                // Sized so that (4-byte length prefix + NAL) is a multiple of 16.
                int nalPayload = 512 - 1; // NAL = 1 header byte + 511 filler = 512 bytes
                var nal = new byte[1 + nalPayload];
                nal[0] = 0x65;
                for (int i = 0; i < nalPayload; i++) nal[1 + i] = (byte)((i + f) & 0xFF);

                var avcc = new byte[4 + nal.Length]; // 4 + 512 = 516 -> pad to 528 (mult of 16)
                avcc[0] = (byte)((nal.Length >> 24) & 0xFF);
                avcc[1] = (byte)((nal.Length >> 16) & 0xFF);
                avcc[2] = (byte)((nal.Length >> 8) & 0xFF);
                avcc[3] = (byte)(nal.Length & 0xFF);
                Array.Copy(nal, 0, avcc, 4, nal.Length);

                int padded = ((avcc.Length + 15) / 16) * 16;
                if (padded != avcc.Length)
                {
                    // Extend the NAL with trailing bytes and rewrite the length prefix so the
                    // packet stays a valid single-NAL AVCC unit that is a multiple of 16 bytes.
                    int newNalLen = padded - 4;
                    var grown = new byte[padded];
                    grown[0] = (byte)((newNalLen >> 24) & 0xFF);
                    grown[1] = (byte)((newNalLen >> 16) & 0xFF);
                    grown[2] = (byte)((newNalLen >> 8) & 0xFF);
                    grown[3] = (byte)(newNalLen & 0xFF);
                    grown[4] = 0x65;
                    for (int i = 0; i < newNalLen - 1; i++) grown[5 + i] = (byte)((i + f) & 0xFF);
                    avcc = grown;
                }
                frames.Add(avcc);
            }

            return new H264TestStream(sps, pps, frames);
        }

        /// <summary>The Annex-B (00 00 00 01 start-code) form of a single AVCC access unit's NAL.</summary>
        public static byte[] AvccToAnnexBNal(byte[] avcc)
        {
            int nalLen = (avcc[0] << 24) | (avcc[1] << 16) | (avcc[2] << 8) | avcc[3];
            var outp = new byte[4 + nalLen];
            outp[0] = 0; outp[1] = 0; outp[2] = 0; outp[3] = 1;
            Array.Copy(avcc, 4, outp, 4, nalLen);
            return outp;
        }
    }
}
