using System;
using System.IO;
using System.Text.Json;

namespace LibrePlay.App.Settings
{
    /// <summary>Persisted UI/session state, stored under %APPDATA%\LibrePlay\settings.json.</summary>
    public sealed class AppSettings
    {
        public double WindowLeft { get; set; } = double.NaN;
        public double WindowTop { get; set; } = double.NaN;
        public double WindowWidth { get; set; } = 1080;
        public double WindowHeight { get; set; } = 720;
        public bool AlwaysOnTop { get; set; } = false;
        public bool DiagnosticsExpanded { get; set; } = true;
        public string PreferredAdapter { get; set; } = null; // adapter address string, or null = all
        public string DeviceName { get; set; } = "LibrePlay";
        public bool FirewallSetupDone { get; set; } = false;
        public int RotationDegrees { get; set; } = 0; // 0/90/180/270
        public double ViewerLeft { get; set; } = double.NaN;   // standalone screen window
        public double ViewerTop { get; set; } = double.NaN;
        public int DisplayWidth { get; set; } = 1920;          // advertised resolution
        public int DisplayHeight { get; set; } = 1080;
        public bool RequirePin { get; set; } = false;          // legacy SRP PIN pairing (opt-in)

        // ---- iOS remote control (WebDriverAgent) ----
        public bool IosControlEnabled { get; set; } = false;   // feature opt-in
        public string IosDeviceUdid { get; set; } = null;      // remembered target device
        public string IosWdaHostOverride { get; set; } = null; // normally null → use AirPlay client IP
        public int IosWdaPort { get; set; } = 8100;
        public int IosMjpegPort { get; set; } = 9100;          // config hook only; unused for display
        public string IosSignedIpaPath { get; set; } = null;   // last successfully signed WDA IPA
        public string IosP12Path { get; set; } = null;
        public string IosProvisionPath { get; set; } = null;
        public string IosP12PasswordProtected { get; set; } = null; // DPAPI-protected, base64
        public string IosSignatureExpiresUtc { get; set; } = null;  // ISO-8601, for the countdown
        public string IosAppleIdEmail { get; set; } = null;         // Backend B: remembered Apple ID (email only)
        public string IosAppleIdPasswordProtected { get; set; } = null; // DPAPI-protected, opt-in (for auto-renew)

        private static string Dir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LibrePlay");
        private static string FilePath => Path.Combine(Dir, "settings.json");

        public static AppSettings Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    var json = File.ReadAllText(FilePath);
                    return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
                }
            }
            catch { /* fall through to defaults */ }
            return new AppSettings();
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { /* non-fatal */ }
        }
    }
}
