using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using LibrePlay.IosControl;

namespace LibrePlay.App.IosControl
{
    /// <summary>
    /// The setup wizard: pick device → import signing identity → sign+install WDA → prompt
    /// for Developer Mode. Matches the hub's card style. On success it tells the manager the
    /// setup completed so the control session connects.
    /// </summary>
    public partial class IosSetupWindow : Window
    {
        private readonly IosControlManager _mgr;
        private System.Collections.Generic.List<IosDevice> _devices = new();

        public IosSetupWindow(IosControlManager mgr)
        {
            _mgr = mgr;
            InitializeComponent();
            Ui.WindowFx.Apply(this);
            Loaded += async (s, e) =>
            {
                AppleIdCard.Visibility = _mgr.AppleIdAvailable ? Visibility.Visible : Visibility.Collapsed;
                LoadStoredIdentity();
                await RefreshDevicesAsync();
            };
        }

        private void OnUseAppleId(object sender, RoutedEventArgs e)
        {
            var device = CmbDevice.SelectedItem as IosDevice;
            var win = new AppleIdLoginWindow(_mgr, device?.Udid, _mgr.RememberedAppleId) { Owner = this };
            var ok = win.ShowDialog();
            if (win.Installed) Close();   // control session already connecting
        }

        private void LoadStoredIdentity()
        {
            var (signer, _) = _mgr.BuildSignerFromSettings();
            if (signer != null)
            {
                TxtP12.Text = "(imported)";
                TxtProvision.Text = "(imported)";
                ShowIdentityInfo(signer);
            }
        }

        private void ShowIdentityInfo(LibrePlay.IosControl.Signing.ZsignWdaSigner signer)
        {
            var mp = signer.Provision;
            var left = mp.TimeLeft(DateTime.UtcNow);
            string exp = mp.ExpirationDate.HasValue
                ? $"expires {mp.ExpirationDate:yyyy-MM-dd}" + (left.HasValue ? $" ({left.Value.Days}d left)" : "")
                : "no expiry date";
            TxtIdentityInfo.Text = $"“{mp.Name}” · team {mp.TeamIdentifier} · " +
                $"{mp.ProvisionedDevices.Count} device(s) · {exp}";
        }

        private async Task RefreshDevicesAsync()
        {
            TxtDeviceHint.Text = "Looking for connected iPhones…";

            // Distinguish "Apple's USB service isn't running" (go-ios can't reach 127.0.0.1:27015)
            // from "service is up but no phone" — they need completely different fixes, and the
            // former is the most common blocker.
            bool usbmux = await LibrePlay.IosControl.IosDeviceService.UsbmuxAvailableAsync();
            if (!usbmux)
            {
                CmbDevice.ItemsSource = null;
                _devices = new System.Collections.Generic.List<IosDevice>();
                TxtDeviceHint.Text =
                    "Windows isn't running Apple's device service, so no iPhone can be seen over USB. " +
                    "Install the Apple Devices app (Microsoft Store) or iTunes from apple.com, then make " +
                    "sure “Apple Mobile Device Service” is running (services.msc). Plug the phone in, tap " +
                    "Trust, and press Refresh.";
                return;
            }

            _devices = await _mgr.Device.ListDevicesAsync();
            // Fetch friendly names in parallel.
            foreach (var d in _devices)
            {
                if (string.IsNullOrEmpty(d.Name))
                    d.Name = await _mgr.Device.GetDeviceNameAsync(d.Udid) ?? d.ProductType;
            }
            CmbDevice.ItemsSource = _devices;
            CmbDevice.DisplayMemberPath = nameof(IosDevice.Name);
            if (_devices.Count > 0)
            {
                var current = _devices.FirstOrDefault(d => d.Udid == _mgr.Config.Udid);
                CmbDevice.SelectedItem = current ?? _devices[0];
                TxtDeviceHint.Text = $"{_devices.Count} device(s) connected.";
            }
            else
            {
                TxtDeviceHint.Text = "Apple's device service is running, but no iPhone is connected. " +
                    "Plug it in via USB, tap Trust on the phone, then press Refresh.";
            }
        }

        private async void OnRefreshDevices(object sender, RoutedEventArgs e) => await RefreshDevicesAsync();

        private void OnBrowseP12(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "PKCS#12 certificate (*.p12;*.pfx)|*.p12;*.pfx" };
            if (dlg.ShowDialog() == true) TxtP12.Text = dlg.FileName;
        }

        private void OnBrowseProvision(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "Provisioning profile (*.mobileprovision)|*.mobileprovision" };
            if (dlg.ShowDialog() == true) TxtProvision.Text = dlg.FileName;
        }

        private async void OnInstall(object sender, RoutedEventArgs e)
        {
            var device = CmbDevice.SelectedItem as IosDevice;
            if (device == null) { Warn("Pick a connected iPhone first."); return; }

            // Import a freshly-selected identity (skip if using the stored one).
            if (TxtP12.Text != "(imported)" || TxtProvision.Text != "(imported)")
            {
                if (!System.IO.File.Exists(TxtP12.Text)) { Warn("Choose a .p12 certificate."); return; }
                if (!System.IO.File.Exists(TxtProvision.Text)) { Warn("Choose a .mobileprovision profile."); return; }
                var importErr = _mgr.ImportIdentity(TxtP12.Text, TxtP12Pwd.Password, TxtProvision.Text);
                if (importErr != null) { Warn(importErr); return; }
                var (signer, _) = _mgr.BuildSignerFromSettings();
                if (signer != null) ShowIdentityInfo(signer);
            }

            SetBusy(true);
            var (ok, detail) = await _mgr.SignAndInstallAsync(device.Udid,
                progress: p => Dispatcher.BeginInvoke(() => TxtProgress.Text = p));
            SetBusy(false);

            TxtProgress.Text = detail;
            if (ok)
            {
                TxtDevModeHint.Visibility = Visibility.Visible;
                BtnInstall.Content = "Continue";
                BtnInstall.Click -= OnInstall;
                BtnInstall.Click += OnContinue;
            }
            else
            {
                Warn(detail);
            }
        }

        private async void OnContinue(object sender, RoutedEventArgs e)
        {
            await _mgr.SetEnabledAsync(true);
            await _mgr.Session.NotifySetupCompletedAsync();
            Close();
        }

        private void SetBusy(bool busy)
        {
            Progress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            Progress.IsIndeterminate = busy;
            BtnInstall.IsEnabled = !busy;
            BtnCancel.IsEnabled = !busy;
        }

        private void Warn(string msg) =>
            MessageBox.Show(this, msg, "Set up remote control", MessageBoxButton.OK, MessageBoxImage.Warning);

        private void OnClose(object sender, RoutedEventArgs e) => Close();
    }
}
