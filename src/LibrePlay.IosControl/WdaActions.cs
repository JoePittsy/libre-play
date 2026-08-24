using System;
using System.Collections.Generic;
using System.Text.Json;

namespace LibrePlay.IosControl
{
    /// <summary>One sampled waypoint of a drag: move to (X, Y) over DurationMs.</summary>
    public readonly struct DragPoint
    {
        public double X { get; }
        public double Y { get; }
        public int DurationMs { get; }
        public DragPoint(double x, double y, int durationMs) { X = x; Y = y; DurationMs = durationMs; }
    }

    /// <summary>
    /// Builds W3C pointer-action payloads for POST /session/{id}/actions. Kept as a pure
    /// JSON builder (no HTTP) so payload shapes are unit-testable. Coordinates are WDA
    /// points, already mapped by <see cref="CoordinateMapper"/>.
    /// </summary>
    public static class WdaActions
    {
        /// <summary>Tap: move → down → brief pause → up.</summary>
        public static string Tap(double x, double y, int holdMs = 50) =>
            Build(w =>
            {
                Move(w, x, y, 0);
                Down(w);
                Pause(w, holdMs);
                Up(w);
            });

        /// <summary>Long-press (context menus, app-icon actions).</summary>
        public static string LongPress(double x, double y, int holdMs = 600) => Tap(x, y, holdMs);

        /// <summary>Double-tap: two quick taps at the same point in one dispatch.</summary>
        public static string DoubleTap(double x, double y) =>
            Build(w =>
            {
                Move(w, x, y, 0);
                Down(w); Pause(w, 40); Up(w);
                Pause(w, 80);
                Down(w); Pause(w, 40); Up(w);
            });

        /// <summary>Drag: down at the first point, then timed moves along the (pre-sampled,
        /// segment-batched) path, then up. One HTTP call for the whole gesture.</summary>
        public static string Drag(double startX, double startY, IReadOnlyList<DragPoint> path,
            int pressMs = 80)
        {
            if (path == null || path.Count == 0)
                throw new ArgumentException("Drag needs at least one waypoint.", nameof(path));
            return Build(w =>
            {
                Move(w, startX, startY, 0);
                Down(w);
                Pause(w, pressMs);
                foreach (var p in path)
                    Move(w, p.X, p.Y, Math.Max(1, p.DurationMs));
                Up(w);
            });
        }

        /// <summary>Swipe: a two-point flick — fast enough that iOS reads it as a scroll,
        /// slow enough that XCUITest doesn't drop it.</summary>
        public static string Swipe(double fromX, double fromY, double toX, double toY, int durationMs = 250) =>
            Drag(fromX, fromY, new[] { new DragPoint(toX, toY, Math.Max(50, durationMs)) }, pressMs: 30);

        /// <summary>Sample a raw mouse trail into at most <paramref name="maxSegments"/>
        /// waypoints with proportional durations — never one HTTP move per pixel.</summary>
        public static List<DragPoint> SamplePath(IReadOnlyList<(double X, double Y)> trail,
            int totalDurationMs, int maxSegments = 12)
        {
            var result = new List<DragPoint>();
            if (trail == null || trail.Count == 0) return result;
            int segments = Math.Min(Math.Max(1, maxSegments), trail.Count);
            int per = Math.Max(1, totalDurationMs / segments);
            for (int i = 1; i <= segments; i++)
            {
                int idx = (int)Math.Round((double)i / segments * (trail.Count - 1));
                var (x, y) = trail[idx];
                result.Add(new DragPoint(x, y, per));
            }
            return result;
        }

        // ---- writer plumbing ----------------------------------------------------------

        private static string Build(Action<Utf8JsonWriter> body)
        {
            using var ms = new System.IO.MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteStartArray("actions");
                w.WriteStartObject();
                w.WriteString("type", "pointer");
                w.WriteString("id", "finger1");
                w.WriteStartObject("parameters");
                w.WriteString("pointerType", "touch");
                w.WriteEndObject();
                w.WriteStartArray("actions");
                body(w);
                w.WriteEndArray();
                w.WriteEndObject();
                w.WriteEndArray();
                w.WriteEndObject();
            }
            return System.Text.Encoding.UTF8.GetString(ms.ToArray());
        }

        private static void Move(Utf8JsonWriter w, double x, double y, int durationMs)
        {
            w.WriteStartObject();
            w.WriteString("type", "pointerMove");
            w.WriteNumber("duration", durationMs);
            w.WriteNumber("x", Math.Round(x, 1));
            w.WriteNumber("y", Math.Round(y, 1));
            w.WriteEndObject();
        }

        private static void Down(Utf8JsonWriter w)
        {
            w.WriteStartObject();
            w.WriteString("type", "pointerDown");
            w.WriteNumber("button", 0);
            w.WriteEndObject();
        }

        private static void Up(Utf8JsonWriter w)
        {
            w.WriteStartObject();
            w.WriteString("type", "pointerUp");
            w.WriteNumber("button", 0);
            w.WriteEndObject();
        }

        private static void Pause(Utf8JsonWriter w, int durationMs)
        {
            w.WriteStartObject();
            w.WriteString("type", "pause");
            w.WriteNumber("duration", durationMs);
            w.WriteEndObject();
        }
    }
}
