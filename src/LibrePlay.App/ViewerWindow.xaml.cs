using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LibrePlay.App.Settings;

namespace LibrePlay.App
{
    /// <summary>
    /// The phone. A borderless, aspect-locked window containing nothing but the mirrored
    /// screen — drag anywhere to move, resize from any edge (aspect ratio is preserved),
    /// double-click or F11 for fullscreen, controls fade in on hover. Closing it only hides
    /// it (the stream keeps running); the hub re-opens it.
    /// </summary>
    public partial class ViewerWindow : Window
    {
        private readonly AppSettings _settings;
        private bool _isFullscreen;
        private Rect _preFullscreenBounds;
        private double _aspect = 9.0 / 19.5;      // width / height, incl. rotation
        private int _srcW, _srcH;
        private int _rotation;

        public event Action RotateRequested;
        public event Action HomeRequested, LockRequested, AppSwitcherRequested;

        /// <summary>Show/hide the phone hardware buttons and set the connection dot. Called
        /// from the control session's state changes; view-only when <paramref name="available"/>
        /// is false (the AirPlay stream is unaffected either way).</summary>
        public void SetControlAvailable(bool available, string tooltip = null)
        {
            if (ControlButtons == null) return;
            ControlButtons.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
            if (tooltip != null && ControlDot != null) ControlDot.ToolTip = tooltip;
        }

        /// <summary>Live stream dimensions and manual rotation, for the iOS-control input
        /// mapper (viewer coords → stream → WDA points). Zero when nothing is showing.</summary>
        public int StreamWidth => _srcW;
        public int StreamHeight => _srcH;
        public int RotationDegrees => _rotation;
        public bool IsFullscreen => _isFullscreen;
        /// <summary>The video area element input coordinates are measured against.</summary>
        public FrameworkElement VideoArea => Root;

        public ViewerWindow(AppSettings settings)
        {
            _settings = settings;
            InitializeComponent();
            Ui.WindowFx.Apply(this);

            MouseLeftButtonDown += (s, e) =>
            {
                if (e.ClickCount == 2) { ToggleFullscreen(); return; }
                if (!_isFullscreen) { try { DragMove(); } catch { } }
            };
            KeyDown += (s, e) =>
            {
                if (e.Key == Key.F11) ToggleFullscreen();
                else if (e.Key == Key.Escape && _isFullscreen) ToggleFullscreen();
            };
            SourceInitialized += (s, e) =>
            {
                var src = (HwndSource)PresentationSource.FromVisual(this);
                src?.AddHook(WndProc);
            };
            Closing += (s, e) => { e.Cancel = true; Hide(); };  // hide, never die — hub owns lifetime

            Topmost = _settings.AlwaysOnTop;
            UpdatePinGlyph();

            if (!double.IsNaN(_settings.ViewerLeft)) Left = _settings.ViewerLeft;
            if (!double.IsNaN(_settings.ViewerTop)) Top = _settings.ViewerTop;

            // Overlay popup lifecycle. The overlay lives in a Popup because WPF cannot draw over
            // the swapchain HWND; the popup is its own window and floats above it. Hover opens it;
            // a short grace timer closes it (mouse moving onto the popup's own HWND fires the
            // window's MouseLeave, so an instant close would flicker).
            _overlayClose = new System.Windows.Threading.DispatcherTimer
            { Interval = TimeSpan.FromMilliseconds(450) };
            _overlayClose.Tick += (s, e) =>
            {
                _overlayClose.Stop();
                if (!IsMouseOver && !OverlayLayer.IsMouseOver) OverlayPopup.IsOpen = false;
            };
            MouseEnter += (s, e) => { _overlayClose.Stop(); if (IsVisible) { RepositionOverlay(); OverlayPopup.IsOpen = true; } };
            MouseLeave += (s, e) => _overlayClose.Start();
            OverlayLayer.MouseEnter += (s, e) => _overlayClose.Stop();
            OverlayLayer.MouseLeave += (s, e) => _overlayClose.Start();
            // A Popup does not follow its owner; recompute its screen position on move/resize.
            LocationChanged += (s, e) => { if (OverlayPopup.IsOpen) RepositionOverlay(); };
            SizeChanged += (s, e) => { if (OverlayPopup.IsOpen) RepositionOverlay(); };
            IsVisibleChanged += (s, e) => { if (!IsVisible) OverlayPopup.IsOpen = false; };
            Deactivated += (s, e) => { if (!OverlayLayer.IsMouseOver) OverlayPopup.IsOpen = false; };
        }

        private System.Windows.Threading.DispatcherTimer _overlayClose;

        /// <summary>Place the popup exactly over the video area in SCREEN coordinates, through
        /// the window's DPI transform (per-monitor DPI misplaces Relative-placed popups).</summary>
        private void RepositionOverlay()
        {
            if (PresentationSource.FromVisual(Root)?.CompositionTarget is not { } ct) return;
            var dip = ct.TransformFromDevice.Transform(Root.PointToScreen(new Point(0, 0)));
            OverlayPopup.HorizontalOffset = dip.X;
            OverlayPopup.VerticalOffset = dip.Y;
        }

        /// <summary>Swapchain (HWND) presenting started: show the host, drop the Image source.</summary>
        public void ShowGpuVideo(int w, int h)
        {
            GpuHost.Visibility = Visibility.Visible;
            VideoImage.Source = null;
            if (w > 0 && h > 0 && (w != _srcW || h != _srcH))
            {
                _srcW = w; _srcH = h;
                FitToStream();
            }
        }

        // ---- content ----------------------------------------------------------------------

