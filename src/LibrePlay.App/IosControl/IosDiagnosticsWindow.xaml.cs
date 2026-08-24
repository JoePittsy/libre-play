using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using LibrePlay.IosControl;

namespace LibrePlay.App.IosControl
{
    /// <summary>
    /// The remote-control self-test panel: runs the step-by-step device/WDA checks with
    /// ✓/✗ + actionable messages, plus a one-tap calibration confirm and a screenshot
    /// preview (diagnostics only — live video stays AirPlay).
    /// </summary>
    public partial class IosDiagnosticsWindow : Window
    {
        private readonly IosControlManager _mgr;
        private readonly Dictionary<DiagStep, (Ellipse Dot, TextBlock Detail)> _rows = new();

        public IosDiagnosticsWindow(IosControlManager mgr)
        {
            _mgr = mgr;
            InitializeComponent();
            Ui.WindowFx.Apply(this);
            Loaded += async (s, e) => await RunAsync();
        }

        private async System.Threading.Tasks.Task RunAsync()
        {
            StepsPanel.Children.Clear();
            _rows.Clear();
            BtnRun.IsEnabled = false;

            var diag = _mgr.CreateDiagnostics();
            foreach (var step in diag.Steps) AddRow(step);
            diag.StepChanged += step => Dispatcher.BeginInvoke(() => UpdateRow(step));

            try { await diag.RunAsync(); }
            catch (Exception ex) { Log.Err("iOS diagnostics failed", ex); }
            finally { BtnRun.IsEnabled = true; }
        }

        private void AddRow(DiagStep step)
        {
            if (StepsPanel.Children.Count > 0)
                StepsPanel.Children.Add(new Border
                {
                    Height = 1,
                    Background = (Brush)FindResource("CardBorder"),
                    Margin = new Thickness(10, 0, 10, 0),
                });

            var grid = new Grid { Margin = new Thickness(10, 9, 10, 9) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var dot = new Ellipse
            {
                Width = 9, Height = 9, Fill = (Brush)FindResource("TextTertiary"),
                VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 5, 0, 0),
            };
            grid.Children.Add(dot);

            var texts = new StackPanel();
            texts.Children.Add(new TextBlock { Text = step.Name, Style = (Style)FindResource("Body") });
            var detail = new TextBlock
            {
                Text = "Pending…", Style = (Style)FindResource("Secondary"),
                Margin = new Thickness(0, 1, 0, 0), TextWrapping = TextWrapping.Wrap,
            };
            texts.Children.Add(detail);
            Grid.SetColumn(texts, 1);
            grid.Children.Add(texts);

            StepsPanel.Children.Add(new Border { Child = grid });
            _rows[step] = (dot, detail);
        }

        private void UpdateRow(DiagStep step)
        {
            if (!_rows.TryGetValue(step, out var row)) return;
            string key = step.Status switch
            {
                DiagStatus.Pass => "Good",
                DiagStatus.Warn => "Warn",
                DiagStatus.Fail => "Bad",
                DiagStatus.Running => "Accent",
                _ => "TextTertiary",
            };
            row.Dot.Fill = (Brush)FindResource(key);
            row.Detail.Text = step.Status switch
            {
                DiagStatus.Running => "Checking…",
                DiagStatus.Pending => "Pending…",
                _ => string.IsNullOrEmpty(step.Detail) ? step.Status.ToString() : step.Detail,
            };
        }

        private async void OnRun(object sender, RoutedEventArgs e) => await RunAsync();

        // ---- calibration ------------------------------------------------------------------

        private async void OnCalTap(object sender, RoutedEventArgs e)
        {
            if (!_mgr.Session.CanSendInput) { TxtCal.Text = "Not connected — run the self-test first."; return; }
            var (w, h) = _mgr.Session.PointsSize;
            bool ok = await _mgr.Session.TapAsync(w / 2, h / 2);
            TxtCal.Text = ok
                ? $"Tapped the centre ({w / 2:F0}, {h / 2:F0}). Did it land dead-centre on the phone?"
                : "The tap couldn't be sent.";
            BtnCalYes.IsEnabled = BtnCalNo.IsEnabled = ok;
        }

        private void OnCalYes(object sender, RoutedEventArgs e)
        {
            TxtCal.Text = "Calibration confirmed — coordinate mapping is correct. ✓";
            BtnCalYes.IsEnabled = BtnCalNo.IsEnabled = false;
        }

        private void OnCalNo(object sender, RoutedEventArgs e)
        {
            TxtCal.Text = "If taps land off-target, the phone likely rotated after connecting — " +
                          "reconnect AirPlay so the stream and WDA agree on orientation. " +
                          "If it persists, the MJPEG fallback (config hook) can align coordinates directly.";
            BtnCalYes.IsEnabled = BtnCalNo.IsEnabled = false;
        }

        // ---- screenshot -------------------------------------------------------------------

        private async void OnScreenshot(object sender, RoutedEventArgs e)
        {
            BtnShot.IsEnabled = false;
            try
            {
                var png = await _mgr.Session.TryScreenshotAsync();
                if (png == null || png.Length == 0)
                {
                    MessageBox.Show(this, "Couldn't capture a screenshot — is WDA connected?",
                        "Screenshot", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                var bmp = new BitmapImage();
                using (var ms = new MemoryStream(png))
                {
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.StreamSource = ms;
                    bmp.EndInit();
                }
                bmp.Freeze();
                ImgShot.Source = bmp;
            }
            finally { BtnShot.IsEnabled = true; }
        }

        private void OnClose(object sender, RoutedEventArgs e) => Close();
    }
}
