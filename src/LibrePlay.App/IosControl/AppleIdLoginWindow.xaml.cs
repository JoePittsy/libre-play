using System;
using System.Threading.Tasks;
using System.Windows;
using LibrePlay.IosControl;
using LibrePlay.IosControl.AppleId;

namespace LibrePlay.App.IosControl
{
    /// <summary>
    /// Phase 1 checkpoint UI for the free-Apple-ID path: collects the Apple ID + password, drives
    /// Sideloader's login (handling its 2FA prompt with a dialog), and either just proves sign-in
    /// (Test) or signs+installs WDA end-to-end. Experimental; the manual .p12 path stays the default.
    /// </summary>
    public partial class AppleIdLoginWindow : Window
    {
        private readonly IosControlManager _mgr;
        private readonly string _udid;

        public bool Installed { get; private set; }

        public AppleIdLoginWindow(IosControlManager mgr, string udid, string rememberedEmail)
        {
            _mgr = mgr;
            _udid = udid;
            InitializeComponent();
            Ui.WindowFx.Apply(this);
            if (!string.IsNullOrEmpty(rememberedEmail)) TxtAppleId.Text = rememberedEmail;
        }

        private AppleIdCredentials BuildCreds()
        {
            if (string.IsNullOrWhiteSpace(TxtAppleId.Text) || TxtPassword.Password.Length == 0)
            {
                SetStatus("Enter your Apple ID and password.");
                return null;
            }
            return new AppleIdCredentials
            {
                AppleId = TxtAppleId.Text.Trim(),
                Password = TxtPassword.Password,
                RequestTwoFactorAsync = PromptTwoFactorAsync,
            };
        }

        private TaskCompletionSource<string> _twoFaTcs;

        /// <summary>Called from SideloaderClient's background loop when Apple wants a 2FA code.
        /// Reveals the inline field on the UI thread and returns a task that completes when the
        /// user submits (or cancels). Inline, so it can't open behind the window or deadlock.</summary>
        private Task<string> PromptTwoFactorAsync()
        {
            return Dispatcher.Invoke(() =>
            {
                _twoFaTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                TwoFaPanel.Visibility = Visibility.Visible;
                TxtTwoFa.Text = "";
                TxtTwoFa.Focus();
                BtnTest.IsEnabled = false;
                BtnInstall.IsEnabled = false;
                Activate();   // bring the window forward so the field is seen
                return _twoFaTcs.Task;
            });
        }

        private void OnSubmitTwoFa(object sender, RoutedEventArgs e)
        {
            var code = TxtTwoFa.Text?.Trim();
            if (string.IsNullOrEmpty(code)) return;
            TwoFaPanel.Visibility = Visibility.Collapsed;
            _twoFaTcs?.TrySetResult(code);
        }

        /// <summary>Hide the 2FA field and release a pending wait once a run finishes (whether or
        /// not a code was ever needed).</summary>
        private void EndTwoFa()
        {
            _twoFaTcs?.TrySetResult(null);
            TwoFaPanel.Visibility = Visibility.Collapsed;
        }

        private void OnTwoFaKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Enter) OnSubmitTwoFa(sender, e);
        }

        private async void OnTest(object sender, RoutedEventArgs e)
        {
            var creds = BuildCreds();
            if (creds == null) return;
            SetBusy(true, "Signing in… (first run downloads Apple support files — can take a few minutes)");
            var result = await _mgr.TestAppleIdAsync(creds, SetStatus);
            EndTwoFa();
            SetBusy(false, null);
            if (result.Success)
            {
                SaveEmailIfWanted(creds.AppleId);
                SetStatus("✓ Signed in — Apple ID and anisette work on this machine. You can now install WDA.");
            }
            else SetStatus("✗ " + result.Detail);
        }

        private async void OnInstall(object sender, RoutedEventArgs e)
        {
            var creds = BuildCreds();
            if (creds == null) return;
            if (_udid == null) { SetStatus("Plug the iPhone in via USB first."); return; }
            SetBusy(true, "Signing and installing WebDriverAgent via your Apple ID…");
            var (ok, detail) = await _mgr.InstallViaAppleIdAsync(
                _udid, creds, rememberPassword: ChkRemember.IsChecked == true, progress: SetStatus);
            EndTwoFa();
            SetBusy(false, null);
            SetStatus((ok ? "✓ " : "✗ ") + detail);
            if (ok)
            {
                SaveEmailIfWanted(creds.AppleId);
                Installed = true;
                await _mgr.SetEnabledAsync(true);
                await _mgr.Session.NotifySetupCompletedAsync();
                await Task.Delay(1200);
                DialogResult = true;
                Close();
            }
        }

        private void SaveEmailIfWanted(string email)
        {
            // The password is persisted (DPAPI) only by the install path via settings; here we
            // just remember the email for convenience when ChkRemember is on.
            if (ChkRemember.IsChecked == true) { /* email saved by manager on install */ }
        }

        private void SetBusy(bool busy, string status)
        {
            Progress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            Progress.IsIndeterminate = busy;
            BtnTest.IsEnabled = BtnInstall.IsEnabled = BtnCancel.IsEnabled = !busy;
            if (status != null) SetStatus(status);
        }

        // Called from SideloaderClient's background read loop — marshal, don't block it.
        private void SetStatus(string s) => Dispatcher.BeginInvoke(() => TxtStatus.Text = s);

        private void OnCancel(object sender, RoutedEventArgs e)
        {
            _twoFaTcs?.TrySetResult(null);   // unblock a pending 2FA wait so the run can abort
            DialogResult = false;
            Close();
        }
    }
}
