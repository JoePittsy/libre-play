using System;
using System.Text.Json;

namespace LibrePlay.IosControl
{
    /// <summary>A WDA/WebDriver call failed at the protocol level (the HTTP layer worked,
    /// the phone said no). Carries the WebDriver error code so rejected surfaces
    /// (passcode, Apple Pay, DRM) can be reported without tearing the session down.</summary>
    public sealed class WdaException : Exception
    {
        public string ErrorCode { get; }
        public WdaException(string errorCode, string message) : base(message) => ErrorCode = errorCode ?? "";
    }

    /// <summary>
    /// The WebDriver response envelope: {"value": ..., "sessionId": "..."} on success,
    /// {"value": {"error": "...", "message": "...", "traceback": "..."}} on failure
    /// (usually with HTTP 500, but we parse the body regardless of status code).
    /// </summary>
    public static class WdaEnvelope
    {
        /// <summary>Parse a response body; throws <see cref="WdaException"/> if the value
        /// carries a WebDriver error. Returns the (cloned) value element and session id.</summary>
        public static JsonElement Unwrap(string json, out string sessionId)
        {
            sessionId = null;
            if (string.IsNullOrWhiteSpace(json))
                throw new WdaException("empty response", "WDA returned an empty body.");

            JsonDocument doc;
            try { doc = JsonDocument.Parse(json); }
            catch (JsonException ex)
            {
                throw new WdaException("invalid json", $"WDA returned non-JSON: {Truncate(json)} ({ex.Message})");
            }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("value", out var value))
                    throw new WdaException("malformed envelope", $"No \"value\" in WDA response: {Truncate(json)}");

                if (root.TryGetProperty("sessionId", out var sid) && sid.ValueKind == JsonValueKind.String)
                    sessionId = sid.GetString();

                if (value.ValueKind == JsonValueKind.Object &&
                    value.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String)
                {
                    string msg = value.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                        ? m.GetString() : "(no message)";
                    throw new WdaException(err.GetString(), msg);
                }

                return value.Clone();
            }
        }

        private static string Truncate(string s) => s.Length <= 200 ? s : s.Substring(0, 200) + "…";
    }
}
