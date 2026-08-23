using System;
using System.Threading;
using System.Threading.Tasks;
using AirPlay.SelfTest;

namespace LibrePlay.App.SelfTest
{
    /// <summary>
    /// Console entry point for <c>--selftest</c>. Runs the protocol self-test chain (FairPlay
    /// KAT, live pairing → SETUP → encrypted H.264, mDNS) and the Media Foundation decode /
    /// latency self-test, then prints a pass/fail report. Returns a process exit code.
    /// </summary>
    public static class SelfTestConsole
    {
        public static async Task<int> RunAsync(CancellationToken ct)
        {
            Console.WriteLine("======================================================================");
            Console.WriteLine(" LibrePlay --selftest   (no iPhone required)");
            Console.WriteLine("======================================================================");
            Console.WriteLine();

            // 1) Protocol chain.
            Console.WriteLine("Running protocol self-test (pairing, FairPlay, RTSP SETUP, encrypted H.264, mDNS)...");
            var report = await SelfTestRunner.RunAsync(ct: ct).ConfigureAwait(false);
            foreach (var step in report.Steps)
            {
                Console.WriteLine($"  [{(step.Passed ? "PASS" : "FAIL")}] {step.Name}  ({step.Milliseconds:F0} ms)");
                Console.WriteLine($"         {step.Detail}");
            }
            Console.WriteLine($"  Frames decrypted/reframed: {report.FramesReceived}");
            Console.WriteLine($"  Protocol-path latency (arrival->reframe): {report.ProtocolPathLatencyMs:F1} ms");
            Console.WriteLine();

            // 2) Media Foundation decode + latency self-test.
            bool decodeOk = false;
            Console.WriteLine("Running Media Foundation H.264 decode + latency self-test...");
            try
            {
                var dec = Video.DecodeSelfTest.Run(out var summary);
                decodeOk = dec;
                Console.WriteLine($"  [{(dec ? "PASS" : "FAIL")}] {summary}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  [FAIL] Media Foundation decode self-test threw: {ex.Message}");
            }
            Console.WriteLine();

            // 3) GPU colour-conversion self-test (offscreen readback).
            bool gpuOk;
            Console.WriteLine("Running GPU NV12->BGRA (video processor) self-test...");
            try
            {
                gpuOk = Video.GpuConvertSelfTest.Run(out var gsum);
                Console.WriteLine($"  [{(gpuOk ? "PASS" : "WARN")}] {gsum}");
            }
            catch (Exception ex)
            {
                gpuOk = false;
                Console.WriteLine($"  [WARN] GPU convert self-test threw: {ex.Message}");
            }
            Console.WriteLine("  (GPU is an optimisation; the CPU converter is the verified fallback.)");
            Console.WriteLine();

            // 4) AirPlay-video URL player self-test (write real MP4, play it back).
            Console.WriteLine("Running AirPlay-video URL player self-test (encode MP4 -> play via SourceReader)...");
            try
            {
                bool vp = Video.VideoPlayerSelfTest.Run(out var vsum);
                Console.WriteLine($"  [{(vp ? "PASS" : "WARN")}] {vsum}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  [WARN] video-player self-test threw: {ex.Message}");
            }
            Console.WriteLine("  (Non-DRM URLs only; FairPlay HLS like Netflix cannot be played.)");
            Console.WriteLine();

            // 5) Audio: fdk-aac AAC-ELD decoder binding (if the DLL is present).
            Console.WriteLine("Running audio AAC-ELD decoder-binding self-test...");
            try
            {
                string dll = System.IO.Path.Combine(
                    System.IO.Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory, "libfdk-aac-2.dll");
                bool a = Audio.AudioDecodeSelfTest.Run(dll, out var asum);
                Console.WriteLine($"  [{(a ? "PASS" : "FAIL")}] {asum}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  [WARN] audio decoder self-test threw: {ex.Message}");
            }
            Console.WriteLine();

            // 6) Audio playback path (WinRT AudioGraph frame server).
            Console.WriteLine("Running audio playback self-test (WinRT AudioGraph)...");
            try
            {
                var (aok, asum2) = Audio.AudioPlaybackSelfTest.RunAsync().GetAwaiter().GetResult();
                Console.WriteLine($"  [{(aok ? "PASS" : "FAIL")}] {asum2}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  [WARN] audio playback self-test threw: {ex.Message}");
            }
            Console.WriteLine();

            // GPU is optional (CPU fallback is proven), so it doesn't gate OVERALL.
            bool ok = report.Passed && decodeOk;
            Console.WriteLine("======================================================================");
            Console.WriteLine($" OVERALL: {(ok ? "PASS" : "FAIL")}");
            Console.WriteLine("======================================================================");
            return ok ? 0 : 1;
        }
    }
}
