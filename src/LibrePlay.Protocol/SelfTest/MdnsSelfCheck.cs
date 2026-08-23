using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Makaretu.Dns;

namespace AirPlay.SelfTest
{
    public sealed class MdnsSelfCheckResult
    {
        public bool ServiceFound { get; set; }
        public bool PortMatches { get; set; }
        public bool RequiredTxtKeysPresent { get; set; }
        public string InstanceName { get; set; }
        public ushort ExpectedPort { get; set; }
        public ushort ObservedPort { get; set; }
        public List<string> MissingTxtKeys { get; } = new List<string>();
        public string Detail { get; set; }

        public bool Passed => ServiceFound && PortMatches && RequiredTxtKeysPresent;
    }

    /// <summary>
    /// Queries the *local* machine over mDNS for the AirPlay service that was just advertised and
    /// asserts the returned record matches what iOS expects: service type _airplay._tcp, the
    /// advertised SRV port, and the required TXT keys (deviceid, features, flags, model, pk, srcvers).
    /// </summary>
    public static class MdnsSelfCheck
    {
        public static readonly string[] RequiredTxtKeys = { "deviceid", "features", "flags", "model", "pk", "srcvers" };

        public static async Task<MdnsSelfCheckResult> RunAsync(
            string expectedInstance, ushort expectedPort, TimeSpan timeout, CancellationToken ct)
        {
            var result = new MdnsSelfCheckResult { InstanceName = expectedInstance, ExpectedPort = expectedPort };

            using var mdns = new MulticastService();
            using var sd = new ServiceDiscovery(mdns);

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            SRVRecord srv = null;
            TXTRecord txt = null;

            void Harvest(Message msg)
            {
                foreach (var rec in msg.Answers.Concat(msg.AdditionalRecords))
                {
                    var name = rec.Name?.ToString() ?? string.Empty;
                    if (!name.Contains(expectedInstance, StringComparison.OrdinalIgnoreCase)) continue;
                    if (rec is SRVRecord sr) srv = sr;
                    if (rec is TXTRecord tr) txt = tr;
                }
                if (srv != null && txt != null) tcs.TrySetResult(true);
            }

            sd.ServiceInstanceDiscovered += (s, e) => Harvest(e.Message);
            mdns.AnswerReceived += (s, e) => Harvest(e.Message);

            mdns.Start();
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(timeout);

                var pump = Task.Run(async () =>
                {
                    while (!cts.IsCancellationRequested && !tcs.Task.IsCompleted)
                    {
                        try { sd.QueryServiceInstances(new DomainName("_airplay._tcp")); } catch { }
                        try { await Task.Delay(400, cts.Token).ConfigureAwait(false); } catch { }
                    }
                }, cts.Token);

                await Task.WhenAny(tcs.Task, Task.Delay(timeout, ct)).ConfigureAwait(false);
            }
            finally
            {
                mdns.Stop();
            }

            if (srv == null)
            {
                result.Detail = "SRV record for the AirPlay instance was not observed via local mDNS.";
                return result;
            }

            result.ServiceFound = true;
            result.ObservedPort = srv.Port;
            result.PortMatches = srv.Port == expectedPort;

            var presentKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (txt != null)
            {
                foreach (var s in txt.Strings)
                {
                    var idx = s.IndexOf('=');
                    presentKeys.Add(idx >= 0 ? s.Substring(0, idx) : s);
                }
            }
            foreach (var key in RequiredTxtKeys)
            {
                if (!presentKeys.Contains(key)) result.MissingTxtKeys.Add(key);
            }
            result.RequiredTxtKeysPresent = result.MissingTxtKeys.Count == 0;
            result.Detail = $"SRV port={srv.Port}; TXT keys=[{string.Join(",", presentKeys)}]";
            return result;
        }
    }
}
