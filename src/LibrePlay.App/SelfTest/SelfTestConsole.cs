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

            bool ok = report.Passed && decodeOk;
            Console.WriteLine("======================================================================");
            Console.WriteLine($" OVERALL: {(ok ? "PASS" : "FAIL")}");
            Console.WriteLine("======================================================================");
            return ok ? 0 : 1;
        }
    }
}
