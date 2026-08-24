using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AirPlay.Listeners;
using AirPlay.Models;
using AirPlay.Models.Configs;
using Makaretu.Dns;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AirPlay
{
    /// <summary>
    /// Top-level AirPlay screen-mirroring receiver: publishes the mDNS/Bonjour service records
    /// that make the device appear in the iPhone's Screen Mirroring list and starts the RTSP
    /// control listener that handles pairing, FairPlay setup and the mirroring session.
    ///
    /// Lifted from SteeBono/airplayreceiver (MIT) and rewritten to drop the audio pipeline,
    /// add adapter-aware advertising for the diagnostics panel, and support stop/restart for
    /// auto-reconnect. See DECISIONS.md.
    /// </summary>
    public class AirPlayReceiver : IRtspReceiver, IAirPlayReceiver
    {
        public event EventHandler<decimal> OnSetVolumeReceived;
        public event EventHandler<H264Data> OnH264DataReceived;
        public event EventHandler<PcmData> OnPCMDataReceived;

        /// <summary>Path to the native fdk-aac library (libfdk-aac-2.dll) for AAC/AAC-ELD audio.</summary>
        public string AacLibraryPath { get; set; }

        // AirPlay-video ("AirPlay just this video") relay to the host app.
        public event Action<string, double> StartVideoRequested;
        public event Action StopVideoRequested;
        public event Action<double> SetRateRequested;
        public event Action<double> ScrubRequested;
        public Func<PlaybackInfo> PlaybackInfoProvider;

        public const string AirPlayType = "_airplay._tcp";
        public const string AirTunesType = "_raop._tcp";

        private readonly ILogger _logger;
        private MulticastService _mdns;
        private ServiceDiscovery _sd;
        private AirTunesListener _airTunesListener;
        private string _instance;
        private readonly ushort _airTunesPort;
        private readonly ushort _airPlayPort;
        private readonly string _deviceId;

        /// <summary>TXT records that were advertised, exposed for the mDNS self-check.</summary>
        public IReadOnlyDictionary<string, string> AirPlayTxtRecords { get; private set; } = new Dictionary<string, string>();
        public string AdvertisedInstanceName => _instance;

        /// <summary>Rename the advertised receiver. Takes effect on the next StartMdnsAsync
        /// (which stops and re-advertises), so callers rename-then-restart.</summary>
        public void SetInstanceName(string name)
        {
            if (!string.IsNullOrWhiteSpace(name)) _instance = name.Trim();
        }

        /// <summary>Change the advertised display size (/info). iOS re-reads /info on the next
        /// connect, so this takes effect on the next mirroring session.</summary>
        public void SetDisplaySize(int width, int height)
        {
            if (width < 320 || height < 320) return;
            // Round to multiples of 16: iOS encodes at (near) the advertised size, and a
            // non-macroblock-aligned width knocks DXVA decoders off their fast path
            // (measured: 500-wide → 45-137ms/frame software-ish decode; 888/1920 → 10-35ms).
            _airTunesListener.DisplayWidth = width & ~15;
            _airTunesListener.DisplayHeight = height & ~15;
        }

        /// <summary>Require a PIN to pair (legacy SRP). Changes the advertised flags, so callers
        /// set it before StartMdnsAsync (or restart mDNS after changing it). DEVICE-UNVERIFIED.</summary>
        public bool PinRequired
        {
            get => _airTunesListener.PinRequired;
            set => _airTunesListener.PinRequired = value;
        }

        /// <summary>Fires with the 4-digit PIN to display when iOS begins a PIN pairing.</summary>
        public event Action<string> PinGenerated
        {
            add => _airTunesListener.PinGenerated += value;
            remove => _airTunesListener.PinGenerated -= value;
        }
        public ushort AirPlayPort => _airPlayPort;
        public ushort AirTunesPort => _airTunesPort;

        /// <summary>True while the mirroring data connection is alive. Distinguishes "the phone
        /// paused frames (static screen)" from "the phone is gone".</summary>
        public bool MirroringClientConnected => _airTunesListener?.MirroringClientConnected == true;

        public AirPlayReceiver(AirPlayReceiverConfig config, ILogger logger = null)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            _logger = logger ?? NullLogger.Instance;

            _airTunesPort = config.AirTunesPort == 0 ? (ushort)5000 : config.AirTunesPort;
            _airPlayPort = config.AirPlayPort == 0 ? (ushort)7000 : config.AirPlayPort;
            _deviceId = string.IsNullOrWhiteSpace(config.DeviceMacAddress) ? "11:22:33:44:55:66" : config.DeviceMacAddress;
            _instance = config.Instance ?? throw new ArgumentNullException(nameof(config.Instance));

            _airTunesListener = new AirTunesListener(this, _airTunesPort, _airPlayPort)
            {
                DisplayWidth = config.DisplayWidth,
                DisplayHeight = config.DisplayHeight,
            };
            _airTunesListener.ClientAddressChanged += a => MirroringClientAddressChanged?.Invoke(a);
        }

        /// <summary>The connected phone's LAN IP, or null when nothing is connected. Used by
        /// the iOS remote-control feature to reach WebDriverAgent on the same device.</summary>
        public System.Net.IPAddress MirroringClientAddress => _airTunesListener?.ClientAddress;
        public event Action<System.Net.IPAddress> MirroringClientAddressChanged;

        public async Task StartListeners(CancellationToken cancellationToken)
        {
            _airTunesListener.AacLibraryPath = AacLibraryPath;
            await _airTunesListener.StartAsync(cancellationToken).ConfigureAwait(false);
            // Persistent AirPlay-video control server on the AirPlay port (yields to mirroring).
            await _airTunesListener.StartVideoControlListenerAsync(cancellationToken).ConfigureAwait(false);
        }

        public Task StartMdnsAsync()
        {
            return StartMdnsAsync(null);
        }

        /// <summary>
        /// Advertise the AirPlay + AirTunes services. When <paramref name="bindAddress"/> is
        /// supplied, only that adapter's addresses are published (diagnostics adapter selection);
        /// otherwise Makaretu publishes on every up interface.
        /// </summary>
        public Task StartMdnsAsync(IPAddress bindAddress)
        {
            var rDeviceId = new Regex("^(([0-9a-fA-F][0-9a-fA-F]):){5}([0-9a-fA-F][0-9a-fA-F])$");
            var mDeviceId = rDeviceId.Match(_deviceId);
            if (!mDeviceId.Success)
            {
                throw new ArgumentException("Device id must be a mac address", _deviceId);
            }

            var deviceIdInstance = string.Join(string.Empty, mDeviceId.Groups[2].Captures) + mDeviceId.Groups[3].Value;

            StopMdns();

            _mdns = new MulticastService();
            _sd = new ServiceDiscovery(_mdns);

            IEnumerable<IPAddress> addresses = null;
            if (bindAddress != null)
            {
                addresses = new[] { bindAddress };
            }

            var airTunes = addresses == null
                ? new ServiceProfile($"{deviceIdInstance}@{_instance}", AirTunesType, _airTunesPort)
                : new ServiceProfile($"{deviceIdInstance}@{_instance}", AirTunesType, _airTunesPort, addresses);
            airTunes.AddProperty("ch", "2");
            airTunes.AddProperty("cn", "2,3");
            airTunes.AddProperty("et", "0,3,5");
            airTunes.AddProperty("md", "0,1,2");
            airTunes.AddProperty("sr", "44100");
            airTunes.AddProperty("ss", "16");
            airTunes.AddProperty("da", "true");
            airTunes.AddProperty("sv", "false");
            // Legacy PIN pairing: pw=true tells iOS a password/PIN is required, so it drives the
            // /pair-pin-start + /pair-setup-pin flow instead of transient pairing. Opt-in.
            if (_airTunesListener.PinRequired) airTunes.AddProperty("pw", "true");
            airTunes.AddProperty("ft", "0x5A7FFFF7,0x1E");
            airTunes.AddProperty("am", "AppleTV5,3");
            airTunes.AddProperty("pk", "29fbb183a58b466e05b9ab667b3c429d18a6b785637333d3f0f3a34baa89f45e");
            airTunes.AddProperty("sf", "0x4");
            airTunes.AddProperty("tp", "UDP");
            airTunes.AddProperty("vn", "65537");
            airTunes.AddProperty("vs", "220.68");
            airTunes.AddProperty("vv", "2");

            var airPlay = addresses == null
                ? new ServiceProfile(_instance, AirPlayType, _airPlayPort)
                : new ServiceProfile(_instance, AirPlayType, _airPlayPort, addresses);
            var txt = new Dictionary<string, string>
            {
                ["deviceid"] = _deviceId,
                ["features"] = "0x5A7FFFF7,0x1E",
                ["flags"] = _airTunesListener.PinRequired ? "0x88" : "0x4",  // +PIN/password bit
                ["model"] = "AppleTV5,3",
                ["pk"] = "29fbb183a58b466e05b9ab667b3c429d18a6b785637333d3f0f3a34baa89f45e",
                ["pi"] = "aa072a95-0318-4ec3-b042-4992495877d3",
                ["srcvers"] = "220.68",
                ["vv"] = "2",
            };
            if (_airTunesListener.PinRequired) txt["pw"] = "true";
            foreach (var kv in txt)
            {
                airPlay.AddProperty(kv.Key, kv.Value);
            }
            AirPlayTxtRecords = txt;

            _sd.Advertise(airTunes);
            _sd.Advertise(airPlay);

            _mdns.Start();

            _logger.LogInformation("mDNS advertising '{Instance}' ({AirPlayType} :{AirPlayPort}, {AirTunesType} :{AirTunesPort})",
                _instance, AirPlayType, _airPlayPort, AirTunesType, _airTunesPort);

            return Task.CompletedTask;
        }

        public void StopMdns()
        {
            try
            {
                // Send mDNS "goodbye" (TTL=0) records so clients drop our name immediately
                // instead of holding it in cache until the TTL lapses.
                try { _sd?.Unadvertise(); } catch { }
                _sd?.Dispose();
                _mdns?.Stop();
                _mdns?.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error stopping mDNS");
            }
            finally
            {
                _sd = null;
                _mdns = null;
            }
        }

        /// <summary>Enumerate usable IPv4 unicast adapters for the diagnostics adapter dropdown.</summary>
        public static IEnumerable<(string Name, IPAddress Address, bool IsVirtual)> GetAdapters()
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                var name = nic.Name + " (" + nic.Description + ")";
                var isVirtual = LooksVirtual(nic.Name) || LooksVirtual(nic.Description);

                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                    {
                        yield return (name, ua.Address, isVirtual);
                    }
                }
            }
        }

        private static bool LooksVirtual(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            s = s.ToLowerInvariant();
            return s.Contains("vpn") || s.Contains("tailscale") || s.Contains("wireguard")
                || s.Contains("virtual") || s.Contains("hyper-v") || s.Contains("vmware")
                || s.Contains("virtualbox") || s.Contains("tap") || s.Contains("tun")
                || s.Contains("zerotier") || s.Contains("hamachi") || s.Contains("openvpn");
        }

        public void OnSetVolume(decimal volume)
        {
            OnSetVolumeReceived?.Invoke(this, volume);
        }

        public void OnData(H264Data data)
        {
            OnH264DataReceived?.Invoke(this, data);
        }

        public void OnPCMData(PcmData data)
        {
            OnPCMDataReceived?.Invoke(this, data);
        }

        public void OnStartVideo(string contentLocation, double startPosition)
            => StartVideoRequested?.Invoke(contentLocation, startPosition);

        public void OnStopVideo() => StopVideoRequested?.Invoke();

        public void OnSetPlaybackRate(double rate) => SetRateRequested?.Invoke(rate);

        public void OnScrub(double positionSeconds) => ScrubRequested?.Invoke(positionSeconds);

        public PlaybackInfo GetPlaybackInfo()
            => PlaybackInfoProvider != null ? PlaybackInfoProvider() : default;
    }
}
