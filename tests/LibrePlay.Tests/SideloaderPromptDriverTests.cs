using LibrePlay.IosControl.AppleId;
using Xunit;

namespace LibrePlay.Tests
{
    /// <summary>
    /// Sideloader is interactive-only (bare prompts, no newline), so headless driving hinges on
    /// correctly detecting which prompt it's blocked on from streamed stdout. These lock that in
    /// against the verified prompt strings — without needing the (Windows-only, credential-hungry)
    /// binary. Getting this wrong would type a password into the Apple-ID field, so it matters.
    /// </summary>
    public class SideloaderPromptDriverTests
    {
        private const string AppleIdPrompt = "Apple ID: ";
        private const string PasswordPrompt = "Password: ";
        private const string TwoFaPrompt =
            "A code has been sent to your devices, please type it here (type `resend` to resend one): ";

        [Fact]
        public void Detects_Each_Prompt()
        {
            Assert.Equal(SideloaderPrompt.AppleId, SideloaderPromptDriver.Detect(AppleIdPrompt));
            Assert.Equal(SideloaderPrompt.Password, SideloaderPromptDriver.Detect(PasswordPrompt));
            Assert.Equal(SideloaderPrompt.TwoFactorCode, SideloaderPromptDriver.Detect(TwoFaPrompt));
            Assert.Equal(SideloaderPrompt.None, SideloaderPromptDriver.Detect("Teams:\n - `foo`"));
        }

        [Fact]
        public void Password_Prompt_Is_Not_Misread_As_AppleId()
        {
            // Both can be in the buffer after the Apple ID was echoed; the LIVE prompt is the last.
            var buffer = AppleIdPrompt + "me@example.com\n" + PasswordPrompt;
            Assert.Equal(SideloaderPrompt.Password, SideloaderPromptDriver.Detect(buffer));
        }

        [Fact]
        public void TwoFactor_Wins_When_It_Is_The_Latest_Prompt()
        {
            var buffer = AppleIdPrompt + "me@example.com\n" + PasswordPrompt + "\n" + TwoFaPrompt;
            Assert.Equal(SideloaderPrompt.TwoFactorCode, SideloaderPromptDriver.Detect(buffer));
        }

        [Fact]
        public void MarkAnswered_Stops_The_Same_Prompt_Refiring()
        {
            var d = new SideloaderPromptDriver();
            // Sideloader streams the Apple ID prompt in pieces (no newline until we answer).
            Assert.Equal(SideloaderPrompt.None, d.Feed("Apple "));
            Assert.Equal(SideloaderPrompt.AppleId, d.Feed("ID: "));
            d.MarkAnswered();
            // After we answer, the same text must not re-trigger; only NEW output counts.
            Assert.Equal(SideloaderPrompt.None, d.Feed(""));
            Assert.Equal(SideloaderPrompt.Password, d.Feed("me@example.com\nPassword: "));
            d.MarkAnswered();
            Assert.Equal(SideloaderPrompt.None, d.Feed("\n"));
        }

        [Fact]
        public void Full_Login_Sequence_In_Order()
        {
            var d = new SideloaderPromptDriver();
            Assert.Equal(SideloaderPrompt.AppleId, d.Feed("Apple ID: "));
            d.MarkAnswered();
            Assert.Equal(SideloaderPrompt.Password, d.Feed("me@example.com\nPassword: "));
            d.MarkAnswered();
            Assert.Equal(SideloaderPrompt.TwoFactorCode, d.Feed(
                "\nA code has been sent to your devices, please type it here (type `resend` to resend one): "));
            d.MarkAnswered();
            // 2FA accepted, teams print — no more prompts.
            Assert.Equal(SideloaderPrompt.None, d.Feed("\nTeams:\n - `Joe (Personal Team)`, with ID `ABCDE12345`.\n"));
        }

        [Fact]
        public void Failure_Summary_Picks_The_Telling_Line()
        {
            var msg = SideloaderClient.SummariseFailure(
                "Apple ID: \nPassword: \nYour Apple ID or password was incorrect.\n", "");
            Assert.Contains("incorrect", msg);
        }
    }
}
