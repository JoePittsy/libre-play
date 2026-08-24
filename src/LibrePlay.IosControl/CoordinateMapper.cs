using System;

namespace LibrePlay.IosControl
{
    /// <summary>
    /// Pure math for turning a mouse position on the viewer into WDA screen points.
    ///
    /// Chain: viewer-local DIPs → displayed-video rect (uniform fit, letterbox-aware)
    /// → un-rotate the manual viewer rotation → normalized stream coordinates →
    /// WDA points (from /session/{id}/window/size).
    ///
    /// The AirPlay stream follows the phone's real orientation and so does WDA's
    /// window/size, so normalized stream coords scale directly to points. The only
    /// rotation to invert is the viewer's *manual* rotate button (a LayoutTransform,
    /// clockwise), which exists purely on the PC side.
    /// </summary>
    public static class CoordinateMapper
    {
        /// <summary>The rectangle (in viewer coordinates) the video actually occupies —
        /// uniform fit of the post-rotation stream into the viewer, centered.</summary>
        public static bool TryGetVideoRect(double viewerW, double viewerH,
            int streamW, int streamH, int rotationDegrees,
            out double rx, out double ry, out double rw, out double rh)
        {
            rx = ry = rw = rh = 0;
            if (viewerW <= 0 || viewerH <= 0 || streamW <= 0 || streamH <= 0) return false;

            bool swapped = NormalizeRotation(rotationDegrees) % 180 != 0;
            double dw = swapped ? streamH : streamW;
            double dh = swapped ? streamW : streamH;

            double scale = Math.Min(viewerW / dw, viewerH / dh);
            rw = dw * scale;
            rh = dh * scale;
            rx = (viewerW - rw) / 2.0;
            ry = (viewerH - rh) / 2.0;
            return true;
        }

        /// <summary>
        /// Map a viewer-local point to WDA points. Returns false when the point lands in
        /// the letterbox bars or outside the viewer (callers must swallow the input, not
        /// clamp it — a click on a black bar is not a tap on the screen edge).
        /// </summary>
        public static bool TryMap(double vx, double vy, double viewerW, double viewerH,
            int streamW, int streamH, int rotationDegrees, double pointsW, double pointsH,
            out double px, out double py)
        {
            px = py = 0;
            if (pointsW <= 0 || pointsH <= 0) return false;
            if (!TryGetVideoRect(viewerW, viewerH, streamW, streamH, rotationDegrees,
                    out var rx, out var ry, out var rw, out var rh)) return false;
            if (vx < rx || vx > rx + rw || vy < ry || vy > ry + rh) return false;

            // Normalized position within the displayed (possibly rotated) video.
            double u = (vx - rx) / rw;
            double v = (vy - ry) / rh;

            // Invert the manual clockwise rotation back into stream space.
            // Forward maps (stream sx,sy → displayed u,v):
            //   90°:  (u,v) = (1-sy, sx)      180°: (u,v) = (1-sx, 1-sy)
            //   270°: (u,v) = (sy, 1-sx)
            double sx, sy;
            switch (NormalizeRotation(rotationDegrees))
            {
                case 90: sx = v; sy = 1 - u; break;
                case 180: sx = 1 - u; sy = 1 - v; break;
                case 270: sx = 1 - v; sy = u; break;
                default: sx = u; sy = v; break;
            }

            px = sx * pointsW;
            py = sy * pointsH;
            return true;
        }

        /// <summary>Streams and window/size should agree on orientation; a mismatch means
        /// the cached window size is stale (phone rotated) and must be re-queried.</summary>
        public static bool AspectsAgree(int streamW, int streamH, double pointsW, double pointsH,
            double tolerance = 0.05)
        {
            if (streamW <= 0 || streamH <= 0 || pointsW <= 0 || pointsH <= 0) return false;
            // Same orientation is the load-bearing check; exact ratios differ slightly
            // (stream crops/pads to encoder-friendly dimensions).
            bool streamPortrait = streamH >= streamW;
            bool pointsPortrait = pointsH >= pointsW;
            if (streamPortrait != pointsPortrait) return false;
            double rs = (double)streamW / streamH;
            double rp = pointsW / pointsH;
            return Math.Abs(rs - rp) / rp <= Math.Max(tolerance, 0.0);
        }

        /// <summary>Snap to the nearest of 0/90/180/270 (the viewer only ever sets those).</summary>
        public static int NormalizeRotation(int degrees)
        {
            int d = degrees % 360;
            if (d < 0) d += 360;
            return (int)(Math.Round(d / 90.0) * 90) % 360;
        }
    }
}
