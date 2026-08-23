using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AirPlay.Crypto;
using AirPlay.Models;
using AirPlay.Models.Enums;
using AirPlay.Services.Implementations;
using AirPlay.Utils;

namespace AirPlay.Listeners
{
    /// <summary>
    /// AirPlay-video ("AirPlay just this video") control server on the AirPlay HTTP port. When a
    /// video goes full screen on the phone, iOS stops mirroring and instead hands us a media URL
    /// via POST /play and drives playback with /rate, /scrub, /stop while polling /playback-info.
    /// We relay these to the host app (IRtspReceiver) which does the actual playback.
    ///
    /// Runs persistently while mirroring is inactive; sessions are resolved per-request from the
    /// Active-Remote header so it does not need a session handed to it up front.
    /// </summary>
    public class StreamingListener : BaseTcpListener
    {
        private readonly IRtspReceiver _receiver;
        private readonly byte[] _expandedPrivateKey;

        public StreamingListener(IRtspReceiver receiver, byte[] expandedPrivateKey, ushort port) : base(port, false)
        {
            _receiver = receiver;
            _expandedPrivateKey = expandedPrivateKey;
        }

        public override async Task OnDataReceivedAsync(Request request, Response response, CancellationToken cancellationToken)
        {
            var sessionId = request.Headers.ContainsKey("Active-Remote") ? request.Headers["Active-Remote"] : "airplay-video";
            var session = await SessionManager.Current.GetSessionAsync(sessionId);
            var (path, query) = SplitPath(request.Path);

            ProtocolDiag.Log($"AirPlay-video {request.Type} {request.Path}");

            try
            {
                if (request.Type == RequestType.GET && "/server-info".Equals(path, StringComparison.OrdinalIgnoreCase))
                {
                    await WriteText(response, ServerInfoXml, "text/x-apple-plist+xml");
                }
                else if (request.Type == RequestType.POST && "/pair-verify".Equals(path, StringComparison.OrdinalIgnoreCase))
                {
                    await HandlePairVerify(request, response, session);
                }
                else if (request.Type == RequestType.POST && "/play".Equals(path, StringComparison.OrdinalIgnoreCase))
                {
                    HandlePlay(request);
                }
                else if ("/playback-info".Equals(path, StringComparison.OrdinalIgnoreCase))
                {
                    var info = _receiver.GetPlaybackInfo();
                    await WriteText(response, PlaybackInfoXml(info), "text/x-apple-plist+xml");
                }
                else if ("/rate".Equals(path, StringComparison.OrdinalIgnoreCase))
                {
                    if (TryGetDouble(query, "value", out double rate)) _receiver.OnSetPlaybackRate(rate);
                }
                else if ("/scrub".Equals(path, StringComparison.OrdinalIgnoreCase))
                {
                    if (request.Type == RequestType.POST)
                    {
                        if (TryGetDouble(query, "position", out double pos)) _receiver.OnScrub(pos);
                    }
                    else
                    {
                        var info = _receiver.GetPlaybackInfo();
                        await WriteText(response,
                            $"duration: {info.DurationSeconds.ToString("F6", CultureInfo.InvariantCulture)}\r\n" +
                            $"position: {info.PositionSeconds.ToString("F6", CultureInfo.InvariantCulture)}\r\n",
                            "text/parameters");
                    }
                }
                else if ("/stop".Equals(path, StringComparison.OrdinalIgnoreCase))
                {
                    _receiver.OnStopVideo();
                }
                else if (request.Type == RequestType.POST && "/reverse".Equals(path, StringComparison.OrdinalIgnoreCase))
                {
                    // Reverse HTTP (event channel) handshake — acknowledge switching protocols.
                    response.StatusCode = StatusCode.OK;
                }
                // Other paths (/getProperty, /setProperty, /action, /feedback) → 200 OK by default.
            }
            catch (Exception ex)
            {
                ProtocolDiag.Log($"AirPlay-video handler error on {path}: {ex.GetType().Name}: {ex.Message}");
                try { response.StatusCode = StatusCode.INTERNALSERVERERROR; } catch { }
            }
        }

        private void HandlePlay(Request request)
        {
            string url = null;
            double startPos = 0;

            // Body is either text/parameters ("Content-Location: <url>\nStart-Position: <f>") or a
            // binary plist with "Content-Location"/"Start-Position" keys.
            if (LooksLikeBinaryPlist(request.Body))
            {
                try
                {
                    var reader = new System.Runtime.Serialization.Plists.BinaryPlistReader();
                    using var mem = new MemoryStream(request.Body);
                    var plist = reader.ReadObject(mem);
                    if (plist.Contains("Content-Location")) url = plist["Content-Location"] as string;
                    if (plist.Contains("Start-Position") && plist["Start-Position"] != null)
                        double.TryParse(plist["Start-Position"].ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out startPos);
                }
                catch { }
            }
            if (url == null)
            {
                var text = Encoding.UTF8.GetString(request.Body ?? Array.Empty<byte>());
                foreach (var line in text.Split('\n'))
                {
                    var idx = line.IndexOf(':');
                    if (idx <= 0) continue;
                    var key = line.Substring(0, idx).Trim();
                    var val = line.Substring(idx + 1).Trim();
                    if (key.Equals("Content-Location", StringComparison.OrdinalIgnoreCase)) url = val;
                    else if (key.Equals("Start-Position", StringComparison.OrdinalIgnoreCase))
                        double.TryParse(val, NumberStyles.Any, CultureInfo.InvariantCulture, out startPos);
                }
            }

            if (!string.IsNullOrWhiteSpace(url))
            {
                ProtocolDiag.Log($"AirPlay-video /play url={url} startPos={startPos}");
                _receiver.OnStartVideo(url, startPos);
            }
            else
            {
                ProtocolDiag.Log("AirPlay-video /play with no Content-Location");
            }
        }

