using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Xml.Linq;

namespace LibrePlay.IosControl.Signing
{
    /// <summary>
    /// The parts of a .mobileprovision the app needs for UI and preflight: expiry (7-day
    /// countdown for free accounts), the provisioned device UDIDs (is THIS phone in the
    /// profile?), and the app identifier the re-signed WDA bundle id must match.
    ///
    /// A .mobileprovision is a CMS (PKCS#7) blob wrapping an XML plist; rather than pull
    /// in a CMS decoder we extract the embedded &lt;?xml…&lt;/plist&gt; span — the plist is
    /// stored verbatim inside the signature envelope.
    /// </summary>
    public sealed class MobileProvision
    {
        public string Name { get; set; }
        public string TeamIdentifier { get; set; }
        public string AppIdentifier { get; set; }        // TEAMID.bundle.id (may end .*)
        public DateTime? ExpirationDate { get; set; }
        public List<string> ProvisionedDevices { get; } = new List<string>();

        public bool IsExpired(DateTime utcNow) =>
            ExpirationDate.HasValue && ExpirationDate.Value.ToUniversalTime() <= utcNow;

        public TimeSpan? TimeLeft(DateTime utcNow) =>
            ExpirationDate.HasValue ? ExpirationDate.Value.ToUniversalTime() - utcNow : (TimeSpan?)null;

        public bool ContainsDevice(string udid)
        {
            if (string.IsNullOrEmpty(udid)) return false;
            foreach (var d in ProvisionedDevices)
                if (string.Equals(d, udid, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>The bundle id zsign must stamp: the profile's app id minus the team
        /// prefix. A wildcard profile ("TEAM.*") returns null — any id is fine then.</summary>
        public string RequiredBundleId()
        {
            if (string.IsNullOrEmpty(AppIdentifier)) return null;
            int dot = AppIdentifier.IndexOf('.');
            if (dot < 0) return null;
            var id = AppIdentifier.Substring(dot + 1);
            return id == "*" ? null : id;
        }

        public static MobileProvision Parse(byte[] raw)
        {
            var xml = ExtractPlistXml(raw);
            var doc = XDocument.Parse(xml);
            var dict = doc.Root?.Element("dict")
                ?? throw new InvalidDataException("mobileprovision plist has no root dict.");

            var mp = new MobileProvision();
            string pendingKey = null;
            foreach (var el in dict.Elements())
            {
                if (el.Name.LocalName == "key") { pendingKey = el.Value; continue; }
                switch (pendingKey)
                {
                    case "Name":
                        if (el.Name.LocalName == "string") mp.Name = el.Value;
                        break;
                    case "ExpirationDate":
                        if (el.Name.LocalName == "date" &&
                            DateTime.TryParse(el.Value, null,
                                System.Globalization.DateTimeStyles.AdjustToUniversal |
                                System.Globalization.DateTimeStyles.AssumeUniversal, out var dt))
                            mp.ExpirationDate = dt;
                        break;
                    case "TeamIdentifier":
                        if (el.Name.LocalName == "array")
                            foreach (var s in el.Elements("string")) { mp.TeamIdentifier = s.Value; break; }
                        break;
                    case "ProvisionedDevices":
                        if (el.Name.LocalName == "array")
                            foreach (var s in el.Elements("string")) mp.ProvisionedDevices.Add(s.Value);
                        break;
                    case "Entitlements":
                        if (el.Name.LocalName == "dict")
                        {
                            string entKey = null;
                            foreach (var ent in el.Elements())
                            {
                                if (ent.Name.LocalName == "key") { entKey = ent.Value; continue; }
                                if (entKey == "application-identifier" && ent.Name.LocalName == "string")
                                    mp.AppIdentifier = ent.Value;
                                entKey = null;
                            }
                        }
                        break;
                }
                pendingKey = null;
            }
            return mp;
        }

        public static MobileProvision ParseFile(string path) => Parse(File.ReadAllBytes(path));

        internal static string ExtractPlistXml(byte[] raw)
        {
            // Find "<?xml" … "</plist>" in the raw CMS bytes. The plist is ASCII/UTF-8
            // embedded verbatim; scanning bytes avoids decoding the DER structure.
            var startPat = Encoding.ASCII.GetBytes("<?xml");
            var endPat = Encoding.ASCII.GetBytes("</plist>");
            int start = IndexOf(raw, startPat, 0);
            if (start < 0) throw new InvalidDataException("No XML plist found in mobileprovision.");
            int end = IndexOf(raw, endPat, start);
            if (end < 0) throw new InvalidDataException("Unterminated plist in mobileprovision.");
            return Encoding.UTF8.GetString(raw, start, end + endPat.Length - start);
        }

        private static int IndexOf(byte[] haystack, byte[] needle, int from)
        {
            for (int i = from; i <= haystack.Length - needle.Length; i++)
            {
                int j = 0;
                while (j < needle.Length && haystack[i + j] == needle[j]) j++;
                if (j == needle.Length) return i;
            }
            return -1;
        }
    }
}
