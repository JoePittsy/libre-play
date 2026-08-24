using System;
using System.IO;

namespace LibrePlay.App.IosControl
{
    /// <summary>
    /// Resolves the bundled tool binaries and per-user working files. Tools ship in
    /// <c>ios-control/</c> next to the exe (committed to the repo, copied on build);
    /// signed output and go-ios state live under %APPDATA%\LibrePlay.
    /// </summary>
    public static class IosControlPaths
    {
        public static string AppBaseDir =>
            Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;

        public static string ToolsDir => Path.Combine(AppBaseDir, "ios-control");

        public static string GoIosExe => Path.Combine(ToolsDir, "ios.exe");
        public static string ZsignExe => Path.Combine(ToolsDir, "zsign.exe");
        /// <summary>Pristine, unsigned WDA runner IPA — re-signed per user, never mutated.</summary>
        public static string PristineWdaIpa => Path.Combine(ToolsDir, "WebDriverAgentRunner.ipa");

        public static string DataDir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LibrePlay");

        public static string SignedWdaIpa => Path.Combine(DataDir, "wda-signed.ipa");

        // ---- Backend B: Sideloader (free Apple ID signing) ----
        // GPL-3.0 — deliberately NOT committed to this MIT repo and NOT copied by the build.
        // It's fetched into the per-user data dir by tools/fetch-sideloader.ps1 and invoked as a
        // separate process. Absent = the free-Apple-ID path just doesn't appear; AirPlay and the
        // manual (.p12) signing path are unaffected.
        public static string SideloaderDir => Path.Combine(DataDir, "sideloader");
        public static string SideloaderExe => Path.Combine(SideloaderDir, "sideloader.exe");
        /// <summary>Sideloader's own state (anisette identity, extracted ADI libs). Kept beside
        /// the exe so the machine stays Apple-trusted across runs.</summary>
        public static string SideloaderConfigDir => Path.Combine(SideloaderDir, "config");
        public static bool SideloaderPresent => File.Exists(SideloaderExe);

        public static bool ToolsPresent =>
            File.Exists(GoIosExe) && File.Exists(ZsignExe) && File.Exists(PristineWdaIpa);

        public static string MissingToolsMessage()
        {
            if (!File.Exists(GoIosExe)) return "go-ios (ios.exe) is missing from the ios-control folder.";
            if (!File.Exists(ZsignExe)) return "zsign.exe is missing from the ios-control folder.";
            if (!File.Exists(PristineWdaIpa)) return "The WebDriverAgent IPA is missing from the ios-control folder.";
            return null;
        }
    }
}
