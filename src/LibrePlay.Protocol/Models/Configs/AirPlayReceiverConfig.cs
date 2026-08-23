using System;
using System.Collections.Generic;
using System.Text;

namespace AirPlay.Models.Configs
{
    public class AirPlayReceiverConfig
    {
        public string Instance { get; set; }
        public ushort AirTunesPort { get; set; }
        public ushort AirPlayPort { get; set; }
        public string DeviceMacAddress { get; set; }

        /// <summary>Display size advertised to iOS in /info (the "resolution we support" hint iOS
        /// mirrors toward — it may still scale to the device's own aspect). Default 1080p.</summary>
        public int DisplayWidth { get; set; } = 1920;
        public int DisplayHeight { get; set; } = 1080;
    }
}
