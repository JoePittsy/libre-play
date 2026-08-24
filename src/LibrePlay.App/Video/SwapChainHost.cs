using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace LibrePlay.App.Video
{
    /// <summary>
    /// A child HWND for a DXGI swapchain — the endgame present path. WPF's own composition could
    /// not sustain 60 render passes/sec on a 4K panel (measured 35-49), so the video is presented
    /// directly by DXGI with vsync, bypassing the WPF render thread entirely. The window is
    /// hit-test TRANSPARENT (WM_NCHITTEST → HTTRANSPARENT) so all mouse input falls through to
    /// the WPF window beneath: drag-to-move, double-click fullscreen and hover detection keep
    /// working. WPF cannot draw OVER this HWND (airspace) — overlay UI lives in a Popup.
    /// </summary>
    public sealed class SwapChainHost : HwndHost
    {
        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateWindowExW(int exStyle, string className, string windowName,
            int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(IntPtr hwnd);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr newProc);
        [DllImport("user32.dll")]
        private static extern IntPtr CallWindowProcW(IntPtr prevProc, IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

        private delegate IntPtr WndProcDelegate(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

        private const int WS_CHILD = 0x40000000, WS_VISIBLE = 0x10000000;
        private const int GWLP_WNDPROC = -4;
        private const int WM_NCHITTEST = 0x0084;
        private static readonly IntPtr HTTRANSPARENT = new(-1);

        private WndProcDelegate _proc;      // keep the delegate alive for the window's lifetime
        private IntPtr _origProc;

        public IntPtr Hwnd { get; private set; }
        /// <summary>Fired on the UI thread when the child HWND exists (attach the swapchain).</summary>
        public event Action<IntPtr> HwndCreated;
        /// <summary>Fired with the new client size in PIXELS (resize the swapchain buffers).</summary>
        public event Action<int, int> PixelSizeChanged;

        protected override HandleRef BuildWindowCore(HandleRef hwndParent)
        {
            Hwnd = CreateWindowExW(0, "static", "", WS_CHILD | WS_VISIBLE, 0, 0, 1, 1,
                hwndParent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            _proc = WndProc;
            _origProc = SetWindowLongPtr(Hwnd, GWLP_WNDPROC, Marshal.GetFunctionPointerForDelegate(_proc));
            HwndCreated?.Invoke(Hwnd);
            return new HandleRef(this, Hwnd);
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == WM_NCHITTEST) return HTTRANSPARENT;   // mouse falls through to WPF
            return CallWindowProcW(_origProc, hwnd, msg, wParam, lParam);
        }

        protected override void DestroyWindowCore(HandleRef hwnd)
        {
            DestroyWindow(hwnd.Handle);
            Hwnd = IntPtr.Zero;
            _proc = null;
        }

        protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
        {
            base.OnRenderSizeChanged(sizeInfo);
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
            PixelSizeChanged?.Invoke(
                Math.Max(1, (int)(sizeInfo.NewSize.Width * dpi.DpiScaleX)),
                Math.Max(1, (int)(sizeInfo.NewSize.Height * dpi.DpiScaleY)));
        }
    }
}
