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
