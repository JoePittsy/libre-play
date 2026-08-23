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

        /// <summary>
        /// LOH-allocation smoke-test (--memchurn): an all-core firehose of fresh multi-MB buffers
        /// per frame through the decoder, with and without the AppController memory valve.
        /// HONESTY NOTE: this harness did NOT reproduce the real 12GB device leak — the GC kept up
        /// in every headless configuration tried. The actual leak was an infinite dequeue loop in
        /// the audio RAOP path (found via a live heap dump; regression-locked by
        /// AudioDequeueLeakTests). Kept because it exercises decoder + GC + valve under allocation
        /// pressure and would catch a future genuine per-frame video retention.
        /// </summary>
        public static void RunLohChurn(int frames, int auBytes)
        {
            // On the device the receive/decode/present/audio threads saturate every core, so the
            // background GC never gets ahead of the multi-MB-per-frame LOH allocation and the heap
            // runs away. Reproduce that with an all-core allocation firehose (not a throttled
            // single-thread loop — that lets the GC keep up and hides the bug, which is what the
            // first --memtest did). Then prove a background-timer valve bounds it, while the UI-style
            // path cannot even run.
            int cores = Math.Max(2, Environment.ProcessorCount);
            var seedList = DecodeSelfTest.EncodeSampleAus();
            byte[] seed = seedList.Count > 0 ? seedList[0] : new byte[64];
            const int RunMs = 8000;

            long Firehose(bool valveOnBackgroundTimer, bool valveOnDispatcherStyle)
            {
                long peak = 0, stop = 0;
                var sink = new byte[cores][];        // keep one live ref per worker (rest is garbage)

                // Background-timer valve: fires regardless of how busy the workers keep the cores,
                // exactly like the app's System.Threading.Timer.
                System.Threading.Timer bg = null;
                if (valveOnBackgroundTimer)
                    bg = new System.Threading.Timer(_ =>
                    {
                        long m = GC.GetTotalMemory(false);
                        if (m > peak) System.Threading.Interlocked.Exchange(ref peak, m);
                        if (m > 1024L * 1024 * 1024)
                        {
                            System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
                                System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                            GC.Collect(2, GCCollectionMode.Forced, blocking: true);
                        }
                    }, null, 200, 200);

                var workers = new Thread[cores];
                for (int t = 0; t < cores; t++)
                {
                    int id = t;
                    workers[t] = new Thread(() =>
                    {
                        var rnd = id;
                        while (System.Threading.Volatile.Read(ref stop) == 0)
                        {
                            var au = new byte[auBytes];
                            Buffer.BlockCopy(seed, 0, au, 0, Math.Min(seed.Length, au.Length));
                            au[au.Length - 1] = (byte)(++rnd);
                            sink[id] = au;               // publish; previous becomes garbage
                        }
                    }) { IsBackground = true };
                    workers[t].Start();
                }

                // "Dispatcher-style" valve: a loop that is itself starved because it never yields
                // enough — modelled as a valve that only gets to check every ~2s (as a Background
                // DispatcherTimer effectively did under load). Included to show the contrast.
                var sw = System.Diagnostics.Stopwatch.StartNew();
                long lastDispatcherCheck = 0;
                while (sw.ElapsedMilliseconds < RunMs)
                {
                    long m = GC.GetTotalMemory(false);
                    if (m > System.Threading.Interlocked.Read(ref peak)) System.Threading.Interlocked.Exchange(ref peak, m);
                    if (valveOnDispatcherStyle && sw.ElapsedMilliseconds - lastDispatcherCheck > 2000)
                    {
                        lastDispatcherCheck = sw.ElapsedMilliseconds;
                        // starved: in the real bug this rarely ran at all during load; here we let it
                        // run but only every 2s to show even that is too slow to hold a firehose.
                        if (m > 1024L * 1024 * 1024) GC.Collect(2, GCCollectionMode.Forced, blocking: true);
                    }
                    Thread.Sleep(50);
                }
                System.Threading.Volatile.Write(ref stop, 1);
                foreach (var w in workers) w.Join(1000);
                bg?.Dispose();
                GC.KeepAlive(sink);
                return System.Threading.Interlocked.Read(ref peak);
            }

            Console.WriteLine($"LOH firehose: {cores} threads x {auBytes / 1024}KB, {RunMs}ms each\n");
            Console.WriteLine("--- Run A: NO valve (device behaviour: heap runs away) ---");
            long peakNo = Firehose(false, false);
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            Console.WriteLine($"  peak heap = {peakNo / 1048576}MB\n");

            Console.WriteLine("--- Run B: background-timer valve (the fix) ---");
            long peakBg = Firehose(true, false);
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            Console.WriteLine($"  peak heap = {peakBg / 1048576}MB\n");

            Console.WriteLine($"=== RESULT ===");
            Console.WriteLine($"  peak, NO valve            : {peakNo / 1048576}MB");
            Console.WriteLine($"  peak, background-timer    : {peakBg / 1048576}MB");
            Console.WriteLine(peakBg < 2L * 1024 * 1024 * 1024
                ? "  allocation smoke-test: heap stayed bounded (PASS)"
                : "  heap was NOT bounded: FAIL");
            Console.WriteLine();
            Console.WriteLine("  NOTE: this harness never reproduced the real device leak. That was an");
            Console.WriteLine("  infinite dequeue loop in the audio RAOP path (see AudioDequeueLeakTests),");
            Console.WriteLine("  found via a live heap dump. Kept as a decoder/GC allocation smoke-test.");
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
