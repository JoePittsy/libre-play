using System;
using System.IO;

namespace LibrePlay.App.Audio
{
    /// <summary>
    /// If libfdk-aac-2.dll is present next to the exe, verify our AAC-ELD decoder binding against
    /// the real codec: open + configure the decoder (exercises aacDecoder_Open / aacDecoder_ConfigRaw,
    /// the P/Invoke paths most likely to be wrong), and confirm a sane PCM output length.
    /// Full decode of real ELD frames is device-verified (see UNKNOWNS.md).
    /// </summary>
    public static class AudioDecodeSelfTest
    {
        public static bool Run(string dllPath, out string summary)
        {
            if (string.IsNullOrWhiteSpace(dllPath) || !File.Exists(dllPath))
            {
                summary = "libfdk-aac-2.dll not present next to exe — audio disabled (video unaffected).";
                return true; // not a failure: audio is optional
            }
            try
            {
                void Step(string s) { Console.WriteLine("    audio-step: " + s); Console.Out.Flush(); }
                Step("opening decoder (aacDecoder_Open)...");
                using var dec = new AirPlay.AACDecoder(dllPath,
                    AirPlay.TransportType.TT_MP4_RAW, AirPlay.AudioObjectType.AOT_ER_AAC_ELD, 1);
                Step("opened; configuring (aacDecoder_ConfigRaw)...");
                int rc = dec.Config(44100, 2, 16, 480);
                Step($"configured rc={rc}");
                int outLen = dec.GetOutputStreamLength();
                bool ok = outLen == 480 * 2 * 2; // 480 samples * 2ch * 16-bit
                summary = $"fdk-aac loaded; AAC-ELD decoder opened+configured (Config rc={rc}, PCM frame={outLen}B). " +
                          "Full ELD decode is device-verified.";
                return ok;
            }
            catch (Exception ex)
            {
                summary = "fdk-aac present but decoder binding failed: " + ex.Message;
                return false;
            }
        }
    }
}
