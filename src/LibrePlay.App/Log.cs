using System;
using System.IO;
using Serilog;

namespace LibrePlay.App
{
    /// <summary>
    /// Minimal file logger, on by default so a real-device session can be diagnosed after the
    /// fact. Writes to %APPDATA%\LibrePlay\libreplay-log.txt.
    /// </summary>
    public static class Log
    {
        private static ILogger _logger;
        public static string LogPath { get; private set; }

        public static void Init()
        {
            try
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LibrePlay");
                Directory.CreateDirectory(dir);
                LogPath = Path.Combine(dir, "libreplay-log.txt");
                _logger = new LoggerConfiguration()
                    .WriteTo.File(LogPath, rollingInterval: RollingInterval.Day,
                        outputTemplate: "{Timestamp:HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
                    .CreateLogger();
                Info($"=== LibrePlay started (log: {LogPath}) ===");
            }
            catch { _logger = null; }
        }

        public static void Info(string msg) { try { _logger?.Information(msg); } catch { } Console.WriteLine(msg); }
        public static void Warn(string msg) { try { _logger?.Warning(msg); } catch { } Console.WriteLine("WARN " + msg); }
        public static void Err(string msg, Exception ex = null) { try { _logger?.Error(ex, msg); } catch { } Console.WriteLine("ERR  " + msg + (ex != null ? " :: " + ex.Message : "")); }
    }
}
