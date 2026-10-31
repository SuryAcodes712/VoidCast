using System;
using System.Net;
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
        private readonly DispatcherTimer _metricsTimer;
        private ConfigInfo _currentConfig = new ConfigInfo();
        private readonly AdbService _adbService = new AdbService();

        public MainWindow()
        {
            InitializeComponent();

            _metricsTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(200)
            };
            _metricsTimer.Tick += MetricsTimer_Tick;
            _metricsTimer.Start();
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
                    // Auto-start listening on PC as well so connection is instant!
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
            TxtStatus.Text = $"Listening on port {port} (Ready for USB / Wi-Fi Android connection)...";
        }

        private void Server_OnClientConnected(System.Net.Sockets.TcpClient client)
        {
            Dispatcher.Invoke(() =>
            {
                StatusDot.Fill = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99));
                string clientIp = client.Client.RemoteEndPoint?.ToString() ?? "Unknown";
                TxtStatus.Text = $"Connected to Android Device ({clientIp})";
                PlaceholderPanel.Visibility = Visibility.Collapsed;
            });
        }

        private void Server_OnClientDisconnected()
        {
            Dispatcher.Invoke(() =>
            {
                StatusDot.Fill = new SolidColorBrush(Color.FromRgb(0xFA, 0xCC, 0x15));
                TxtStatus.Text = "Android device disconnected. Waiting for reconnection...";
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
                TxtStatus.Text = $"Applied Preset: {width}x{height} @ {fps}fps to Android Companion";
            }
        }

        private void ViewportGrid_MouseDown(object sender, MouseButtonEventArgs e)
        {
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
            _metricsTimer.Stop();
            _server?.Stop();
            base.OnClosed(e);
        }
    }
}