        private async Task HandlePairVerify(Request request, Response response, Session session)
        {
            using var mem = new MemoryStream(request.Body);
            using var reader = new BinaryReader(mem);
            var flag = reader.ReadByte();
            if (flag > 0)
            {
                reader.ReadBytes(3);
                session.EcdhTheirs = reader.ReadBytes(32);
                session.EdTheirs = reader.ReadBytes(32);

                var kp = X25519Crypto.GenerateKeyPair();
                session.EcdhOurs = kp.PublicKey;
                session.EcdhShared = X25519Crypto.CalculateAgreement(kp.PrivateKey, session.EcdhTheirs);

                var cipher = Utilities.InitializeChiper(session.EcdhShared);
                var dataToSign = new byte[64];
                Array.Copy(session.EcdhOurs, 0, dataToSign, 0, 32);
                Array.Copy(session.EcdhTheirs, 0, dataToSign, 32, 32);
                var signature = Ed25519Crypto.Sign(dataToSign, _expandedPrivateKey);
                var enc = cipher.DoFinal(signature);

                var output = new byte[session.EcdhOurs.Length + enc.Length];
                Array.Copy(session.EcdhOurs, 0, output, 0, session.EcdhOurs.Length);
                Array.Copy(enc, 0, output, session.EcdhOurs.Length, enc.Length);
                response.Headers.Add("Content-Type", "application/octet-stream");
                await response.WriteAsync(output, 0, output.Length).ConfigureAwait(false);
            }
            else
            {
                reader.ReadBytes(3);
                var signature = reader.ReadBytes(64);
                var cipher = Utilities.InitializeChiper(session.EcdhShared);
                var sigBuf = cipher.ProcessBytes(new byte[64]);
                sigBuf = cipher.DoFinal(signature);
                var msg = new byte[64];
                Array.Copy(session.EcdhTheirs, 0, msg, 0, 32);
                Array.Copy(session.EcdhOurs, 0, msg, 32, 32);
                session.PairVerified = Ed25519Crypto.Verify(sigBuf, msg, session.EdTheirs);
            }
            await SessionManager.Current.CreateOrUpdateSessionAsync(session.SessionId, session);
        }

        // ---- helpers -----------------------------------------------------------------------

        private static (string path, string query) SplitPath(string full)
        {
            if (string.IsNullOrEmpty(full)) return ("", "");
            int q = full.IndexOf('?');
            return q < 0 ? (full, "") : (full.Substring(0, q), full.Substring(q + 1));
        }

        private static bool TryGetDouble(string query, string key, out double value)
        {
            value = 0;
            foreach (var kv in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var i = kv.IndexOf('=');
                if (i <= 0) continue;
                if (kv.Substring(0, i).Equals(key, StringComparison.OrdinalIgnoreCase))
                    return double.TryParse(kv.Substring(i + 1), NumberStyles.Any, CultureInfo.InvariantCulture, out value);
            }
            return false;
        }

        private static bool LooksLikeBinaryPlist(byte[] b) => b != null && b.Length >= 8 &&
            b[0] == (byte)'b' && b[1] == (byte)'p' && b[2] == (byte)'l' && b[3] == (byte)'i' && b[4] == (byte)'s' && b[5] == (byte)'t';

        private static Task WriteText(Response response, string text, string contentType)
        {
            response.Headers.Add("Content-Type", contentType);
            var bytes = Encoding.UTF8.GetBytes(text);
            return response.WriteAsync(bytes, 0, bytes.Length);
        }

        private static string PlaybackInfoXml(PlaybackInfo info)
        {
            string I(double d) => d.ToString("F6", CultureInfo.InvariantCulture);
            string B(bool b) => b ? "<true/>" : "<false/>";
            return "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
                   "<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n" +
                   "<plist version=\"1.0\"><dict>" +
                   $"<key>duration</key><real>{I(info.DurationSeconds)}</real>" +
                   $"<key>position</key><real>{I(info.PositionSeconds)}</real>" +
                   $"<key>rate</key><real>{I(info.Rate)}</real>" +
                   $"<key>readyToPlay</key>{B(info.ReadyToPlay)}" +
                   $"<key>playbackBufferEmpty</key>{B(!info.ReadyToPlay)}" +
                   "<key>playbackBufferFull</key><false/>" +
                   $"<key>playbackLikelyToKeepUp</key>{B(info.ReadyToPlay && !info.Stalled)}" +
                   "</dict></plist>";
        }

        private const string ServerInfoXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
            "<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n" +
            "<plist version=\"1.0\"><dict>" +
            "<key>deviceid</key><string>A2:1B:9E:44:55:66</string>" +
            "<key>features</key><integer>62199</integer>" +
            "<key>model</key><string>AppleTV5,3</string>" +
            "<key>protovers</key><string>1.0</string>" +
            "<key>srcvers</key><string>220.68</string>" +
            "</dict></plist>";
    }
}
