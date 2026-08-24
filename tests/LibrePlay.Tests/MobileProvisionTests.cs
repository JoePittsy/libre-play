using System;
using System.Text;
using LibrePlay.IosControl.Signing;
using Xunit;

namespace LibrePlay.Tests
{
    /// <summary>
    /// The .mobileprovision parser feeds the 7-day-expiry countdown, the "is this phone in
    /// the profile?" preflight, and the bundle id zsign must stamp. A .mobileprovision is a
    /// CMS blob with an XML plist embedded verbatim; these fixtures wrap a known plist in
    /// leading/trailing binary noise to prove the extraction scans past it.
    /// </summary>
    public class MobileProvisionTests
    {
        private static byte[] WrapAsCms(string plistXml)
        {
            var pre = new byte[] { 0x30, 0x82, 0x0A, 0xBC, 0x06, 0x09, 0x2A, 0x00, 0x01 };  // fake DER header
            var post = new byte[] { 0x00, 0xA1, 0x82, 0x03, 0x00 };                          // fake signature
            var body = Encoding.UTF8.GetBytes(plistXml);
            var all = new byte[pre.Length + body.Length + post.Length];
            Buffer.BlockCopy(pre, 0, all, 0, pre.Length);
            Buffer.BlockCopy(body, 0, all, pre.Length, body.Length);
            Buffer.BlockCopy(post, 0, all, pre.Length + body.Length, post.Length);
            return all;
        }

        private static string Plist(string expiration, string appId, params string[] devices)
        {
            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?><plist version=\"1.0\"><dict>");
            sb.Append("<key>Name</key><string>LibrePlay WDA</string>");
            sb.Append("<key>TeamIdentifier</key><array><string>ABCDE12345</string></array>");
            if (devices.Length > 0)
            {
                sb.Append("<key>ProvisionedDevices</key><array>");
                foreach (var d in devices) sb.Append("<string>").Append(d).Append("</string>");
                sb.Append("</array>");
            }
            sb.Append("<key>Entitlements</key><dict>");
            sb.Append("<key>application-identifier</key><string>").Append(appId).Append("</string>");
            sb.Append("</dict>");
            sb.Append("<key>ExpirationDate</key><date>").Append(expiration).Append("</date>");
            sb.Append("</dict></plist>");
            return sb.ToString();
        }

        [Fact]
        public void Parses_Fields_From_Embedded_Plist()
        {
            var mp = MobileProvision.Parse(WrapAsCms(
                Plist("2027-01-15T10:30:00Z", "ABCDE12345.com.example.wda", "00008110-000A1B2C3D4E")));
            Assert.Equal("LibrePlay WDA", mp.Name);
            Assert.Equal("ABCDE12345", mp.TeamIdentifier);
            Assert.Equal("ABCDE12345.com.example.wda", mp.AppIdentifier);
            Assert.Equal(new DateTime(2027, 1, 15, 10, 30, 0, DateTimeKind.Utc), mp.ExpirationDate.Value.ToUniversalTime());
            Assert.Single(mp.ProvisionedDevices);
        }

        [Fact]
        public void RequiredBundleId_Strips_Team_Prefix()
        {
            var mp = MobileProvision.Parse(WrapAsCms(Plist("2027-01-15T10:30:00Z", "ABCDE12345.com.example.wda")));
            Assert.Equal("com.example.wda", mp.RequiredBundleId());
        }

        [Fact]
        public void Wildcard_Profile_Imposes_No_Bundle_Id()
        {
            var mp = MobileProvision.Parse(WrapAsCms(Plist("2027-01-15T10:30:00Z", "ABCDE12345.*")));
            Assert.Null(mp.RequiredBundleId());
        }

        [Fact]
        public void Expiry_And_Device_Membership()
        {
            var mp = MobileProvision.Parse(WrapAsCms(
                Plist("2026-08-31T00:00:00Z", "ABCDE12345.*", "00008110-AAAA", "00008110-BBBB")));
            Assert.True(mp.ContainsDevice("00008110-aaaa"));   // case-insensitive
            Assert.False(mp.ContainsDevice("00008110-CCCC"));
            Assert.False(mp.IsExpired(new DateTime(2026, 8, 24, 0, 0, 0, DateTimeKind.Utc)));
            Assert.True(mp.IsExpired(new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc)));

            var left = mp.TimeLeft(new DateTime(2026, 8, 24, 0, 0, 0, DateTimeKind.Utc));
            Assert.Equal(7, left.Value.Days);
        }

        [Fact]
        public void Missing_Plist_Throws_Actionable_Error()
        {
            var ex = Assert.Throws<System.IO.InvalidDataException>(
                () => MobileProvision.Parse(new byte[] { 1, 2, 3, 4, 5 }));
            Assert.Contains("No XML plist", ex.Message);
        }
    }
}
