using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using SharpGen.Runtime;
using Vortice.MediaFoundation;

namespace LibrePlay.App.Video
{
    /// <summary>
    /// Genuine end-to-end decode verification with no iPhone: encode real 1280x720 H.264 with
    /// Windows' own H.264 encoder MFT (Annex-B, in-band SPS/PPS — the same form the AirPlay
    /// receiver produces), feed the encoded access units through the exact same
    /// <see cref="MfH264Decoder"/> the app uses, and assert decoded frames come out with the
    /// right geometry and non-trivial pixel content.
    /// </summary>
    public static class DecodeSelfTest
    {
        private static readonly Guid CLSID_MSH264Encoder = new("6CA50344-051A-4DED-9779-A43305165E35");
        private static readonly Guid IID_IMFTransform = new("BF94C121-5B05-4E6F-8000-BA598961414D");

        private static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
        private static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        private static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
        private static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00AA00389B71");
        private static readonly Guid MFVideoFormat_NV12 = new("3231564E-0000-0010-8000-00AA00389B71");
        private static readonly Guid MF_MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
        private static readonly Guid MF_MT_FRAME_RATE = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
        private static readonly Guid MF_MT_INTERLACE_MODE = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
        private static readonly Guid MF_MT_AVG_BITRATE = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");

        private const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);
        private const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);

        [DllImport("ole32.dll")]
        private static extern int CoCreateInstance(ref Guid rclsid, IntPtr pUnkOuter, uint dwClsContext, ref Guid riid, out IntPtr ppv);

        private const int W = 1280, H = 720, FRAMES = 30;

        public static bool Run(out string summary)
        {
            try
            {
                // 1) Encode FRAMES moving-gradient NV12 frames to H.264 Annex-B.
                var encoded = Encode();
                if (encoded.Count == 0) { summary = "encoder produced no output"; return false; }

                // 2) Decode through the app's real decoder.
                int presented = 0, lastW = 0, lastH = 0;
                bool nonTrivial = false;
                double lastLatency = 0;
                long framesDecoded;
                // Include the GPU converter so the shared-device zero-copy convert path (what the
                // real pipeline uses) is exercised, not just software decode + CPU convert.
                using (var gpu = new GpuNv12Converter())
                using (var dec = new MfH264Decoder(W, H, gpu.Available ? gpu : null))
                {
                    dec.FrameDecoded += (bgra, w, h, lat) =>
                    {
                        Interlocked.Increment(ref presented);
                        lastW = w; lastH = h; lastLatency = lat;
                        if (!nonTrivial)
                        {
                            int a = bgra[0], b = bgra[(h / 2) * w * 4 + (w / 2) * 4];
                            if (a != b) nonTrivial = true;
                        }
                    };
                    // Feed at ~roughly real time so present-latest actually renders frames
                    // (an instant burst would correctly be dropped down to the freshest frame).
                    foreach (var au in encoded) { dec.Enqueue(au); Thread.Sleep(15); }
                    Thread.Sleep(300);
                    framesDecoded = dec.FramesDecoded;
                }

                bool ok = framesDecoded >= FRAMES / 2 && presented >= 1 && lastW == W && lastH == H && nonTrivial;
                summary = $"encoded {encoded.Count} AUs → decoder produced {framesDecoded} frames, presented {presented} " +
                          $"at {lastW}x{lastH}, non-trivial pixels={nonTrivial}, decode latency {lastLatency:F1} ms " +
                          "(real H.264 through the app's actual decode path; present-latest drops stale frames)";
                return ok;
            }
            catch (Exception ex)
            {
                summary = "decode self-test threw: " + ex.Message;
                return false;
            }
        }

        internal static List<byte[]> EncodeSampleAus() => Encode();

        private static List<byte[]> Encode()
        {
            var clsid = CLSID_MSH264Encoder;
            var iid = IID_IMFTransform;
            CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iid, out IntPtr ptr);
            if (ptr == IntPtr.Zero) throw new InvalidOperationException("H.264 encoder MFT unavailable");
            using var enc = new IMFTransform(ptr);

            // Encoders require the OUTPUT type first.
            using (var outT = MediaFactory.MFCreateMediaType())
            {
                outT.Set(MF_MT_MAJOR_TYPE, MFMediaType_Video);
                outT.Set(MF_MT_SUBTYPE, MFVideoFormat_H264);
                outT.Set(MF_MT_FRAME_SIZE, ((ulong)W << 32) | H);
                outT.Set(MF_MT_FRAME_RATE, ((ulong)30 << 32) | 1);
                outT.Set(MF_MT_INTERLACE_MODE, 2u);
                outT.Set(MF_MT_AVG_BITRATE, 2_000_000u);
                enc.SetOutputType(0, outT, 0);
            }
            using (var inT = MediaFactory.MFCreateMediaType())
            {
                inT.Set(MF_MT_MAJOR_TYPE, MFMediaType_Video);
                inT.Set(MF_MT_SUBTYPE, MFVideoFormat_NV12);
                inT.Set(MF_MT_FRAME_SIZE, ((ulong)W << 32) | H);
                inT.Set(MF_MT_FRAME_RATE, ((ulong)30 << 32) | 1);
                inT.Set(MF_MT_INTERLACE_MODE, 2u);
                enc.SetInputType(0, inT, 0);
            }

            enc.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
            enc.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);

            var outInfo = enc.GetOutputStreamInfo(0);
            bool provides = (outInfo.Flags & 0x100) != 0;

            var results = new List<byte[]>();
            int nv12Len = W * H * 3 / 2;
            var frame = new byte[nv12Len];

            for (int i = 0; i < FRAMES; i++)
            {
                // moving diagonal gradient (Y), fixed chroma
                for (int y = 0; y < H; y++)
                    for (int x = 0; x < W; x++)
                        frame[y * W + x] = (byte)((x + y + i * 8) & 0xFF);
                for (int c = W * H; c < nv12Len; c++) frame[c] = 128;

                using var buf = MediaFactory.MFCreateMemoryBuffer(nv12Len);
                buf.Lock(out IntPtr dst, out _, out _);
                Marshal.Copy(frame, 0, dst, nv12Len);
                buf.Unlock();
                buf.CurrentLength = nv12Len;

                using var sample = MediaFactory.MFCreateSample();
                sample.AddBuffer(buf);
                sample.SampleTime = i * 333333L;
                sample.SampleDuration = 333333L;

                enc.ProcessInput(0, sample, 0);
                DrainEncoder(enc, provides, outInfo, results);
            }
            enc.ProcessMessage(TMessageType.MessageCommandDrain, UIntPtr.Zero);
            DrainEncoder(enc, provides, outInfo, results);
            return results;
        }

        private static void DrainEncoder(IMFTransform enc, bool provides, OutputStreamInfo info, List<byte[]> results)
        {
            while (true)
            {
                IMFSample ours = null;
                IMFMediaBuffer ourBuf = null;
                if (!provides)
                {
                    int cb = info.Size > 0 ? info.Size : W * H;
                    ourBuf = MediaFactory.MFCreateMemoryBuffer(cb);
                    ours = MediaFactory.MFCreateSample();
                    ours.AddBuffer(ourBuf);
                }
                var db = new OutputDataBuffer { StreamID = 0, Sample = ours, Status = 0, Events = null };
                Result r = enc.ProcessOutput(ProcessOutputFlags.None, 1, ref db, out _);
                if (r.Code == MF_E_TRANSFORM_NEED_MORE_INPUT) { db.Events?.Dispose(); ours?.Dispose(); ourBuf?.Dispose(); return; }
                if (r.Code == MF_E_TRANSFORM_STREAM_CHANGE) { db.Events?.Dispose(); ours?.Dispose(); ourBuf?.Dispose(); continue; }
                if (r.Failure) { db.Events?.Dispose(); ours?.Dispose(); ourBuf?.Dispose(); return; }

                var s = db.Sample;
                using (var cb2 = s.ConvertToContiguousBuffer())
                {
                    cb2.Lock(out IntPtr data, out _, out int len);
                    var au = new byte[len];
                    Marshal.Copy(data, au, 0, len);
                    cb2.Unlock();
                    results.Add(au);
                }
                db.Events?.Dispose();
                if (provides) s.Dispose(); else { ours?.Dispose(); ourBuf?.Dispose(); }
            }
        }
    }
}
