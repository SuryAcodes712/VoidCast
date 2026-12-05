using System;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;

namespace Suryacast.App
{
    public partial class QrInstallWindow : Window
    {
        private readonly string _downloadUrl;

        public QrInstallWindow(byte[] qrPngBytes, string downloadUrl, string? adbHint = null)
        {
            InitializeComponent();
            _downloadUrl = downloadUrl;
            TxtUrl.Text = downloadUrl;

            if (!string.IsNullOrWhiteSpace(adbHint))
            {
                TxtAdbHint.Text = $"USB note: {adbHint}";
                HintBanner.Visibility = Visibility.Visible;
            }

            if (qrPngBytes != null && qrPngBytes.Length > 0)
            {
                using var ms = new MemoryStream(qrPngBytes);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
                ImgQrCode.Source = bmp;
            }
        }

        private void BtnCopyUrl_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Clipboard.SetText(_downloadUrl);
                BtnCopyUrl.Content = "Copied!";
            }
            catch { }
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
