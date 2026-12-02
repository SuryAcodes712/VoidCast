using System;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Suryacast.App.Audio;
using Suryacast.App.Rendering;
using Suryacast.Core.Adb;
using Suryacast.Core.Input;
using Suryacast.Core.Network;
using Suryacast.Core.Protocol;
using Suryacast.Core.Rendering;
using Suryacast.Core.Transport;

namespace Suryacast.App
{
    public partial class MainWindow : Window
    {
        private TcpReceiverServer? _server;
        private ApkHttpServer? _apkHttpServer;
        private UdpDiscoveryResponder? _udpDiscoveryResponder;
        private readonly CancellationTokenSource _windowCts = new CancellationTokenSource();
        private readonly DispatcherTimer _metricsTimer;
        private readonly DispatcherTimer _noticeTimer;
        private ConfigInfo _currentConfig = new ConfigInfo();
        private readonly AdbService _adbService = new AdbService();

        private readonly VideoDecoder _videoDecoder = new VideoDecoder();
        private GpuVideoRenderer? _gpuRenderer;
        private readonly AacAudioDecoder _aacDecoder = new AacAudioDecoder();
        private readonly AudioPlayer _audioPlayer = new AudioPlayer();
        private readonly object _aacDecodeLock = new object();
        private byte[] _aacPcmScratch = Array.Empty<byte>();

        private int _selectedPresetIndex = 0;
        private volatile bool _isUsbClient = false;
        private volatile bool _isAudioEnabled = true;
        private int _activeVideoWidth = 0;
        private int _activeVideoHeight = 0;
        private int _lastUiVideoWidth = 0;
        private int _lastUiVideoHeight = 0;
        private int _uiDimUpdatePending = 0;
        private long _lastKeyframeRequestMs = 0;
        private bool _isPointerDownInVideo = false;
        private float _lastNormX = 0.5f;
        private float _lastNormY = 0.5f;

        private bool _isObsCleanMode = false;
        private WindowStyle _previousStyle = WindowStyle.SingleBorderWindow;
        private WindowState _previousState = WindowState.Normal;

        public MainWindow()
        {
            InitializeComponent();

            _videoDecoder.OnYuvFrameDecoded += VideoDecoder_OnYuvFrameDecoded;
            _videoDecoder.OnKeyframeNeeded += VideoDecoder_OnKeyframeNeeded;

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
            _gpuRenderer = new GpuVideoRenderer(ImgVideoFrame)
            {
                QualityEnhanceEnabled = ChkQualityEnhance.IsChecked == true
            };
            _isAudioEnabled = ChkEnableAudio.IsChecked == true;
            Volatile.Write(ref _selectedPresetIndex, CmbPreset.SelectedIndex);

            // 1. Auto-start TCP Receiver server on port 8888 (and audio/control on 8886)
            if (_server == null || !_server.IsRunning)
            {
                BtnToggleServer_Click(this, new RoutedEventArgs());
            }

            int videoPort = ParseListenPort();
            int audioPort = videoPort > 2 ? videoPort - 2 : ProtocolConstants.DEFAULT_AUDIO_CONTROL_PORT;

            // 2. Auto-start Wi-Fi APK download server on port 8889 & render pairing QR code
            try
            {
                _apkHttpServer = new ApkHttpServer(8889, videoPort: videoPort, audioControlPort: audioPort);
                _apkHttpServer.Start();
                string downloadUrl = _apkHttpServer.GetDownloadUrl();
                TxtWifiUrl.Text = downloadUrl;
                RenderQrCode(_apkHttpServer.GetConnectDeepLinkUrl());
            }
            catch { }

            // 3. Start silent background ADB check (only activates if authorized USB Debugging device is plugged in)
            _ = Task.Run(() => AutoDeployLoopAsync(_windowCts.Token));
        }

        private void RenderQrCode(string payloadUrl)
        {
            try
            {
                byte[] pngBytes = ApkHttpServer.BuildQrPngBytes(payloadUrl);
                using var ms = new MemoryStream(pngBytes);
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = ms;
                bitmap.EndInit();
                bitmap.Freeze();
                ImgQrCode.Source = bitmap;
            }
            catch { }
        }

        private int ParseListenPort()
        {
            if (!int.TryParse(TxtPort.Text, out int port) || port <= 0 || port > 65535)
            {
                port = ProtocolConstants.DEFAULT_PORT;
                TxtPort.Text = port.ToString();
            }
            return port;
        }

