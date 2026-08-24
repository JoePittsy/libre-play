using System.Text.Json;
using LibrePlay.IosControl;
using Xunit;

namespace LibrePlay.Tests
{
    /// <summary>
    /// WebDriver envelope contract ({"value":…} / {"value":{"error":…}}) and the W3C
    /// pointer-action payload shapes WDA expects — these are the wire formats input
    /// dispatch depends on, verified without a phone.
    /// </summary>
    public class WdaProtocolTests
    {
        // ---- envelope -------------------------------------------------------------------

        [Fact]
        public void Unwrap_Returns_Value_And_SessionId()
        {
            var v = WdaEnvelope.Unwrap(
                "{\"value\":{\"ready\":true},\"sessionId\":\"ABC-123\"}", out var sid);
            Assert.Equal("ABC-123", sid);
            Assert.True(v.GetProperty("ready").GetBoolean());
        }

        [Fact]
        public void Unwrap_Throws_Typed_Error_For_WebDriver_Failure()
        {
            var ex = Assert.Throws<WdaException>(() => WdaEnvelope.Unwrap(
                "{\"value\":{\"error\":\"invalid session id\"," +
                "\"message\":\"Session does not exist\",\"traceback\":\"\"}}", out _));
            Assert.Equal("invalid session id", ex.ErrorCode);
            Assert.Contains("does not exist", ex.Message);
        }

        [Fact]
        public void Unwrap_Survives_Error_Without_Message()
        {
            var ex = Assert.Throws<WdaException>(() => WdaEnvelope.Unwrap(
                "{\"value\":{\"error\":\"unexpected alert open\"}}", out _));
            Assert.Equal("unexpected alert open", ex.ErrorCode);
        }

        [Theory]
        [InlineData("")]
        [InlineData("<html>nginx 502</html>")]
        [InlineData("{\"noValue\":1}")]
        public void Unwrap_Rejects_Garbage_Bodies(string body)
        {
            Assert.Throws<WdaException>(() => WdaEnvelope.Unwrap(body, out _));
        }

        [Fact]
        public void Unwrap_Passes_Through_Scalar_Values()
        {
            // GET /screenshot returns a bare base64 string as the value.
            var v = WdaEnvelope.Unwrap("{\"value\":\"aGVsbG8=\"}", out _);
            Assert.Equal(JsonValueKind.String, v.ValueKind);
            Assert.Equal("aGVsbG8=", v.GetString());
        }

        // ---- W3C actions ------------------------------------------------------------------

        private static JsonElement FingerActions(string payload)
        {
            var doc = JsonDocument.Parse(payload);
            var pointer = doc.RootElement.GetProperty("actions")[0];
            Assert.Equal("pointer", pointer.GetProperty("type").GetString());
            Assert.Equal("touch", pointer.GetProperty("parameters").GetProperty("pointerType").GetString());
            return pointer.GetProperty("actions").Clone();
        }

        [Fact]
        public void Tap_Is_Move_Down_Pause_Up()
        {
            var a = FingerActions(WdaActions.Tap(195, 422));
            Assert.Equal(4, a.GetArrayLength());
            Assert.Equal("pointerMove", a[0].GetProperty("type").GetString());
            Assert.Equal(195, a[0].GetProperty("x").GetDouble(), 1);
            Assert.Equal(422, a[0].GetProperty("y").GetDouble(), 1);
            Assert.Equal(0, a[0].GetProperty("duration").GetInt32());
            Assert.Equal("pointerDown", a[1].GetProperty("type").GetString());
            Assert.Equal("pause", a[2].GetProperty("type").GetString());
            Assert.Equal("pointerUp", a[3].GetProperty("type").GetString());
        }

        [Fact]
        public void Drag_Batches_Whole_Gesture_Into_One_Payload()
        {
            var path = new[] { new DragPoint(120, 300, 80), new DragPoint(140, 200, 80), new DragPoint(160, 100, 80) };
            var a = FingerActions(WdaActions.Drag(100, 400, path));
            // move, down, pause, 3 timed moves, up = 7 steps, ONE http call.
            Assert.Equal(7, a.GetArrayLength());
            Assert.Equal(80, a[4].GetProperty("duration").GetInt32());
            Assert.Equal(160, a[5].GetProperty("x").GetDouble(), 1);
            Assert.Equal("pointerUp", a[6].GetProperty("type").GetString());
        }

        [Fact]
        public void SamplePath_Never_Exceeds_MaxSegments()
        {
            var trail = new System.Collections.Generic.List<(double, double)>();
            for (int i = 0; i < 500; i++) trail.Add((i, i * 2));   // one event per pixel
            var sampled = WdaActions.SamplePath(trail, 400, maxSegments: 12);
            Assert.Equal(12, sampled.Count);
            // Last waypoint is the trail's real endpoint — a drag must land where the mouse did.
            Assert.Equal(499, sampled[sampled.Count - 1].X, 1);
        }

        [Fact]
        public void SamplePath_Short_Trail_Keeps_All_Points()
        {
            var sampled = WdaActions.SamplePath(
                new[] { (10.0, 10.0), (20.0, 20.0), (30.0, 30.0) }, 300, maxSegments: 12);
            Assert.Equal(3, sampled.Count);
            Assert.Equal(30, sampled[2].X, 1);
        }

        [Fact]
        public void Swipe_Has_Duration_For_Momentum()
        {
            var a = FingerActions(WdaActions.Swipe(200, 600, 200, 300, 250));
            // The single move segment carries the swipe duration — 0ms would teleport,
            // which iOS reads as nothing at all.
            Assert.Equal(250, a[3].GetProperty("duration").GetInt32());
        }
    }
}
