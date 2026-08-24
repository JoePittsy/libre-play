using System;

namespace LibrePlay.IosControl.AppleId
{
    public enum SideloaderPrompt
    {
        None,
        AppleId,
        Password,
        TwoFactorCode,
    }

    /// <summary>
    /// Sideloader's CLI is interactive-only: it writes bare prompts (no trailing newline) to
    /// stdout and reads the answer from stdin. To drive it headlessly we accumulate stdout and
    /// detect which prompt it's currently blocked on. This class is the pure detector — no I/O —
    /// so the (fiddly, easy-to-get-wrong) prompt matching is unit-testable without the binary.
    ///
    /// Verified prompt strings (Sideloader frontends/cli, cli_frontend.d):
    ///   "Apple ID: "
    ///   "Password: "            (getpass on Unix; on Windows a plain readln with a warning)
    ///   "A code has been sent to your devices, please type it here (type `resend` to resend one): "
    /// </summary>
    public sealed class SideloaderPromptDriver
    {
        private readonly System.Text.StringBuilder _buffer = new System.Text.StringBuilder();
        private int _consumed;   // length already attributed to an answered prompt

        /// <summary>Feed newly-read stdout text; returns the prompt now awaiting an answer
        /// (None if the tail isn't a recognised prompt yet — keep reading).</summary>
        public SideloaderPrompt Feed(string chunk)
        {
            if (!string.IsNullOrEmpty(chunk)) _buffer.Append(chunk);
            return Current();
        }

        /// <summary>The prompt the unconsumed tail is asking for, if any.</summary>
        public SideloaderPrompt Current()
        {
            // Only look at text past what a previous answer already accounted for, so the same
            // prompt isn't detected twice and an earlier "Apple ID:" doesn't re-fire after login.
            string tail = _buffer.ToString(_consumed, _buffer.Length - _consumed);
            return Detect(tail);
        }

        /// <summary>Mark the current prompt answered — advances past it so the next Feed looks
        /// only at output produced after our answer.</summary>
        public void MarkAnswered()
        {
            _consumed = _buffer.Length;
        }

        /// <summary>Static, position-independent classifier used by Current() and by tests.
        /// Matches the LAST recognised prompt in the tail (Sideloader emits one at a time, and
        /// the most recent is the one blocking on input).</summary>
        public static SideloaderPrompt Detect(string tail)
        {
            if (string.IsNullOrEmpty(tail)) return SideloaderPrompt.None;

            int twofa = LastIndexOf(tail, "please type it here");
            int pwd = LastIndexOf(tail, "Password:");
            int appleId = LastIndexOf(tail, "Apple ID:");

            // Whichever prompt appears latest in the stream is the live one.
            int max = Math.Max(twofa, Math.Max(pwd, appleId));
            if (max < 0) return SideloaderPrompt.None;
            if (max == twofa) return SideloaderPrompt.TwoFactorCode;
            if (max == pwd) return SideloaderPrompt.Password;
            return SideloaderPrompt.AppleId;
        }

        private static int LastIndexOf(string s, string needle) =>
            s.LastIndexOf(needle, StringComparison.OrdinalIgnoreCase);

        /// <summary>Full accumulated output — for diagnostics/error reporting.</summary>
        public string Transcript => _buffer.ToString();
    }
}
