using LibrePlay.IosControl;
using Xunit;

namespace LibrePlay.Tests
{
    /// <summary>
    /// Locks in the input-mapping contract: viewer DIPs → displayed-video rect (uniform
    /// fit, centered) → inverse of the manual viewer rotation → normalized stream coords
    /// → WDA points. Letterbox clicks must be REJECTED, not clamped — a click on a black
    /// bar is not a tap at the screen edge.
    /// </summary>
    public class CoordinateMapperTests
    {
        // Portrait iPhone stream (886×1920 px) shown 1:1-aspect in a 443×960 viewer,
        // WDA reports 393×852 points.
        private const int StreamW = 886, StreamH = 1920;
        private const double PointsW = 393, PointsH = 852;

        [Fact]
        public void Center_Maps_To_Center()
        {
            Assert.True(CoordinateMapper.TryMap(221.5, 480, 443, 960,
                StreamW, StreamH, 0, PointsW, PointsH, out var px, out var py));
            Assert.Equal(PointsW / 2, px, 1);
            Assert.Equal(PointsH / 2, py, 1);
        }

        [Fact]
        public void Corners_Map_To_Corners()
        {
            Assert.True(CoordinateMapper.TryMap(0, 0, 443, 960,
                StreamW, StreamH, 0, PointsW, PointsH, out var px, out var py));
            Assert.Equal(0, px, 1);
            Assert.Equal(0, py, 1);

            Assert.True(CoordinateMapper.TryMap(443, 960, 443, 960,
                StreamW, StreamH, 0, PointsW, PointsH, out px, out py));
            Assert.Equal(PointsW, px, 1);
            Assert.Equal(PointsH, py, 1);
        }

        [Fact]
        public void Fullscreen_Letterbox_Is_Rejected_Not_Clamped()
        {
            // Portrait stream on a 1920×1080 landscape monitor: video occupies a centered
            // 498.28-wide column ((886/1920)*1080); clicks in the side bars must not map.
            double viewerW = 1920, viewerH = 1080;
            Assert.False(CoordinateMapper.TryMap(100, 540, viewerW, viewerH,
                StreamW, StreamH, 0, PointsW, PointsH, out _, out _));
            Assert.False(CoordinateMapper.TryMap(1820, 540, viewerW, viewerH,
                StreamW, StreamH, 0, PointsW, PointsH, out _, out _));

            // Dead center still maps to the middle of the screen.
            Assert.True(CoordinateMapper.TryMap(960, 540, viewerW, viewerH,
                StreamW, StreamH, 0, PointsW, PointsH, out var px, out var py));
            Assert.Equal(PointsW / 2, px, 1);
            Assert.Equal(PointsH / 2, py, 1);
        }

        [Fact]
        public void Letterbox_Rect_Is_Centered_Uniform_Fit()
        {
            Assert.True(CoordinateMapper.TryGetVideoRect(1920, 1080, StreamW, StreamH, 0,
                out var rx, out var ry, out var rw, out var rh));
            Assert.Equal(1080, rh, 1);
            Assert.Equal(1080 * (double)StreamW / StreamH, rw, 1);
            Assert.Equal((1920 - rw) / 2, rx, 1);
            Assert.Equal(0, ry, 1);
        }

        // ---- manual rotation ---------------------------------------------------------
        // The viewer's rotate button is a clockwise LayoutTransform; the mapper must undo
        // it. Verified by round-tripping a known stream point through the forward
        // transform and asserting the mapper lands back on it.

        [Theory]
        [InlineData(90)]
        [InlineData(180)]
        [InlineData(270)]
        public void Rotation_Inverts_Correctly(int degrees)
        {
            // Stream point 25% across, 10% down — visually distinctive under rotation.
            double sx = 0.25, sy = 0.10;

            // Forward transform (stream normalized → displayed normalized), clockwise.
            double u, v;
            switch (degrees)
            {
                case 90: u = 1 - sy; v = sx; break;
                case 180: u = 1 - sx; v = 1 - sy; break;
                default: u = sy; v = 1 - sx; break;   // 270
            }

            // Displayed dims swap for 90/270; viewer sized exactly to the displayed video.
            double viewerW = degrees % 180 != 0 ? StreamH : StreamW;
            double viewerH = degrees % 180 != 0 ? StreamW : StreamH;

            Assert.True(CoordinateMapper.TryMap(u * viewerW, v * viewerH, viewerW, viewerH,
                StreamW, StreamH, degrees, PointsW, PointsH, out var px, out var py));
            Assert.Equal(sx * PointsW, px, 1);
            Assert.Equal(sy * PointsH, py, 1);
        }

        [Fact]
        public void Rotated_90_Center_Edges()
        {
            // 90° CW: the stream's top-left corner is displayed at the top-RIGHT.
            double viewerW = StreamH, viewerH = StreamW;
            Assert.True(CoordinateMapper.TryMap(viewerW, 0, viewerW, viewerH,
                StreamW, StreamH, 90, PointsW, PointsH, out var px, out var py));
            Assert.Equal(0, px, 1);
            Assert.Equal(0, py, 1);
        }

        // ---- guards -------------------------------------------------------------------

        [Fact]
        public void Zero_Sizes_Are_Rejected()
        {
            Assert.False(CoordinateMapper.TryMap(1, 1, 0, 0, StreamW, StreamH, 0, PointsW, PointsH, out _, out _));
            Assert.False(CoordinateMapper.TryMap(1, 1, 443, 960, 0, 0, 0, PointsW, PointsH, out _, out _));
            Assert.False(CoordinateMapper.TryMap(1, 1, 443, 960, StreamW, StreamH, 0, 0, 0, out _, out _));
        }

        [Fact]
        public void AspectsAgree_Detects_Orientation_Mismatch()
        {
            // Portrait stream vs portrait points: fine (encoder padding tolerance).
            Assert.True(CoordinateMapper.AspectsAgree(StreamW, StreamH, PointsW, PointsH));
            // Phone rotated to landscape but window/size still cached portrait: stale.
            Assert.False(CoordinateMapper.AspectsAgree(StreamH, StreamW, PointsW, PointsH));
        }

        [Fact]
        public void NormalizeRotation_Snaps_And_Wraps()
        {
            Assert.Equal(0, CoordinateMapper.NormalizeRotation(360));
            Assert.Equal(270, CoordinateMapper.NormalizeRotation(-90));
            Assert.Equal(90, CoordinateMapper.NormalizeRotation(450));
            Assert.Equal(90, CoordinateMapper.NormalizeRotation(100));
        }
    }
}
