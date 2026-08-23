using System;

namespace LibrePlay.App.Video
{
    /// <summary>
    /// Headless proof the GPU video-processor path produces correct pixels: build known NV12
    /// inputs, convert on the GPU, read the BGRA back and assert. A neutral frame (Y=U=V=128)
    /// must come out mid-grey; a Y gradient must produce varying, monotonic output.
    /// </summary>
    public static class GpuConvertSelfTest
    {
        public static bool Run(out string summary)
        {
            const int W = 256, H = 128, stride = 256;
            using var gpu = new GpuNv12Converter();
            if (!gpu.Available) { summary = "GPU converter unavailable: " + gpu.InitError; return false; }

            var bgra = new byte[W * H * 4];

            // 1) Neutral grey: Y=128, chroma=128 → ~mid grey.
            var nv12 = MakeNv12(W, H, stride, yFunc: (x, y) => 128);
            if (!ConvertPinned(gpu, nv12, W, H, stride, bgra)) { summary = "GPU convert returned false"; return false; }
            int gp = ((H / 2) * W + (W / 2)) * 4;
            int gb = bgra[gp], gg = bgra[gp + 1], gr = bgra[gp + 2];
            bool greyOk = Near(gr, 128, 24) && Near(gg, 128, 24) && Near(gb, 128, 24);

            // 2) Horizontal Y gradient → brightness must increase left→right.
            nv12 = MakeNv12(W, H, stride, yFunc: (x, y) => (byte)x);
            if (!ConvertPinned(gpu, nv12, W, H, stride, bgra)) { summary = "GPU convert (gradient) returned false"; return false; }
            int leftLuma = Luma(bgra, 8, H / 2, W);
            int rightLuma = Luma(bgra, W - 8, H / 2, W);
            bool gradientOk = rightLuma > leftLuma + 40;

            bool ok = greyOk && gradientOk;
            summary = $"GPU video-processor convert: grey→({gr},{gg},{gb}) ok={greyOk}, " +
                      $"gradient left={leftLuma} right={rightLuma} ok={gradientOk}";
            return ok;
        }

        private static unsafe bool ConvertPinned(GpuNv12Converter gpu, byte[] nv12, int w, int h, int stride, byte[] dst)
        {
            fixed (byte* p = nv12)
                return gpu.Convert((IntPtr)p, nv12.Length, w, h, stride, w, h, dst);
        }

        private static byte[] MakeNv12(int w, int h, int stride, Func<int, int, byte> yFunc)
        {
            var buf = new byte[stride * h * 3 / 2];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    buf[y * stride + x] = yFunc(x, y);
            for (int i = stride * h; i < buf.Length; i++) buf[i] = 128; // neutral chroma
            return buf;
        }

        private static int Luma(byte[] bgra, int x, int y, int w)
        {
            int i = (y * w + x) * 4;
            return (bgra[i] + bgra[i + 1] + bgra[i + 2]) / 3;
        }

        private static bool Near(int a, int b, int tol) => Math.Abs(a - b) <= tol;
    }
}
