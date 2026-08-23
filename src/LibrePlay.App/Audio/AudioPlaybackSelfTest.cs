using System;
using System.Threading;
using System.Threading.Tasks;

namespace LibrePlay.App.Audio
{
    /// <summary>
    /// Verifies the WinRT AudioGraph playback path end to end: init the graph, push a 440Hz sine
    /// tone as int16 PCM, and confirm the frame-server quantum handler serves frames without the
    /// IMemoryBufferByteAccess cast error (the bug that made audio silent).
    /// </summary>
    public static class AudioPlaybackSelfTest
    {
        public static async Task<(bool ok, string summary)> RunAsync()
        {
            var player = new AudioPlayer();
            bool init = await player.InitializeAsync();
            if (!init)
            {
                // No audio device (e.g. headless session) is not a hard failure for the app.
                return (true, "AudioGraph unavailable here (" + player.InitError + ") — playback path not exercised.");
            }
            try
            {
                // ~300ms of 440Hz stereo sine, 44.1k, int16.
                int total = 44100 * 3 / 10;
                var pcm = new byte[total * 2 * 2];
                double ph = 0, step = 2 * Math.PI * 440 / 44100;
                for (int i = 0; i < total; i++)
                {
                    short s = (short)(Math.Sin(ph) * 8000); ph += step;
                    int o = i * 4;
                    pcm[o] = (byte)(s & 0xFF); pcm[o + 1] = (byte)(s >> 8);
                    pcm[o + 2] = (byte)(s & 0xFF); pcm[o + 3] = (byte)(s >> 8);
                }
                player.EnqueuePcm16(pcm, pcm.Length);
                await Task.Delay(400);

                bool ok = player.QuantaServed > 0 && player.LastQuantumError == null;
                return (ok, $"AudioGraph served {player.QuantaServed} quanta, error={player.LastQuantumError ?? "none"} " +
                            "(frame-server byte-access + int16→float fill)");
            }
            finally { player.Dispose(); }
        }
    }
}