        private void StartDiscoveryResponder(int videoPort, int audioControlPort)
        {
            try
            {
                _udpDiscoveryResponder?.Dispose();
                _udpDiscoveryResponder = new UdpDiscoveryResponder(
                    activeConfigProvider: () => PresetCatalog.GetPreset(Volatile.Read(ref _selectedPresetIndex), isUsbTransport: false),
                    videoPort: videoPort,
                    audioControlPort: audioControlPort);
                _udpDiscoveryResponder.Start();
            }
            catch { }
        }

        private void StopDiscoveryResponder()
        {
            try
            {
                _udpDiscoveryResponder?.Dispose();
            }
            catch { }
            _udpDiscoveryResponder = null;
        }

        private async Task AutoDeployLoopAsync(CancellationToken ct)
        {
            // Small pause for UI layout
            await Task.Delay(1000, ct).ConfigureAwait(false);

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    // Only poll ADB when server is actively listening and not yet connected
                    if (_server == null || !_server.IsRunning)
                    {
                        await Task.Delay(2000, ct).ConfigureAwait(false);
                        continue;
                    }

                    if (_server.IsClientConnected)
                    {
                        await Task.Delay(5000, ct).ConfigureAwait(false);
                        continue;
                    }

                    var progress = new Progress<string>(status =>
                    {
                        Dispatcher.Invoke(() =>
                        {
                            if (_server != null && _server.IsRunning && !_server.IsClientConnected)
                            {
                                TxtStatus.Text = status;
                            }
                        });
                    });

                    bool deployed = await _adbService.CheckAndConfigureIfUsbDebuggingPresentAsync(progress).ConfigureAwait(false);
                    if (deployed)
                    {
                        // Companion app was installed/verified and launched!
                        // Allow phone 8 seconds to establish TCP connection
                        await Task.Delay(8000, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        // Quietly re-check every 3.5 seconds without surfacing ADB errors to Wi-Fi/QR users
                        await Task.Delay(3500, ct).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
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
                bool success = await Task.Run(() => _adbService.DeployOrUpdateCompanionAsync(progress, force: true));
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
                StopDiscoveryResponder();
                _server.Stop();
                _server = null;
                _isUsbClient = false;
                _isPointerDownInVideo = false;
                Volatile.Write(ref _activeVideoWidth, 0);
                Volatile.Write(ref _activeVideoHeight, 0);
                Volatile.Write(ref _lastUiVideoWidth, 0);
                Volatile.Write(ref _lastUiVideoHeight, 0);
                _videoDecoder.Reset();
                _aacDecoder.Reset();
                _audioPlayer.Clear();

                BtnToggleServer.Content = "Start Listening";
                BtnToggleServer.Style = (Style)FindResource("ActionButton");
                StatusDot.Fill = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
                TxtStatus.Text = "Server Stopped";
                PlaceholderPanel.Visibility = Visibility.Visible;
                TxtResolution.Text = "-- x --";
                TxtFps.Text = "0.0";
                TxtBitrate.Text = "0.0 Mbps";
                TxtLatency.Text = "-- ms";
                return;
            }

            int port = ParseListenPort();
            int audioPort = port > 2 ? port - 2 : ProtocolConstants.DEFAULT_AUDIO_CONTROL_PORT;

            _videoDecoder.Reset();
            _aacDecoder.Reset();
            _audioPlayer.Clear();

            _server = new TcpReceiverServer(IPAddress.Any, port, audioPort);
            _server.OnClientConnected += Server_OnClientConnected;
            _server.OnClientDisconnected += Server_OnClientDisconnected;
            _server.OnFrameReceived += Server_OnFrameReceived;
            _server.OnError += Server_OnError;

            await _server.StartAsync();
            StartDiscoveryResponder(port, _server.AudioControlPort);

            BtnToggleServer.Content = "Stop Listening";
            BtnToggleServer.Style = (Style)FindResource("StopButton");
            StatusDot.Fill = new SolidColorBrush(Color.FromRgb(0xFA, 0xCC, 0x15));
            TxtStatus.Text = $"Listening on port {port} (Ready for Wi-Fi / QR / USB Tethering connection)...";

            // Silently check for ADB device without surfacing errors when USB Debugging is off
            _ = Task.Run(async () =>
            {
                await Task.Delay(400);
                await _adbService.PromptPhoneToStartCaptureAsync();
            });
        }

        private void Server_OnClientConnected(System.Net.Sockets.TcpClient client)
        {
            _isUsbClient = client.Client.RemoteEndPoint is IPEndPoint ep && IPAddress.IsLoopback(ep.Address);
            _isPointerDownInVideo = false;
            Volatile.Write(ref _activeVideoWidth, 0);
            Volatile.Write(ref _activeVideoHeight, 0);
            Volatile.Write(ref _lastUiVideoWidth, 0);
            Volatile.Write(ref _lastUiVideoHeight, 0);
            _videoDecoder.Reset();
            _aacDecoder.Reset();
            _audioPlayer.Clear();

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
            _isUsbClient = false;
            _isPointerDownInVideo = false;
            Volatile.Write(ref _activeVideoWidth, 0);
            Volatile.Write(ref _activeVideoHeight, 0);
            Volatile.Write(ref _lastUiVideoWidth, 0);
            Volatile.Write(ref _lastUiVideoHeight, 0);
            _audioPlayer.Clear();
            _aacDecoder.Reset();
            _videoDecoder.Reset();

            Dispatcher.Invoke(() =>
            {
                if (_server != null && _server.IsRunning)
                {
                    StatusDot.Fill = new SolidColorBrush(Color.FromRgb(0xFA, 0xCC, 0x15));
                    TxtStatus.Text = "Phone disconnected. Waiting for reconnection...";
                    PlaceholderPanel.Visibility = Visibility.Visible;
                    TxtResolution.Text = "-- x --";
                    TxtFps.Text = "0.0";
                    TxtBitrate.Text = "0.0 Mbps";
                    TxtLatency.Text = "-- ms";
                }
            });
        }

        private void Server_OnFrameReceived(FrameHeader header, byte[] payload)
        {
            switch (header.Type)
            {
                case ProtocolConstants.TYPE_VIDEO_H264:
                    _videoDecoder.FeedData(payload, header.PayloadLength, isHevc: false);
                    break;

                case ProtocolConstants.TYPE_VIDEO_HEVC:
                    _videoDecoder.FeedData(payload, header.PayloadLength, isHevc: true);
                    break;

                case ProtocolConstants.TYPE_AUDIO_AAC:
                    if (_isAudioEnabled && header.PayloadLength > 0)
                    {
                        lock (_aacDecodeLock)
                        {
                            int pcmBytes = _aacDecoder.Decode(payload.AsSpan(0, header.PayloadLength), ref _aacPcmScratch);
                            if (pcmBytes > 0)
                            {
                                _audioPlayer.PlayPcmSamples(_aacPcmScratch, pcmBytes);
                            }
                        }
                    }
                    break;

                case ProtocolConstants.TYPE_AUDIO_DATA:
                    if (_isAudioEnabled && header.PayloadLength > 0)
                    {
                        _audioPlayer.PlayPcmSamples(payload, header.PayloadLength);
                    }
                    break;

                case ProtocolConstants.TYPE_CONFIG_INFO:
                    if (ProtocolSerializer.ParseConfigInfo(payload.AsSpan(0, header.PayloadLength), out var config))
                    {
                        _currentConfig = config;
                        if (config.Width > 0 && config.Height > 0)
                        {
                            Volatile.Write(ref _activeVideoWidth, config.Width);
                            Volatile.Write(ref _activeVideoHeight, config.Height);
                        }
                        _videoDecoder.Reset();
                        Dispatcher.BeginInvoke(() =>
                        {
                            TxtResolution.Text = $"{config.Width} x {config.Height}";
                        });
                    }
                    break;
            }
        }

        private void VideoDecoder_OnYuvFrameDecoded(DecodedYuvFrame frame)
        {
            int width = frame.Width;
            int height = frame.Height;
            Volatile.Write(ref _activeVideoWidth, width);
            Volatile.Write(ref _activeVideoHeight, height);

            if (_gpuRenderer != null)
            {
                _gpuRenderer.PresentFrame(frame);
            }
            else
            {
                frame.Dispose();
            }

            if ((width != Volatile.Read(ref _lastUiVideoWidth) || height != Volatile.Read(ref _lastUiVideoHeight)) &&
                Interlocked.CompareExchange(ref _uiDimUpdatePending, 1, 0) == 0)
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
                {
                    try
                    {
                        int latestW = Volatile.Read(ref _activeVideoWidth);
                        int latestH = Volatile.Read(ref _activeVideoHeight);
                        if (latestW > 0 && latestH > 0)
                        {
                            Volatile.Write(ref _lastUiVideoWidth, latestW);
                            Volatile.Write(ref _lastUiVideoHeight, latestH);
                            if (PlaceholderPanel.Visibility != Visibility.Collapsed)
                            {
                                PlaceholderPanel.Visibility = Visibility.Collapsed;
                            }
                            TxtResolution.Text = $"{latestW} x {latestH}";
                        }
                    }
                    finally
                    {
                        Volatile.Write(ref _uiDimUpdatePending, 0);
                    }
                });
            }
        }

