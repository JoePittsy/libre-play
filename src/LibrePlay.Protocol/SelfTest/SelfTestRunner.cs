using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AirPlay.Models;
using AirPlay.Models.Configs;

namespace AirPlay.SelfTest
{
    public sealed class SelfTestStep
    {
        public string Name { get; set; }
        public bool Passed { get; set; }
        public string Detail { get; set; }
        public double Milliseconds { get; set; }
    }

    public sealed class SelfTestReport
    {
        public List<SelfTestStep> Steps { get; } = new List<SelfTestStep>();
        public bool Passed => Steps.All(s => s.Passed);
        public double ProtocolPathLatencyMs { get; set; }
        public int FramesReceived { get; set; }

        public void Add(string name, bool passed, string detail, double ms = 0)
            => Steps.Add(new SelfTestStep { Name = name, Passed = passed, Detail = detail, Milliseconds = ms });
    }

    /// <summary>
    /// End-to-end self test with no external hardware: FairPlay known-answer vectors, a live
    /// pairing → fp-setup → RTSP SETUP → encrypted-H.264 round trip driven by the synthetic
    /// sender against a real in-process receiver, and an mDNS advertise/query self-check.
    /// </summary>
    public static class SelfTestRunner
    {
        public static async Task<SelfTestReport> RunAsync(
            ushort rtspPort = 47000, ushort dataPort = 47100, bool includeMdns = true,
            CancellationToken ct = default)
        {
            var report = new SelfTestReport();

            // ---- 1. FairPlay KAT ---------------------------------------------------------
            var sw = Stopwatch.StartNew();
            bool katOk = true;
            string katDetail;
            try
            {
                var omg = new OmgHax();
                int matched = 0;
                foreach (var (keyMsgHex, eKeyB64, expectedHex) in FairPlayVectors.All)
                {
                    var keyOut = new byte[16];
                    omg.DecryptAesKey(Convert.FromHexString(keyMsgHex), Convert.FromBase64String(eKeyB64), keyOut);
                    if (Convert.ToHexString(keyOut).Equals(expectedHex, StringComparison.OrdinalIgnoreCase)) matched++;
                }
                katOk = matched == FairPlayVectors.All.Length;
                katDetail = $"{matched}/{FairPlayVectors.All.Length} FairPlay vectors matched";
            }
            catch (Exception ex)
            {
                katOk = false;
                katDetail = "FairPlay KAT threw: " + ex.Message;
            }
            report.Add("FairPlay decryption (known-answer)", katOk, katDetail, sw.Elapsed.TotalMilliseconds);

            // ---- 2. Live pairing → SETUP → encrypted H.264 -------------------------------
            var config = new AirPlayReceiverConfig
            {
                Instance = "libreplay-selftest",
                AirTunesPort = rtspPort,
                AirPlayPort = dataPort,
                DeviceMacAddress = "11:22:33:44:55:66",
            };

            var receiver = new AirPlayReceiver(config);
            var received = new List<H264Data>();
            var firstFrameSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            long streamStartTicks = 0;
            double firstFrameLatencyMs = 0;

            receiver.OnH264DataReceived += (s, data) =>
            {
                lock (received)
                {
                    received.Add(data);
                    if (received.Count == 1 && streamStartTicks != 0)
                        firstFrameLatencyMs = (Stopwatch.GetTimestamp() - streamStartTicks) * 1000.0 / Stopwatch.Frequency;
                }
                firstFrameSignal.TrySetResult(true);
            };

            using var receiverCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            await receiver.StartListeners(receiverCts.Token).ConfigureAwait(false);
            await Task.Delay(200, ct).ConfigureAwait(false); // let the TCP listener bind

            var clip = H264TestStream.Default1080p(frameCount: 3);
            bool pairingOk = true;
            string pairingDetail = "";
            var pairSw = Stopwatch.StartNew();
            try
            {
                // Use the first FairPlay KAT vector as this session's FairPlay material.
                var v = FairPlayVectors.All[0];
                var keyMsg = Convert.FromHexString(v.KeyMsgHex);
                var ekey = Convert.FromBase64String(v.EKeyB64);
                var eiv = new byte[16];

                using var sender = new SyntheticSender("127.0.0.1", rtspPort, dataPort, keyMsg, ekey, eiv);
                await sender.ConnectAsync(ct).ConfigureAwait(false);

                await sender.PairSetupAsync(ct).ConfigureAwait(false);
                report.Add("pair-setup", true, "received 32-byte receiver public key", pairSw.Elapsed.TotalMilliseconds);

                var pvSw = Stopwatch.StartNew();
                await sender.PairVerifyAsync(ct).ConfigureAwait(false);
                report.Add("pair-verify (Ed25519 + X25519)", true, "ECDH established, signature accepted", pvSw.Elapsed.TotalMilliseconds);

                var fpSw = Stopwatch.StartNew();
                await sender.FpSetupAsync(ct).ConfigureAwait(false);
                report.Add("fp-setup (FairPlay)", true, "142-byte + 32-byte replies received", fpSw.Elapsed.TotalMilliseconds);

                var suSw = Stopwatch.StartNew();
                await sender.SetupMirroringAsync(ct).ConfigureAwait(false);
                report.Add("RTSP SETUP (mirroring, type 110)", true, "both SETUP responses 200 OK", suSw.Elapsed.TotalMilliseconds);

                streamStartTicks = Stopwatch.GetTimestamp();
                await sender.StreamH264Async(clip, ct).ConfigureAwait(false);

                await Task.WhenAny(firstFrameSignal.Task, Task.Delay(3000, ct)).ConfigureAwait(false);
                await Task.Delay(300, ct).ConfigureAwait(false); // allow remaining frames to arrive
            }
            catch (Exception ex)
            {
                pairingOk = false;
                pairingDetail = ex.GetType().Name + ": " + ex.Message;
                report.Add("live pairing/stream", false, pairingDetail, pairSw.Elapsed.TotalMilliseconds);
            }

            // ---- 3. Assert the decrypted / reframed H.264 ---------------------------------
            H264Data[] frames;
            lock (received) frames = received.ToArray();
            report.FramesReceived = frames.Length;
            report.ProtocolPathLatencyMs = firstFrameLatencyMs;

            bool streamOk = pairingOk && frames.Length >= 1;
            string streamDetail;
            if (frames.Length >= 1)
            {
                var f = frames[0];
                bool idr = f.FrameType == 5;
                bool startCode = f.Data.Length >= 4 && f.Data[0] == 0 && f.Data[1] == 0 && f.Data[2] == 0 && f.Data[3] == 1;
                bool containsSps = ContainsSubsequence(f.Data, clip.Sps);
                bool containsPps = ContainsSubsequence(f.Data, clip.Pps);
                streamOk = streamOk && idr && startCode && containsSps && containsPps;
                streamDetail = $"{frames.Length} frame(s); first: IDR={idr}, startCode={startCode}, SPS={containsSps}, PPS={containsPps}, " +
                               $"protocol-path latency={firstFrameLatencyMs:F1}ms";
            }
            else
            {
                streamOk = false;
                streamDetail = pairingOk ? "no H.264 frames were decrypted/reframed by the receiver" : pairingDetail;
            }
            report.Add("Encrypted H.264 decrypt + Annex-B reframe", streamOk, streamDetail, firstFrameLatencyMs);

            receiverCts.Cancel();

            // ---- 4. mDNS advertise + self-check ------------------------------------------
            if (includeMdns)
            {
                var mSw = Stopwatch.StartNew();
                try
                {
                    await receiver.StartMdnsAsync().ConfigureAwait(false);
                    await Task.Delay(500, ct).ConfigureAwait(false);
                    var mres = await MdnsSelfCheck.RunAsync(config.Instance, config.AirPlayPort,
                        TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
                    report.Add("mDNS advertise + self-check", mres.Passed,
                        mres.Passed ? mres.Detail
                                    : $"{mres.Detail} (found={mres.ServiceFound}, portMatch={mres.PortMatches}, missingTxt=[{string.Join(",", mres.MissingTxtKeys)}])",
                        mSw.Elapsed.TotalMilliseconds);
                }
                catch (Exception ex)
                {
                    report.Add("mDNS advertise + self-check", false, ex.GetType().Name + ": " + ex.Message, mSw.Elapsed.TotalMilliseconds);
                }
                finally
                {
                    receiver.StopMdns();
                }
            }

            return report;
        }

        private static bool ContainsSubsequence(byte[] haystack, byte[] needle)
        {
            if (needle.Length == 0 || haystack.Length < needle.Length) return false;
            for (int i = 0; i <= haystack.Length - needle.Length; i++)
            {
                int j = 0;
                while (j < needle.Length && haystack[i + j] == needle[j]) j++;
                if (j == needle.Length) return true;
            }
            return false;
        }
    }
}