        public void SetSource(ImageSource src)
        {
            GpuHost.Visibility = Visibility.Hidden;   // Image-based mode (D3DImage / bitmap / URL)
            VideoImage.Source = src;
            int w = 0, h = 0;
            switch (src)
            {
                case BitmapSource b: w = b.PixelWidth; h = b.PixelHeight; break;
                case System.Windows.Interop.D3DImage d: w = d.PixelWidth; h = d.PixelHeight; break;
            }
            if (w > 0 && h > 0 && (w != _srcW || h != _srcH))
            {
                _srcW = w; _srcH = h;
                FitToStream();
            }
        }

        public void ClearSource()
        {
            VideoImage.Source = null;
            GpuHost.Visibility = Visibility.Hidden;
            _srcW = _srcH = 0;
        }

        public void ApplyRotation(int degrees)
        {
            _rotation = degrees;
            VideoImage.LayoutTransform = degrees == 0
                ? Transform.Identity
                : new RotateTransform(degrees);
            FitToStream();
        }

        public void UpdateInfo(string text) => TxtInfo.Text = text;

        /// <summary>Size the window to the stream's aspect (post-rotation), capped to ~72% of
        /// the current monitor's work area, keeping the window's top-left anchored.</summary>
        private void FitToStream()
        {
            if (_srcW <= 0 || _srcH <= 0) return;
            bool rotated = VideoImage.LayoutTransform is RotateTransform r &&
                           (Math.Abs(r.Angle % 180) > 44);
            double w = rotated ? _srcH : _srcW;
            double h = rotated ? _srcW : _srcH;
            _aspect = w / h;
            if (_isFullscreen) return;

            var area = SystemParameters.WorkArea;
            double maxH = area.Height * 0.72, maxW = area.Width * 0.72;
            double targetH = Math.Min(maxH, h);
            double targetW = targetH * _aspect;
            if (targetW > maxW) { targetW = maxW; targetH = targetW / _aspect; }
            Width = Math.Max(MinWidth, targetW);
            Height = Math.Max(MinHeight, targetH);

            // keep it on-screen
            if (Left + Width > area.Right) Left = Math.Max(area.Left, area.Right - Width);
            if (Top + Height > area.Bottom) Top = Math.Max(area.Top, area.Bottom - Height);
        }

        // ---- aspect-locked resize (WM_SIZING) ----------------------------------------------

        private const int WM_SIZING = 0x0214;
        // WMSZ_* edge codes
        private const int L = 1, R = 2, T = 3, TL = 4, TR = 5, B = 6, BL = 7, BR = 8;

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_SIZING && !_isFullscreen && _srcW > 0)
            {
                var rect = System.Runtime.InteropServices.Marshal.PtrToStructure<Win32Rect>(lParam);
                int edge = wParam.ToInt32();
                double wpx = rect.Right - rect.Left, hpx = rect.Bottom - rect.Top;

                // Which dimension the user is driving decides which one we recompute.
                bool horizontal = edge == L || edge == R;
                if (horizontal) hpx = wpx / _aspect; else wpx = hpx * _aspect;

                switch (edge)
                {
                    case L: rect.Bottom = rect.Top + (int)hpx; break;
                    case R: rect.Bottom = rect.Top + (int)hpx; break;
                    case T: case B: rect.Right = rect.Left + (int)wpx; break;
                    case TL: rect.Left = rect.Right - (int)wpx; rect.Top = rect.Bottom - (int)hpx; break;
                    case TR: rect.Right = rect.Left + (int)wpx; rect.Top = rect.Bottom - (int)hpx; break;
                    case BL: rect.Left = rect.Right - (int)wpx; rect.Bottom = rect.Top + (int)hpx; break;
                    case BR: default: rect.Right = rect.Left + (int)wpx; rect.Bottom = rect.Top + (int)hpx; break;
                }
                System.Runtime.InteropServices.Marshal.StructureToPtr(rect, lParam, false);
                handled = true;
                return (IntPtr)1;
            }
            return IntPtr.Zero;
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct Win32Rect { public int Left, Top, Right, Bottom; }

        // ---- controls ----------------------------------------------------------------------

        private void OnRotate(object sender, RoutedEventArgs e) => RotateRequested?.Invoke();
        private void OnHome(object sender, RoutedEventArgs e) => HomeRequested?.Invoke();
        private void OnLock(object sender, RoutedEventArgs e) => LockRequested?.Invoke();
        private void OnAppSwitcher(object sender, RoutedEventArgs e) => AppSwitcherRequested?.Invoke();

        private void OnPin(object sender, RoutedEventArgs e)
        {
            Topmost = !Topmost;
            _settings.AlwaysOnTop = Topmost;
            UpdatePinGlyph();
        }

        private void UpdatePinGlyph()
        {
            BtnPin.Content = Topmost ? "\uE77A" : "\uE718";   // unpin / pin
            BtnPin.ToolTip = Topmost ? "Stop keeping on top" : "Keep on top";
        }

        private void OnFullscreen(object sender, RoutedEventArgs e) => ToggleFullscreen();

        private void ToggleFullscreen()
        {
            if (!_isFullscreen)
            {
                _preFullscreenBounds = new Rect(Left, Top, Width, Height);
                _isFullscreen = true;
                WindowState = WindowState.Maximized;
            }
            else
            {
                _isFullscreen = false;
                WindowState = WindowState.Normal;
                Left = _preFullscreenBounds.Left; Top = _preFullscreenBounds.Top;
                Width = _preFullscreenBounds.Width; Height = _preFullscreenBounds.Height;
            }
        }

        private void OnHide(object sender, RoutedEventArgs e) => Hide();

        public void SavePlacement()
        {
            if (!_isFullscreen && WindowState == WindowState.Normal)
            {
                _settings.ViewerLeft = Left;
                _settings.ViewerTop = Top;
            }
        }
    }
}
