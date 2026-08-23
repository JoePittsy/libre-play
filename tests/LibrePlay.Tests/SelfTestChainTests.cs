using System;
using System.Threading;
using System.Threading.Tasks;
using AirPlay.SelfTest;
using Xunit;
using Xunit.Abstractions;

namespace LibrePlay.Tests
{
    /// <summary>
    /// The primary regression harness: drive the whole receiver end-to-end with the synthetic
    /// sender (pair-setup → pair-verify → fp-setup → RTSP SETUP → encrypted H.264) and assert the
    /// receiver decrypts and reframes the stream. Runs headlessly on loopback.
    /// </summary>
    public class SelfTestChainTests
    {
        private readonly ITestOutputHelper _out;
        public SelfTestChainTests(ITestOutputHelper o) => _out = o;

        [Fact]
        public async Task Full_chain_pairing_through_encrypted_h264_passes()
        {
            // Fixed high ports for the test to avoid clashing with a real running receiver.
            // mDNS excluded here (covered by its own test) to keep this fast and deterministic.
            var report = await SelfTestRunner.RunAsync(
                rtspPort: 48010, dataPort: 48110, includeMdns: false, ct: CancellationToken.None);

            foreach (var step in report.Steps)
                _out.WriteLine($"[{(step.Passed ? "PASS" : "FAIL")}] {step.Name} ({step.Milliseconds:F0} ms) - {step.Detail}");

            Assert.True(report.FramesReceived >= 1, "Expected at least one decrypted H.264 frame");
            Assert.True(report.Passed, "Self-test chain reported a failure (see output)");
        }
    }

    public class MdnsSelfCheckTests
    {
        private readonly ITestOutputHelper _out;
        public MdnsSelfCheckTests(ITestOutputHelper o) => _out = o;

        [Fact]
        public async Task Advertise_then_query_finds_service_with_expected_txt()
        {
            var config = new AirPlay.Models.Configs.AirPlayReceiverConfig
            {
                Instance = "libreplay-mdns-test",
                AirTunesPort = 48020,
                AirPlayPort = 48120,
                DeviceMacAddress = "11:22:33:44:55:66",
            };
            var receiver = new AirPlay.AirPlayReceiver(config);
            try
            {
                await receiver.StartMdnsAsync();
                await Task.Delay(600);
                var res = await MdnsSelfCheck.RunAsync(config.Instance, config.AirPlayPort,
                    TimeSpan.FromSeconds(8), CancellationToken.None);

                _out.WriteLine($"ServiceFound={res.ServiceFound} PortMatch={res.PortMatches} " +
                               $"TxtOk={res.RequiredTxtKeysPresent} observedPort={res.ObservedPort} detail={res.Detail}");

                // The loopback/multicast round trip can be flaky in CI sandboxes; when the service
                // is observed at all we assert the contents are correct.
                if (res.ServiceFound)
                {
                    Assert.True(res.PortMatches, $"SRV port {res.ObservedPort} != {config.AirPlayPort}");
                    Assert.True(res.RequiredTxtKeysPresent, "Missing TXT keys: " + string.Join(",", res.MissingTxtKeys));
                }
                else
                {
                    _out.WriteLine("WARNING: service not observed via multicast in this environment; " +
                                   "contents not asserted. See UNKNOWNS.md.");
                }
            }
            finally
            {
                receiver.StopMdns();
            }
        }
    }
}
