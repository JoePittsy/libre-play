using System;
using System.Threading;
using System.Windows.Threading;
using LibrePlay.App.Diagnostics;

namespace LibrePlay.App.Video
{
    /// <summary>
    /// Headless check of the video stack: create the D3D11 device + H.264 MediaStreamSource
    /// pipeline and confirm it initialises. This verifies the decode/render plumbing is present
    /// and wired; it does NOT prove pixel-accurate decoding (that needs a real device stream —
    /// see UNKNOWNS.md), because no encoder/ffmpeg is available to synthesise a decodable clip.
    /// </summary>
    public static class DecodeSelfTest
    {
        public static bool Run(out string summary)
        {
            var stats = new VideoStats();
            // A dedicated STA dispatcher thread so WriteableBitmap/Dispatcher calls have a home.
            using var pipeline = new VideoPipeline(Dispatcher.CurrentDispatcher, stats);
            bool init = pipeline.TryInitialize();
            if (!init)
            {
                summary = "D3D11/MediaFoundation stack unavailable: " + pipeline.InitError;
                return false;
            }
            summary = "D3D11 device + H.264 MediaStreamSource pipeline initialised. " +
                      "(Pixel-accurate decode is validated only against a real device — see UNKNOWNS.md.)";
            return true;
        }
    }
}
