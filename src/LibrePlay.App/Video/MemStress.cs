using System;
using System.Diagnostics;
using System.Threading;
using LibrePlay.App.Diagnostics;

namespace LibrePlay.App.Video
{
    /// <summary>
    /// Feeds many real H.264 frames through the actual decoder (+ GPU converter) and samples
    /// memory, to localise the leak seen on a real device. Run headlessly via --memtest.
    /// </summary>
    public static class MemStress
    {
        public static void Run(int frames)
        {
            var aus = DecodeSelfTest.EncodeSampleAus();
            if (aus.Count == 0) { Console.WriteLine("no AUs to stress"); return; }
            Console.WriteLine($"encoded {aus.Count} AUs; streaming {frames} frames through decoder+GPU...");

            var stats = new VideoStats();
            using var gpu = new GpuNv12Converter();
            Console.WriteLine("GPU converter available: " + gpu.Available);
            long shown = 0;

            using (var dec = new MfH264Decoder(640, 360))
            {
                if (gpu.Available) dec.Gpu = gpu;
                dec.FrameDecoded += (bgra, w, h, lat) => Interlocked.Increment(ref shown);

                Sample("start");
                for (int i = 0; i < frames; i++)
                {
                    dec.Enqueue(aus[i % aus.Count]);
                    if ((i % 200) == 199) Thread.Sleep(20);      // let the decode thread drain
                    if ((i % 1000) == 999) Sample($"fed {i + 1}, shown {Interlocked.Read(ref shown)}");
                }
                Thread.Sleep(500);
                Sample($"end, shown {Interlocked.Read(ref shown)}");
            }
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            Sample("after video decoder dispose + GC");

            // --- Audio decode wrapper stress (same alloc/free paths as real frames) ---
            string dll = System.IO.Path.Combine(
                System.IO.Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory, "libfdk-aac-2.dll");
            if (System.IO.File.Exists(dll))
            {
                Console.WriteLine("\nAudio: stressing fdk-aac decode wrapper (20000 frames)...");
                try
                {
                    using var adec = new AirPlay.AACDecoder(dll, AirPlay.TransportType.TT_MP4_RAW, AirPlay.AudioObjectType.AOT_ER_AAC_ELD, 1);
                    int len = adec.Config(44100, 2, 16, 480);
                    var outbuf = new byte[adec.GetOutputStreamLength()];
                    var dummy = new byte[400];
                    new Random(1).NextBytes(dummy);
                    Sample("audio start");
                    for (int i = 0; i < 20000; i++)
                    {
                        var o = outbuf;
                        adec.DecodeFrame(dummy, ref o, outbuf.Length);
                        if ((i % 4000) == 3999) Sample($"audio fed {i + 1}");
                    }
                    Sample("audio end");
                }
                catch (Exception ex) { Console.WriteLine("audio stress: " + ex.Message); }
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                Sample("after audio + GC");
            }

            // --- Reconnect churn: create+dispose decoders repeatedly (simulates reconnects) ---
            Console.WriteLine("\nReconnect churn: 100x create decoder, feed 20 frames, dispose...");
            Sample("churn start");
            for (int c = 0; c < 100; c++)
            {
                using (var d = new MfH264Decoder(640, 360))
                {
                    if (gpu.Available) d.Gpu = gpu;
                    for (int i = 0; i < 20; i++) d.Enqueue(aus[i % aus.Count]);
                    Thread.Sleep(15);
                }
                if ((c % 20) == 19) Sample($"churn {c + 1} decoders created+disposed");
            }
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            Sample("after churn + GC");

            // --- Full present path: VideoPipeline + WPF Dispatcher + WriteableBitmap ---
            Console.WriteLine("\nPresent path: 6000 frames through VideoPipeline + Dispatcher...");
            System.Windows.Threading.Dispatcher disp = null;
            using (var ready = new ManualResetEventSlim())
            {
                var t = new Thread(() =>
                {
                    disp = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                    ready.Set();
                    System.Windows.Threading.Dispatcher.Run();
                });
                t.SetApartmentState(ApartmentState.STA);
                t.IsBackground = true;
                t.Start();
                ready.Wait();

                var pipe = new VideoPipeline(disp, stats);
                pipe.TryInitialize();
                Sample("present start");
                for (int i = 0; i < 6000; i++)
                {
                    pipe.Enqueue(new AirPlay.Models.H264Data { Data = aus[i % aus.Count], Width = 640, Height = 360, FrameType = 1 });
                    if ((i % 200) == 199) Thread.Sleep(20);
                    if ((i % 1500) == 1499) Sample($"present fed {i + 1}");
                }
                Thread.Sleep(500);
                pipe.Dispose();
                disp.InvokeShutdown();
            }
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            Sample("after present + GC");
        }

        private static void Sample(string label)
        {
            var p = Process.GetCurrentProcess();
            p.Refresh();
            double ws = p.WorkingSet64 / 1024.0 / 1024.0;
            double priv = p.PrivateMemorySize64 / 1024.0 / 1024.0;
            double gc = GC.GetTotalMemory(false) / 1024.0 / 1024.0;
            Console.WriteLine($"  [{label}]  workingSet={ws:F0}MB  private={priv:F0}MB  gcHeap={gc:F0}MB");
            Console.Out.Flush();
        }
    }
}
