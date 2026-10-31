using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Suryacast.Core.Adb;
using Suryacast.Core.Protocol;
using Suryacast.Core.Transport;

namespace Suryacast.App
{
    public partial class MainWindow : Window
    {
        private TcpReceiverServer? _server;
        private ApkHttpServer? _apkHttpServer;
        private readonly CancellationTokenSource _windowCts = new CancellationTokenSource();
        private readonly DispatcherTimer _metricsTimer;
        private readonly DispatcherTimer _noticeTimer;
        private ConfigInfo _currentConfig = new ConfigInfo();
        private readonly AdbService _adbService = new AdbService();

        private bool _isObsCleanMode = false;
        private WindowStyle _previousStyle = WindowStyle.SingleBorderWindow;
        private WindowState _previousState = WindowState.Normal;

        public MainWindow()
        {
            InitializeComponent();

            _metricsTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(200)
            };
            _metricsTimer.Tick += MetricsTimer_Tick;
            _metricsTimer.Start();

            _noticeTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(2.5)
            };
            _noticeTimer.Tick += (s, e) =>
            {
                CleanModeNotice.Visibility = Visibility.Collapsed;
                _noticeTimer.Stop();
            };
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            // 1. Auto-start TCP Receiver server on port 8888
            if (_server == null || !_server.IsRunning)
            {
                BtnToggleServer_Click(this, new RoutedEventArgs());
            }

            // 2. Auto-start Wi-Fi APK download server on port 8889
            try
            {
                _apkHttpServer = new ApkHttpServer(8889);
                _apkHttpServer.Start();
                string downloadUrl = _apkHttpServer.GetDownloadUrl();
                TxtWifiUrl.Text = downloadUrl;
            }
            catch {}

