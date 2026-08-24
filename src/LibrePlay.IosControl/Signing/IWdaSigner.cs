using System;
using System.Threading;
using System.Threading.Tasks;

namespace LibrePlay.IosControl.Signing
{
    public sealed class SignResult
    {
        public bool Success { get; set; }
        public string SignedIpaPath { get; set; }
        public string BundleId { get; set; }
        public DateTime? SignatureExpiresUtc { get; set; }
        public string Detail { get; set; }
    }

    /// <summary>
    /// Produces an installable, signed WebDriverAgent IPA. Two planned backends:
    ///
    ///  A. <see cref="ZsignWdaSigner"/> (implemented): user-supplied .p12 + .mobileprovision,
    ///     re-signed locally with the bundled zsign. Paid account = yearly touch;
    ///     free account = 7-day expiry surfaced in the UI.
    ///
    ///  B. <see cref="AppleIdSigner"/> (scaffold only): AltServer-style in-app Apple ID
    ///     login with automatic cert/profile issue and refresh. See
    ///     docs/ios-control-backend-b.md for the feasibility assessment.
    ///
    /// Implementations must be idempotent — "Repair/Reinstall WDA" simply calls
    /// SignAsync again on the pristine bundled IPA.
    /// </summary>
    public interface IWdaSigner
    {
        string DisplayName { get; }
        /// <summary>Re-sign the pristine WDA IPA into <paramref name="outputIpaPath"/>.</summary>
        Task<SignResult> SignAsync(string sourceIpaPath, string outputIpaPath, CancellationToken ct = default);
        /// <summary>When the current signature runs out (drives the UI countdown), or null if unknown.</summary>
        DateTime? SignatureExpiresUtc { get; }
    }

    /// <summary>
    /// Backend B placeholder: full Apple ID login (AltSign / SideStore's apple-private-apis
    /// approach) with anisette + 2FA and scheduled re-sign before the 7-day expiry.
    /// NOT implemented — see docs/ios-control-backend-b.md for why (anisette provisioning on
    /// Windows is the blocker) and what a real implementation would wrap. The interface is in
    /// place so the orchestrator and wizard need no changes when it lands.
    /// </summary>
    public sealed class AppleIdSigner : IWdaSigner
    {
        public string DisplayName => "Apple ID (automatic, not yet available)";
        public DateTime? SignatureExpiresUtc => null;

        public Task<SignResult> SignAsync(string sourceIpaPath, string outputIpaPath, CancellationToken ct = default) =>
            Task.FromResult(new SignResult
            {
                Success = false,
                Detail = "Apple ID signing isn't implemented yet — use a .p12 + .mobileprovision " +
                         "identity (see the README's signing guide).",
            });
    }
}
