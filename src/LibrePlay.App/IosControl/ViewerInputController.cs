using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using LibrePlay.IosControl;

namespace LibrePlay.App.IosControl
{
    /// <summary>
    /// Turns mouse/keyboard activity over the AirPlay viewer into WDA gestures. Input is
    /// AUTO: whenever remote control is connected, clicks/drags/scroll/keys go to the phone.
    /// Hold <c>Alt</c> to fall back to the window's own behaviour (drag-to-move,
    /// double-click fullscreen) without leaving control mode.
    ///
    /// It listens on the viewer's PREVIEW events and marks them handled when it consumes
    /// one, which cleanly suppresses the window's move/fullscreen handlers. When control is
    /// down (WDA unavailable) it consumes nothing, so the viewer behaves exactly as it does
    /// today — the AirPlay path is never blocked.
    /// </summary>
    public sealed class ViewerInputController
    {
        private readonly ViewerWindow _viewer;
        private readonly IosControlSession _session;

        private bool _dragging;
        private Point _downPos;
        private readonly List<(double X, double Y)> _trail = new List<(double, double)>();
        private readonly Stopwatch _dragClock = new Stopwatch();
        private const double DragThreshold = 6.0;   // DIPs before a press becomes a drag

        public ViewerInputController(ViewerWindow viewer, IosControlSession session)
        {
            _viewer = viewer;
            _session = session;

            _viewer.PreviewMouseLeftButtonDown += OnDown;
            _viewer.PreviewMouseMove += OnMove;
            _viewer.PreviewMouseLeftButtonUp += OnUp;
            _viewer.PreviewMouseWheel += OnWheel;
            _viewer.PreviewMouseRightButtonUp += OnRightUp;
            _viewer.PreviewTextInput += OnTextInput;
            _viewer.PreviewKeyDown += OnKeyDown;
        }

        private bool Active => _session != null && _session.CanSendInput &&
                               (Keyboard.Modifiers & ModifierKeys.Alt) == 0;

        /// <summary>Map a viewer-relative point to WDA points; false = off-screen/letterbox.</summary>
        private bool Map(Point p, out double px, out double py)
        {
            px = py = 0;
            var (pw, ph) = _session.PointsSize;
            return CoordinateMapper.TryMap(p.X, p.Y,
                _viewer.VideoArea.ActualWidth, _viewer.VideoArea.ActualHeight,
                _viewer.StreamWidth, _viewer.StreamHeight, _viewer.RotationDegrees, pw, ph,
                out px, out py);
        }

        private void OnDown(object sender, MouseButtonEventArgs e)
        {
            if (!Active) return;
            // Double-click → double-tap and stop; single press starts a possible drag.
            if (e.ClickCount == 2)
            {
                if (Map(e.GetPosition(_viewer.VideoArea), out var dx, out var dy))
                    _ = _session.DoubleTapAsync(dx, dy);
                e.Handled = true;
                _dragging = false;
                return;
            }
            _downPos = e.GetPosition(_viewer.VideoArea);
            _dragging = true;
            _trail.Clear();
            _trail.Add((_downPos.X, _downPos.Y));
            _dragClock.Restart();
            e.Handled = true;   // suppress window DragMove
        }

        private void OnMove(object sender, MouseEventArgs e)
        {
            if (!_dragging) return;
            if (e.LeftButton != MouseButtonState.Pressed) { _dragging = false; return; }
            var p = e.GetPosition(_viewer.VideoArea);
            _trail.Add((p.X, p.Y));
            e.Handled = true;
        }

        private void OnUp(object sender, MouseButtonEventArgs e)
        {
            if (!_dragging) return;
            _dragging = false;
            _dragClock.Stop();
            e.Handled = true;

            var up = e.GetPosition(_viewer.VideoArea);
            double moved = (up - _downPos).Length;

            if (moved < DragThreshold)
            {
                if (Map(_downPos, out var tx, out var ty)) _ = _session.TapAsync(tx, ty);
                return;
            }

            // A drag: map every sampled waypoint, batch into one gesture. Points that fall
            // in the letterbox are dropped; we still need a valid start and end.
            if (!Map(_downPos, out var sx, out var sy)) return;
            int ms = Math.Max(50, (int)_dragClock.ElapsedMilliseconds);
            var sampled = WdaActions.SamplePath(_trail, ms);
            var path = new List<DragPoint>();
            foreach (var s in sampled)
                if (CoordinateMapper.TryMap(s.X, s.Y,
                        _viewer.VideoArea.ActualWidth, _viewer.VideoArea.ActualHeight,
                        _viewer.StreamWidth, _viewer.StreamHeight, _viewer.RotationDegrees,
                        _session.PointsSize.W, _session.PointsSize.H, out var mx, out var my))
                    path.Add(new DragPoint(mx, my, s.DurationMs));
            if (path.Count > 0) _ = _session.DragAsync(sx, sy, path);
        }

        private void OnWheel(object sender, MouseWheelEventArgs e)
        {
            if (!Active) return;
            if (!Map(e.GetPosition(_viewer.VideoArea), out var cx, out var cy)) return;
            e.Handled = true;

            // Wheel up = content moves up = swipe UP (finger from lower to higher). Scale the
            // notch to a comfortable swipe distance in points, clamped to the screen.
            var (_, ph) = _session.PointsSize;
            double dist = Math.Min(ph * 0.5, Math.Abs(e.Delta) / 120.0 * (ph * 0.28));
            double from = cy, to = e.Delta > 0 ? cy - dist : cy + dist;
            to = Math.Max(1, Math.Min(ph - 1, to));
            _ = _session.SwipeAsync(cx, from, cx, to, 220);
        }

        private void OnRightUp(object sender, MouseButtonEventArgs e)
        {
            if (!Active) return;
            if (Map(e.GetPosition(_viewer.VideoArea), out var px, out var py))
            {
                _ = _session.LongPressAsync(px, py);   // right-click = long-press (context menus)
                e.Handled = true;
            }
        }

        private void OnTextInput(object sender, TextCompositionEventArgs e)
        {
            if (!Active || string.IsNullOrEmpty(e.Text)) return;
            _ = _session.SendTextAsync(e.Text);
            e.Handled = true;
        }

        private void OnKeyDown(object sender, KeyEventArgs e)
        {
            if (!Active) return;
            // Keys that don't arrive as TextInput: Backspace (\b), Enter (\n). WDA's
            // send-keys understands these control chars.
            switch (e.Key)
            {
                case Key.Back: _ = _session.SendTextAsync("\b"); e.Handled = true; break;
                case Key.Enter: _ = _session.SendTextAsync("\n"); e.Handled = true; break;
            }
        }
    }
}
