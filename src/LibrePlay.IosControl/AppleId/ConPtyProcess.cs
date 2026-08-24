using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace LibrePlay.IosControl.AppleId
{
    /// <summary>
    /// Runs a child process attached to a Windows pseudo-console (ConPTY, Win10 1809+). The child
    /// believes it's on a terminal (isatty), so its stdio is line-buffered.
    ///
    /// STATUS: implemented and tested against Sideloader, but NOT currently wired in. The
    /// hypothesis was that ConPTY would make Sideloader's bare, newline-less prompts flush so we
    /// could detect them. Testing (2026-08-24) showed it does NOT reliably help for THIS case:
    /// ConPTY does its own screen-buffering and did not emit the un-terminated "Apple ID: " line
    /// incrementally (it only appeared when the process exited), and ConPTY's terminal-handshake
    /// bytes were consumed by Sideloader's first readln as the username ("Username is invalid").
    /// The shipping 2FA solution instead avoids prompt detection entirely (see SideloaderClient:
    /// credentials written up-front, 2FA field revealed on login start). Kept here as a reusable
    /// primitive and a record of the evaluation; see docs/ios-control-handoff.md.
    /// </summary>
    public sealed class ConPtyProcess : IDisposable
    {
        // ---- P/Invoke ------------------------------------------------------------------
        [StructLayout(LayoutKind.Sequential)] private struct COORD { public short X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct STARTUPINFOEX
        {
            public STARTUPINFO StartupInfo;
            public IntPtr lpAttributeList;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFO
        {
            public int cb;
            public string lpReserved, lpDesktop, lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2;
            public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CreatePipe(out SafeFileHandle hReadPipe, out SafeFileHandle hWritePipe, IntPtr sa, int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern int CreatePseudoConsole(COORD size, SafeFileHandle hInput, SafeFileHandle hOutput, uint flags, out IntPtr phPC);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern void ClosePseudoConsole(IntPtr hPC);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attr, IntPtr value, IntPtr size, IntPtr prev, IntPtr ret);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern void DeleteProcThreadAttributeList(IntPtr list);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CreateProcess(string app, string cmd, IntPtr pa, IntPtr ta, bool inherit,
            uint flags, IntPtr env, string cwd, ref STARTUPINFOEX si, out PROCESS_INFORMATION pi);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetExitCodeProcess(IntPtr hProcess, out int code);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateProcess(IntPtr hProcess, uint code);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr h);

        private const int STILL_ACTIVE = 259;
        private static readonly IntPtr PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = (IntPtr)0x00020016;
        private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
        private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;

        // ---- instance ------------------------------------------------------------------

        private IntPtr _hPC;
        private IntPtr _attrList;
        private PROCESS_INFORMATION _pi;
        private SafeFileHandle _inputWrite, _outputRead;
        private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _disposed;

        public Stream Output { get; }
        public StreamWriter Input { get; }

        /// <summary>True on Windows builds that ship ConPTY (Win10 1809+ / Win11).</summary>
        public static bool IsSupported
        {
            get { try { return Environment.OSVersion.Version >= new Version(10, 0, 17763); } catch { return false; } }
        }

        private ConPtyProcess(IntPtr hPC, IntPtr attrList, PROCESS_INFORMATION pi,
            SafeFileHandle inputWrite, SafeFileHandle outputRead)
        {
            _hPC = hPC; _attrList = attrList; _pi = pi;
            _inputWrite = inputWrite; _outputRead = outputRead;

            Output = new FileStream(outputRead, FileAccess.Read, bufferSize: 1, isAsync: false);
            Input = new StreamWriter(new FileStream(inputWrite, FileAccess.Write, bufferSize: 1, isAsync: false),
                new UTF8Encoding(false)) { AutoFlush = true };
        }

        public static ConPtyProcess Start(string exePath, string arguments,
            IReadOnlyDictionary<string, string> extraEnv = null, string workingDir = null,
            short cols = 120, short rows = 40)
        {
            if (!CreatePipe(out var inputRead, out var inputWrite, IntPtr.Zero, 0))
                throw new Win32Ex("CreatePipe(input)");
            if (!CreatePipe(out var outputRead, out var outputWrite, IntPtr.Zero, 0))
                throw new Win32Ex("CreatePipe(output)");

            int hr = CreatePseudoConsole(new COORD { X = cols, Y = rows }, inputRead, outputWrite, 0, out var hPC);
            if (hr != 0) throw new InvalidOperationException($"CreatePseudoConsole failed (hr=0x{hr:X8}).");

            // Build the attribute list carrying the pseudo-console.
            IntPtr size = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            IntPtr attrList = Marshal.AllocHGlobal(size);
            if (!InitializeProcThreadAttributeList(attrList, 1, 0, ref size))
                throw new Win32Ex("InitializeProcThreadAttributeList");
            if (!UpdateProcThreadAttribute(attrList, 0, PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE, hPC,
                    (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw new Win32Ex("UpdateProcThreadAttribute");

            var si = new STARTUPINFOEX();
            si.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEX>();
            si.lpAttributeList = attrList;

            IntPtr envBlock = IntPtr.Zero;
            uint flags = EXTENDED_STARTUPINFO_PRESENT;
            if (extraEnv != null && extraEnv.Count > 0)
            {
                envBlock = BuildEnvironmentBlock(extraEnv);
                flags |= CREATE_UNICODE_ENVIRONMENT;
            }

            string cmdLine = $"\"{exePath}\" {arguments}";
            try
            {
                if (!CreateProcess(null, cmdLine, IntPtr.Zero, IntPtr.Zero, false, flags, envBlock,
                        workingDir, ref si, out var pi))
                    throw new Win32Ex("CreateProcess");

                // The child now owns its ends of the pipes via the pseudo-console; drop ours.
                inputRead.Dispose();
                outputWrite.Dispose();

                var proc = new ConPtyProcess(hPC, attrList, pi, inputWrite, outputRead);
                proc.ArmExitWait();
                return proc;
            }
            finally
            {
                if (envBlock != IntPtr.Zero) Marshal.FreeHGlobal(envBlock);
            }
        }

        private RegisteredWaitHandle _exitWait;
        private void ArmExitWait()
        {
            // Wrap the process handle in a WaitHandle and complete the TCS when it signals (exits).
            var wh = new ProcessWaitHandle(_pi.hProcess);
            _exitWait = ThreadPool.RegisterWaitForSingleObject(wh, (s, timedOut) =>
            {
                GetExitCodeProcess(_pi.hProcess, out int code);
                _exited.TrySetResult(code);
            }, null, -1, executeOnlyOnce: true);
        }

        private sealed class ProcessWaitHandle : WaitHandle
        {
            public ProcessWaitHandle(IntPtr processHandle)
            {
                SafeWaitHandle = new SafeWaitHandle(processHandle, ownsHandle: false);
            }
        }

        public Task<int> WaitForExitAsync(CancellationToken ct = default)
        {
            if (ct.CanBeCanceled)
                ct.Register(() => _exited.TrySetCanceled(ct));
            return _exited.Task;
        }

        public bool HasExited
        {
            get
            {
                if (_exited.Task.IsCompleted) return true;
                return GetExitCodeProcess(_pi.hProcess, out int code) && code != STILL_ACTIVE;
            }
        }

        public int ExitCode => GetExitCodeProcess(_pi.hProcess, out int c) ? c : -1;

        public void Kill()
        {
            try { TerminateProcess(_pi.hProcess, 1); } catch { }
        }

        /// <summary>Strip ANSI/VT control sequences from ConPTY output for clean text matching.</summary>
        public static string StripAnsi(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == 0x1B)   // ESC
                {
                    if (i + 1 < s.Length && s[i + 1] == '[')
                    {
                        i += 2;
                        while (i < s.Length && !(s[i] >= '@' && s[i] <= '~')) i++;   // CSI ... final byte
                        continue;
                    }
                    if (i + 1 < s.Length && s[i + 1] == ']')   // OSC ... BEL/ST
                    {
                        i += 2;
                        while (i < s.Length && s[i] != 0x07 && s[i] != 0x1B) i++;
                        continue;
                    }
                    continue;   // lone ESC
                }
                if (c == '\r' || c == '\b' || c == 0x07) continue;   // CR/backspace/bell noise
                sb.Append(c);
            }
            return sb.ToString();
        }

        private static IntPtr BuildEnvironmentBlock(IReadOnlyDictionary<string, string> extra)
        {
            var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
                merged[(string)e.Key] = (string)e.Value;
            foreach (var kv in extra) merged[kv.Key] = kv.Value;

            var sb = new StringBuilder();
            foreach (var kv in merged) sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
            sb.Append('\0');
            return Marshal.StringToHGlobalUni(sb.ToString());
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            try { _exitWait?.Unregister(null); } catch { }
            // Closing the pseudo-console signals EOF to the child and lets it exit.
            try { if (_hPC != IntPtr.Zero) ClosePseudoConsole(_hPC); } catch { }
            _hPC = IntPtr.Zero;
            try { Input?.Dispose(); } catch { }
            try { Output?.Dispose(); } catch { }
            try { if (_attrList != IntPtr.Zero) { DeleteProcThreadAttributeList(_attrList); Marshal.FreeHGlobal(_attrList); } } catch { }
            _attrList = IntPtr.Zero;
            try { if (_pi.hThread != IntPtr.Zero) CloseHandle(_pi.hThread); } catch { }
            try { if (_pi.hProcess != IntPtr.Zero) CloseHandle(_pi.hProcess); } catch { }
        }

        private sealed class Win32Ex : Exception
        {
            public Win32Ex(string what) : base($"{what} failed (Win32 error {Marshal.GetLastWin32Error()}).") { }
        }
    }
}
