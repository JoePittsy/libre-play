using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;

namespace LibrePlay.App
{
    public partial class App : Application
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AllocConsole();

        protected override void OnStartup(StartupEventArgs e)
        {
            if (e.Args.Any(a => string.Equals(a, "--selftest", StringComparison.OrdinalIgnoreCase)))
            {
                RunSelfTestAndExit();
                return;
            }
            if (e.Args.Any(a => string.Equals(a, "--memtest", StringComparison.OrdinalIgnoreCase)))
            {
                AllocConsole();
                try { Video.MemStress.Run(6000); } catch (Exception ex) { Console.WriteLine("memtest: " + ex); }
                Environment.Exit(0);
            }
            if (e.Args.Any(a => string.Equals(a, "--memchurn", StringComparison.OrdinalIgnoreCase)))
            {
                // Reproduces the real-device leak that --memtest missed: high-bitrate mirroring
                // allocates a fresh multi-MB buffer PER FRAME (--memtest reused buffers, so it
                // never churned the LOH). Proves the churn balloons the heap, and that the valve
                // (a blocking, LOH-compacting GC above a threshold) bounds it.
                AllocConsole();
                try { Video.MemStress.RunLohChurn(frames: 4000, auBytes: 2 * 1024 * 1024); }
                catch (Exception ex) { Console.WriteLine("memchurn: " + ex); }
                Environment.Exit(0);
            }
            Log.Init();
            AirPlay.ProtocolDiag.Sink = Log.Info;   // capture mirroring payload/decrypt diagnostics
            // Per-frame protocol logging (mirror packet types, emitted frames) is off by default —
            // ~10k lines/session of churn. LIBREPLAY_VERBOSE=1 re-enables it for diagnosis.
            AirPlay.ProtocolDiag.Verbose = Environment.GetEnvironmentVariable("LIBREPLAY_VERBOSE") == "1";
            if (AirPlay.ProtocolDiag.Verbose) Log.Info("verbose protocol diagnostics ON (LIBREPLAY_VERBOSE=1)");

            // Process-wide crash capture: previously a crash left the log ending mid-stream with
            // no cause. Log every unhandled exception (and keep the UI alive where we can).
            AppDomain.CurrentDomain.UnhandledException += (s, ev) =>
                Log.Err("FATAL AppDomain unhandled: " + (ev.ExceptionObject as Exception)?.ToString());
            DispatcherUnhandledException += (s, ev) =>
            {
                Log.Err("Dispatcher unhandled (handled, continuing)", ev.Exception);
                ev.Handled = true;
            };
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (s, ev) =>
            {
                Log.Err("Unobserved task exception", ev.Exception);
                ev.SetObserved();
            };

            base.OnStartup(e);
        }

        private void RunSelfTestAndExit()
        {
            AllocConsole();
            // Headless: also mirror the report to a file so it can be captured when the alloc'd
            // console's stdout isn't redirectable.
            string reportPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "libreplay-selftest.txt");
            int exit = 1;
            using (var file = new System.IO.StreamWriter(reportPath, false))
            {
                var tee = new TeeTextWriter(Console.Out, file);
                Console.SetOut(tee);
                try
                {
                    exit = SelfTest.SelfTestConsole.RunAsync(CancellationToken.None)
                        .GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    Console.WriteLine("SELFTEST CRASHED: " + ex);
                }
                Console.WriteLine();
                Console.WriteLine("Report written to: " + reportPath);
                tee.Flush();
            }
            Environment.Exit(exit);
        }

        private sealed class TeeTextWriter : System.IO.TextWriter
        {
            private readonly System.IO.TextWriter _a, _b;
            public TeeTextWriter(System.IO.TextWriter a, System.IO.TextWriter b) { _a = a; _b = b; }
            public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
            public override void Write(char c) { _a.Write(c); _b.Write(c); }
            public override void Write(string s) { _a.Write(s); _b.Write(s); }
            public override void WriteLine(string s) { _a.WriteLine(s); _b.WriteLine(s); }
            public override void Flush() { _a.Flush(); _b.Flush(); }
        }
    }
}
