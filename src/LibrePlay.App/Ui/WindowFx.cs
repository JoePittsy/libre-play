using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace LibrePlay.App.Ui
{
    /// <summary>Win11 DWM niceties for custom-chrome windows: rounded corners and a dark
    /// frame. All calls are best-effort no-ops on older Windows.</summary>
    public static class WindowFx
    {
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWCP_ROUND = 2;

        public static void Apply(Window w)
        {
            try
            {
                var hwnd = new WindowInteropHelper(w).EnsureHandle();
                int on = 1;
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref on, sizeof(int));
                int round = DWMWCP_ROUND;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
            }
            catch { /* pre-Win11: square corners, still fine */ }
        }
    }
}