            // 3. Start background auto-installer loop (polls until phone connected)
            _ = Task.Run(() => AutoDeployLoopAsync(_windowCts.Token));
        }

        private async Task AutoDeployLoopAsync(CancellationToken ct)
        {
            // Small pause for UI layout
            await Task.Delay(1000, ct).ConfigureAwait(false);

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    // If phone is connected and streaming, idle and check every 5 seconds
                    if (_server != null && _server.IsClientConnected)
                    {
                        await Task.Delay(5000, ct).ConfigureAwait(false);
                        continue;
                    }

                    var progress = new Progress<string>(status =>
                    {
                        Dispatcher.Invoke(() =>
                        {
                            if (_server == null || !_server.IsClientConnected)
                            {
                                TxtStatus.Text = status;
                            }
                        });
                    });

                    bool deployed = await _adbService.DeployOrUpdateCompanionAsync(progress).ConfigureAwait(false);
                    if (deployed)
                    {
                        // Companion app was installed/verified and launched!
                        // Allow phone 8 seconds to establish TCP connection
                        await Task.Delay(8000, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        // Check again every 3.5 seconds
                        await Task.Delay(3500, ct).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Dispatcher.Invoke(() =>
                    {
                        if (_server == null || !_server.IsClientConnected)
                            TxtStatus.Text = $"Device Check: {ex.Message}";
                    });
                    await Task.Delay(4000, ct).ConfigureAwait(false);
                }
            }
        }

        private void TxtWifiUrl_MouseDown(object sender, MouseButtonEventArgs e)
        {
            try
            {
                Clipboard.SetText(TxtWifiUrl.Text);
                MessageBox.Show($"Copied download URL to clipboard:\n{TxtWifiUrl.Text}\n\nOpen this in Chrome on your phone to download the companion APK directly!", "Suryacast", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch {}
        }

        private void BtnObsMode_Click(object sender, RoutedEventArgs e)
        {
            ToggleObsCleanMode();
        }

        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.F11 || e.Key == Key.F10)
            {
                ToggleObsCleanMode();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape && _isObsCleanMode)
            {
                ToggleObsCleanMode(forceExit: true);
                e.Handled = true;
            }
        }

        public void ToggleObsCleanMode(bool forceExit = false)
        {
            if (forceExit)
            {
                _isObsCleanMode = false;
            }
            else
            {
                _isObsCleanMode = !_isObsCleanMode;
            }

            if (_isObsCleanMode)
            {
                // Enter OBS Clean Mode: Hide all panels and chrome so OBS captures 100% video
                _previousStyle = WindowStyle;
                _previousState = WindowState;

                HeaderBorder.Visibility = Visibility.Collapsed;
                SidePanelBorder.Visibility = Visibility.Collapsed;
                StatusBarBorder.Visibility = Visibility.Collapsed;
                ColSettingsPanel.Width = new GridLength(0);

                WindowStyle = WindowStyle.None;
                ResizeMode = ResizeMode.CanResizeWithGrip;

                Title = "Suryacast 4K - OBS Clean Stream";
                CleanModeNotice.Visibility = Visibility.Visible;
                _noticeTimer.Stop();
                _noticeTimer.Start();
            }
            else
            {
                // Restore full controls and panels
                _noticeTimer.Stop();
                CleanModeNotice.Visibility = Visibility.Collapsed;

                HeaderBorder.Visibility = Visibility.Visible;
                SidePanelBorder.Visibility = Visibility.Visible;
                StatusBarBorder.Visibility = Visibility.Visible;
                ColSettingsPanel.Width = new GridLength(320);

                WindowStyle = WindowStyle.SingleBorderWindow;
                ResizeMode = ResizeMode.CanResize;

                Title = "Suryacast 4K - Screen Mirroring (OBS Clean Capture)";
            }
        }

        private void MenuAlwaysOnTop_Click(object sender, RoutedEventArgs e)
        {
            Topmost = MenuAlwaysOnTop.IsChecked;
            ChkAlwaysOnTop.IsChecked = Topmost;
        }

        private void ChkAlwaysOnTop_Changed(object sender, RoutedEventArgs e)
        {
            Topmost = ChkAlwaysOnTop.IsChecked == true;
            MenuAlwaysOnTop.IsChecked = Topmost;
        }

        private void MenuPreset1080_Click(object sender, RoutedEventArgs e)
        {
            CmbPreset.SelectedIndex = 0;
            BtnApplyPreset_Click(sender, e);
        }

        private void MenuPreset1440_Click(object sender, RoutedEventArgs e)
        {
            CmbPreset.SelectedIndex = 1;
            BtnApplyPreset_Click(sender, e);
        }

        private void MenuPreset4K120_Click(object sender, RoutedEventArgs e)
        {
            CmbPreset.SelectedIndex = 3;
            BtnApplyPreset_Click(sender, e);
        }

        private async void BtnDeployPhone_Click(object sender, RoutedEventArgs e)
        {
            BtnDeployPhone.IsEnabled = false;
            TxtStatus.Text = "Checking connected phone...";

            var progress = new Progress<string>(status =>
            {
                TxtStatus.Text = status;
            });

            try
            {
                bool success = await Task.Run(() => _adbService.DeployOrUpdateCompanionAsync(progress));
                if (success && (_server == null || !_server.IsRunning))
                {
                    BtnToggleServer_Click(this, new RoutedEventArgs());
                }
            }
            catch (Exception ex)
            {
                TxtStatus.Text = $"Phone Deployment Error: {ex.Message}";
            }
            finally
            {
                BtnDeployPhone.IsEnabled = true;
            }
        }

        private async void BtnToggleServer_Click(object sender, RoutedEventArgs e)
        {
            if (_server != null && _server.IsRunning)
            {
                _server.Stop();
                _server = null;

                BtnToggleServer.Content = "Start Listening";
                BtnToggleServer.Style = (Style)FindResource("ActionButton");
                StatusDot.Fill = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
                TxtStatus.Text = "Server Stopped";
                PlaceholderPanel.Visibility = Visibility.Visible;
                return;
            }

            if (!int.TryParse(TxtPort.Text, out int port))
            {
                port = ProtocolConstants.DEFAULT_PORT;
                TxtPort.Text = port.ToString();
            }

            _server = new TcpReceiverServer(IPAddress.Any, port);
            _server.OnClientConnected += Server_OnClientConnected;
            _server.OnClientDisconnected += Server_OnClientDisconnected;
            _server.OnFrameReceived += Server_OnFrameReceived;
            _server.OnError += Server_OnError;

            await _server.StartAsync();

            BtnToggleServer.Content = "Stop Listening";
            BtnToggleServer.Style = (Style)FindResource("StopButton");
            StatusDot.Fill = new SolidColorBrush(Color.FromRgb(0xFA, 0xCC, 0x15));
            TxtStatus.Text = $"Listening on port {port} (Ready for USB / Wi-Fi connection)...";
        }

        private void Server_OnClientConnected(System.Net.Sockets.TcpClient client)
        {
            Dispatcher.Invoke(() =>
            {
                StatusDot.Fill = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99));
                string clientIp = client.Client.RemoteEndPoint?.ToString() ?? "Unknown";
                TxtStatus.Text = $"Connected to Phone ({clientIp})";
                PlaceholderPanel.Visibility = Visibility.Collapsed;
            });
        }

        private void Server_OnClientDisconnected()
        {
            Dispatcher.Invoke(() =>
            {
                StatusDot.Fill = new SolidColorBrush(Color.FromRgb(0xFA, 0xCC, 0x15));
                TxtStatus.Text = "Phone disconnected. Waiting for reconnection...";
                PlaceholderPanel.Visibility = Visibility.Visible;
                TxtResolution.Text = "-- x --";
            });
        }

        private void Server_OnFrameReceived(FrameHeader header, byte[] payload)
        {
            if (header.Type == ProtocolConstants.TYPE_CONFIG_INFO)
            {
                if (ProtocolSerializer.ParseConfigInfo(payload, out var config))
                {
                    _currentConfig = config;
                    Dispatcher.Invoke(() =>
                    {
                        TxtResolution.Text = $"{config.Width} x {config.Height}";
                    });
                }
            }
        }

        private void Server_OnError(Exception ex)
        {
            Dispatcher.Invoke(() =>
            {
                TxtStatus.Text = $"Network Notice: {ex.Message}";
            });
        }

        private void MetricsTimer_Tick(object? sender, EventArgs e)
        {
            if (_server != null && _server.IsRunning)
            {
                _server.Metrics.ComputeSnapshot();
                TxtFps.Text = _server.Metrics.CurrentFps.ToString("F1");
                TxtBitrate.Text = $"{_server.Metrics.BitrateMbps:F1} Mbps";

                if (_server.Metrics.CurrentLatencyMs > 0)
                {
                    TxtLatency.Text = $"{_server.Metrics.CurrentLatencyMs:F0} ms";
                }
                else
                {
                    TxtLatency.Text = "< 5 ms";
                }
            }
            else
            {
                TxtFps.Text = "0.0";
                TxtBitrate.Text = "0.0 Mbps";
                TxtLatency.Text = "-- ms";
            }
        }

        private void BtnApplyPreset_Click(object sender, RoutedEventArgs e)
        {
            if (_server == null || !_server.IsClientConnected)
            {
                MessageBox.Show("Please connect an Android device before applying quality presets.", "Suryacast", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            int width = 3840;
            int height = 2160;
            int fps = 120;
            byte codec = ProtocolConstants.CODEC_HEVC;

            switch (CmbPreset.SelectedIndex)
            {
                case 0: // 1080p 60fps H264
                    width = 1920;
                    height = 1080;
                    fps = 60;
                    codec = ProtocolConstants.CODEC_H264;
                    break;
                case 1: // 1440p 60fps HEVC
                    width = 2560;
                    height = 1440;
                    fps = 60;
                    codec = ProtocolConstants.CODEC_HEVC;
                    break;
                case 2: // 4K 60fps HEVC
                    width = 3840;
                    height = 2160;
                    fps = 60;
                    codec = ProtocolConstants.CODEC_HEVC;
                    break;
                case 3: // 4K 120fps HEVC
                    width = 3840;
                    height = 2160;
                    fps = 120;
                    codec = ProtocolConstants.CODEC_HEVC;
                    break;
            }

            bool sent = _server.SendConfigRequest(width, height, fps, codec);
            if (sent)
            {
                TxtStatus.Text = $"Applied Preset: {width}x{height} @ {fps}fps to Phone";
            }
        }

        private void ViewportGrid_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2)
            {
                ToggleObsCleanMode();
                return;
            }

            ForwardTouch(TouchEvent.ACTION_DOWN, e);
        }

        private void ViewportGrid_MouseMove(object sender, MouseEventArgs e)
        {
            if (e.LeftButton == MouseButtonState.Pressed)
            {
                ForwardTouch(TouchEvent.ACTION_MOVE, e);
            }
        }

        private void ViewportGrid_MouseUp(object sender, MouseButtonEventArgs e)
        {
            ForwardTouch(TouchEvent.ACTION_UP, e);
        }

        private void ForwardTouch(byte action, MouseEventArgs e)
        {
            if (ChkEnableTouch.IsChecked != true || _server == null || !_server.IsClientConnected) return;

            Point pos = e.GetPosition(ViewportGrid);
            double w = ViewportGrid.ActualWidth;
            double h = ViewportGrid.ActualHeight;
            if (w <= 0 || h <= 0) return;

            float normX = Math.Clamp((float)(pos.X / w), 0f, 1f);
            float normY = Math.Clamp((float)(pos.Y / h), 0f, 1f);

            _server.SendTouchEvent(new TouchEvent(action, 0, normX, normY));
        }

        protected override void OnClosed(EventArgs e)
        {
            _windowCts.Cancel();
            _apkHttpServer?.Dispose();
            _metricsTimer.Stop();
            _noticeTimer.Stop();
            _server?.Stop();
            base.OnClosed(e);
        }
    }
}
