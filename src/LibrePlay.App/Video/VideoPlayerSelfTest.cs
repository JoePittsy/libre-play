using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Vortice.MediaFoundation;

namespace LibrePlay.App.Video
{
    /// <summary>
    /// Headless proof of the AirPlay-video URL player: write a short real H.264 MP4 to a temp
    /// file with the MF SinkWriter, then play it back through the app's AirPlayVideoPlayer (the
    /// same code the AirPlay-video path uses) and assert it decodes frames of the right size with
    /// non-trivial pixels. This exercises open-URL → decode → present without a phone.
    /// </summary>
    public static class VideoPlayerSelfTest
    {
        private static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
        private static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        private static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
        private static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00AA00389B71");
        private static readonly Guid MFVideoFormat_NV12 = new("3231564E-0000-0010-8000-00AA00389B71");
        private static readonly Guid MF_MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
        private static readonly Guid MF_MT_FRAME_RATE = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
        private static readonly Guid MF_MT_PIXEL_ASPECT_RATIO = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
        private static readonly Guid MF_MT_INTERLACE_MODE = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
        private static readonly Guid MF_MT_AVG_BITRATE = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");

        private const int W = 640, H = 360, FRAMES = 30;

        public static bool Run(out string summary)
        {
            string path = Path.Combine(Path.GetTempPath(), "libreplay-selftest-clip.mp4");
            try
            {
                MediaFactory.MFStartup(true);
                WriteMp4(path);
                if (!File.Exists(path) || new FileInfo(path).Length < 1000)
                {
                    summary = "MP4 encode produced no/insufficient output";
                    return false;
                }

                int frames = 0, lastW = 0, lastH = 0; bool nonTrivial = false;
                using (var done = new ManualResetEventSlim())
                {
                    var player = new AirPlayVideoPlayer((bgra, w, h) =>
                    {
                        Interlocked.Increment(ref frames);
                        lastW = w; lastH = h;
                        if (!nonTrivial && bgra.Length >= (h / 2) * w * 4 + (w / 2) * 4 + 3)
                        {
                            int a = bgra[0], b = bgra[(h / 2) * w * 4 + (w / 2) * 4];
                            if (a != b) nonTrivial = true;
                        }
                        if (frames >= 10) done.Set();
                    });
                    player.Start(new Uri(path).AbsoluteUri, 0);
                    done.Wait(TimeSpan.FromSeconds(10));
                    player.Stop();
                }

                bool ok = frames >= 5 && lastW == W && lastH == H && nonTrivial;
                summary = $"wrote {new FileInfo(path).Length / 1024}KB MP4, played {frames} frames at {lastW}x{lastH}, " +
                          $"non-trivial pixels={nonTrivial} (open-URL → decode → present through AirPlayVideoPlayer)";
                return ok;
            }
            catch (Exception ex)
            {
                summary = "video-player self-test threw: " + ex.Message;
                return false;
            }
            finally
            {
                try { File.Delete(path); } catch { }
            }
        }

        private static void WriteMp4(string path)
        {
            try { File.Delete(path); } catch { }

            using var writer = MediaFactory.MFCreateSinkWriterFromURL(path, null, null);

            using (var outType = MediaFactory.MFCreateMediaType())
            {
                outType.Set(MF_MT_MAJOR_TYPE, MFMediaType_Video);
                outType.Set(MF_MT_SUBTYPE, MFVideoFormat_H264);
                outType.Set(MF_MT_AVG_BITRATE, 1_500_000u);
                outType.Set(MF_MT_INTERLACE_MODE, 2u);
                outType.Set(MF_MT_FRAME_SIZE, ((ulong)W << 32) | H);
                outType.Set(MF_MT_FRAME_RATE, ((ulong)30 << 32) | 1);
                outType.Set(MF_MT_PIXEL_ASPECT_RATIO, ((ulong)1 << 32) | 1);
                writer.AddStream(outType);
            }
            using (var inType = MediaFactory.MFCreateMediaType())
            {
                inType.Set(MF_MT_MAJOR_TYPE, MFMediaType_Video);
                inType.Set(MF_MT_SUBTYPE, MFVideoFormat_NV12);
                inType.Set(MF_MT_INTERLACE_MODE, 2u);
                inType.Set(MF_MT_FRAME_SIZE, ((ulong)W << 32) | H);
                inType.Set(MF_MT_FRAME_RATE, ((ulong)30 << 32) | 1);
                inType.Set(MF_MT_PIXEL_ASPECT_RATIO, ((ulong)1 << 32) | 1);
                writer.SetInputMediaType(0, inType, null);
            }

            writer.BeginWriting();

            int nv12Len = W * H * 3 / 2;
            var frame = new byte[nv12Len];
            long dur = 10_000_000L / 30; // 100ns per frame @30fps
            for (int i = 0; i < FRAMES; i++)
            {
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
                sample.SampleTime = i * dur;
                sample.SampleDuration = dur;
                writer.WriteSample(0, sample);
            }
            writer.Finalize();
        }
    }
}