        private void VideoDecoder_OnKeyframeNeeded()
        {
            long now = Environment.TickCount64;
            long prev = Interlocked.Read(ref _lastKeyframeRequestMs);
            if (now - prev < 250)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _lastKeyframeRequestMs, now, prev) == prev)
            {
                _server?.SendKeyframeRequest();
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

        private void CmbPreset_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CmbPreset != null)
            {
                Volatile.Write(ref _selectedPresetIndex, CmbPreset.SelectedIndex);
            }
        }

        private void ChkQualityEnhance_Changed(object sender, RoutedEventArgs e)
        {
            if (_gpuRenderer != null)
            {
                _gpuRenderer.QualityEnhanceEnabled = ChkQualityEnhance.IsChecked == true;
            }
        }

        private void ChkEnableAudio_Changed(object sender, RoutedEventArgs e)
        {
            bool enabled = ChkEnableAudio.IsChecked == true;
            _isAudioEnabled = enabled;
            _audioPlayer.IsEnabled = enabled;
            if (!enabled)
            {
                _audioPlayer.Clear();
            }
        }

        private void BtnApplyPreset_Click(object sender, RoutedEventArgs e)
        {
            if (_server == null || !_server.IsClientConnected)
            {
                MessageBox.Show("Please connect an Android device before applying quality presets.", "Suryacast", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            ConfigInfo preset = PresetCatalog.GetPreset(CmbPreset.SelectedIndex, _isUsbClient);
            byte[] payload = ProtocolSerializer.SerializeConfigInfo(preset);
            bool sent = _server.SendFrame(ProtocolConstants.TYPE_CONFIG_REQUEST, payload);
            if (sent)
            {
                TxtStatus.Text = $"Applied Preset: {preset.Width}x{preset.Height} @ {preset.Fps}fps ({preset.BitrateKbps / 1000} Mbps) to Phone";
            }
        }

        private void ViewportGrid_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2)
            {
                ToggleObsCleanMode();
                return;
            }

            if (e.ChangedButton == MouseButton.Left)
            {
                ForwardTouch(TouchEvent.ACTION_DOWN, e);
            }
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
            if (e.ChangedButton == MouseButton.Left)
            {
                ForwardTouch(TouchEvent.ACTION_UP, e);
            }
        }

        private void ForwardTouch(byte action, MouseEventArgs e)
        {
            if (ChkEnableTouch.IsChecked != true || _server == null || !_server.IsClientConnected)
            {
                _isPointerDownInVideo = false;
                return;
            }

            Point pos = e.GetPosition(ViewportGrid);
            double w = ViewportGrid.ActualWidth;
            double h = ViewportGrid.ActualHeight;
            int videoW = Volatile.Read(ref _activeVideoWidth);
            int videoH = Volatile.Read(ref _activeVideoHeight);

            bool insideVideo = ViewportTouchMapper.TryMapToVideo(
                pos.X, pos.Y, w, h, videoW, videoH, out float normX, out float normY);

            if (action == TouchEvent.ACTION_DOWN)
            {
                if (!insideVideo)
                {
                    _isPointerDownInVideo = false;
                    return;
                }
                _isPointerDownInVideo = true;
                _lastNormX = normX;
                _lastNormY = normY;
                _server.SendTouchEvent(new TouchEvent(TouchEvent.ACTION_DOWN, 0, normX, normY));
                return;
            }

            if (action == TouchEvent.ACTION_MOVE)
            {
                if (!_isPointerDownInVideo || !insideVideo) return;
                _lastNormX = normX;
                _lastNormY = normY;
                _server.SendTouchEvent(new TouchEvent(TouchEvent.ACTION_MOVE, 0, normX, normY));
                return;
            }

            if (action == TouchEvent.ACTION_UP)
            {
                if (!_isPointerDownInVideo) return;
                _isPointerDownInVideo = false;
                float upX = insideVideo ? normX : _lastNormX;
                float upY = insideVideo ? normY : _lastNormY;
                _server.SendTouchEvent(new TouchEvent(TouchEvent.ACTION_UP, 0, upX, upY));
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            _windowCts.Cancel();
            StopDiscoveryResponder();
            _apkHttpServer?.Dispose();
            _metricsTimer.Stop();
            _noticeTimer.Stop();
            _server?.Stop();
            _gpuRenderer?.Dispose();
            _videoDecoder.Dispose();
            _aacDecoder.Dispose();
            _audioPlayer.Dispose();
            base.OnClosed(e);
        }
    }
}
