using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Suryacast.Core.Network;
using Suryacast.Core.Protocol;

namespace Suryacast.Core.Adb
{
    public class ApkHttpServer : IDisposable
    {
        private TcpListener? _listener;
        private CancellationTokenSource? _cts;
        private readonly int _configuredPort;
        private readonly string? _customApkPath;
        private readonly int _videoPort;
        private readonly int _audioControlPort;

        public bool IsRunning { get; private set; }
        public int Port { get; private set; }

        public ApkHttpServer(
            int port = 8889,
            string? customApkPath = null,
            int videoPort = ProtocolConstants.DEFAULT_PORT,
            int audioControlPort = ProtocolConstants.DEFAULT_AUDIO_CONTROL_PORT)
        {
            _configuredPort = port;
            Port = port;
            _customApkPath = customApkPath;
            _videoPort = videoPort;
            _audioControlPort = audioControlPort;
        }

        public static string GetLocalIpAddress()
        {
            return LanIpResolver.GetBestLanIpAddress();
        }

        public static byte[] BuildQrPngBytes(string url)
        {
            return QrCodePngEncoder.EncodeTextToPng(url);
        }

        public string GetDownloadUrl()
        {
            string ip = GetLocalIpAddress();
            return $"http://{ip}:{Port}/";
        }

        public string GetConnectDeepLinkUrl()
        {
            string ip = GetLocalIpAddress();
            return $"suryacast://connect?host={ip}&port={_videoPort}&audioPort={_audioControlPort}";
        }

        public void Start()
        {
            if (IsRunning) return;

            try
            {
                _cts = new CancellationTokenSource();
                try
                {
                    _listener = new TcpListener(IPAddress.Any, _configuredPort);
                    _listener.Start();
                }
                catch (SocketException) when (_configuredPort != 0)
                {
                    _listener?.Stop();
                    _listener = new TcpListener(IPAddress.Any, 0);
                    _listener.Start();
                }

                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                IsRunning = true;

                Task.Run(() => AcceptLoopAsync(_cts.Token));
            }
            catch (Exception)
            {
                _listener?.Stop();
                _listener = null;
                IsRunning = false;
            }
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _listener != null)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync(ct);
                    _ = Task.Run(() => HandleClientAsync(client));
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    if (ct.IsCancellationRequested) break;
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 5000;
                    client.SendTimeout = 15000;

                    using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);

                    string? requestLine = await reader.ReadLineAsync();
                    if (string.IsNullOrWhiteSpace(requestLine)) return;

                    // Read headers until blank line
                    string? headerLine;
                    while (!string.IsNullOrEmpty(headerLine = await reader.ReadLineAsync())) { }

                    string[] parts = requestLine.Split(' ');
                    string path = parts.Length > 1 ? parts[1] : "/";

                    if (path.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) || path.Contains("download", StringComparison.OrdinalIgnoreCase))
                    {
                        var adbService = new AdbService(customApkPath: _customApkPath);
                        string? apkPath = adbService.FindApkPath();

                        if (!string.IsNullOrEmpty(apkPath) && File.Exists(apkPath))
                        {
                            byte[] apkBytes = await File.ReadAllBytesAsync(apkPath);
                            string headers = "HTTP/1.1 200 OK\r\n" +
                                             "Content-Type: application/vnd.android.package-archive\r\n" +
                                             "Content-Disposition: attachment; filename=\"SuryacastCompanion.apk\"\r\n" +
                                             $"Content-Length: {apkBytes.Length}\r\n" +
                                             "Connection: close\r\n\r\n";

                            byte[] headerBytes = Encoding.UTF8.GetBytes(headers);
                            await stream.WriteAsync(headerBytes, 0, headerBytes.Length);
                            await stream.WriteAsync(apkBytes, 0, apkBytes.Length);
                            await stream.FlushAsync();
                            return;
                        }

                        byte[] notFound = Encoding.UTF8.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 17\r\nConnection: close\r\n\r\nAPK File Not Found");
                        await stream.WriteAsync(notFound, 0, notFound.Length);
                        return;
                    }

                    if (path.Equals("/qr.png", StringComparison.OrdinalIgnoreCase))
                    {
                        byte[] qrBytes = BuildQrPngBytes(GetConnectDeepLinkUrl());
                        string qrHeaders = "HTTP/1.1 200 OK\r\n" +
                                           "Content-Type: image/png\r\n" +
                                           $"Content-Length: {qrBytes.Length}\r\n" +
                                           "Connection: close\r\n\r\n";

                        byte[] qrHeaderBytes = Encoding.UTF8.GetBytes(qrHeaders);
                        await stream.WriteAsync(qrHeaderBytes, 0, qrHeaderBytes.Length);
                        await stream.WriteAsync(qrBytes, 0, qrBytes.Length);
                        await stream.FlushAsync();
                        return;
                    }

                    // Serve HTML landing page
                    string hostIp = GetLocalIpAddress();
                    string connectUrl = GetConnectDeepLinkUrl();
                    string html = $@"<!DOCTYPE html>
<html lang=""en"">
<head>
    <meta charset=""UTF-8"">
    <meta name=""viewport"" content=""width=device-width, initial-scale=1.0"">
    <title>Suryacast 4K Companion</title>
    <style>
        body {{
            background: #0F172A;
            color: #F8FAFC;
            font-family: -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, sans-serif;
            margin: 0;
            padding: 24px;
            display: flex;
            flex-direction: column;
            align-items: center;
            min-height: 100vh;
        }}
        .card {{
            background: #1E293B;
            border: 1px solid #334155;
            border-radius: 16px;
            padding: 24px;
            max-width: 420px;
            width: 100%;
            box-shadow: 0 10px 25px rgba(0,0,0,0.5);
            text-align: center;
        }}
        .badge {{
            display: inline-block;
            background: #064E3B;
            color: #34D399;
            font-weight: bold;
            font-size: 12px;
            padding: 4px 12px;
            border-radius: 999px;
            margin-bottom: 12px;
        }}
        h1 {{
            font-size: 24px;
            margin: 0 0 8px 0;
            color: #38BDF8;
        }}
        p {{
            color: #94A3B8;
            font-size: 14px;
            line-height: 1.5;
            margin: 0 0 20px 0;
        }}
        .btn {{
            display: block;
            background: #2563EB;
            color: #FFFFFF;
            text-decoration: none;
            padding: 16px;
            border-radius: 12px;
            font-size: 16px;
            font-weight: bold;
            box-shadow: 0 4px 12px rgba(37,99,235,0.4);
            margin-bottom: 12px;
        }}
        .btn-connect {{
            background: #059669;
            box-shadow: 0 4px 12px rgba(5,150,105,0.35);
            margin-bottom: 24px;
        }}
        .steps {{
            text-align: left;
            background: #0F172A;
            border-radius: 10px;
            padding: 16px;
            font-size: 13px;
            color: #CBD5E1;
        }}
        .steps ol {{
            margin: 0;
            padding-left: 20px;
        }}
        .steps li {{
            margin-bottom: 8px;
        }}
    </style>
</head>
<body>
    <div class=""card"">
        <span class=""badge"">POCO X7 PRO / ANDROID</span>
        <h1>⚡ Suryacast 4K</h1>
        <p>Ultra-Low Latency Screen Mirroring Companion</p>
        <a class=""btn"" href=""/download"">📥 Download Companion APK</a>
        <a class=""btn btn-connect"" href=""{connectUrl}"">📡 Connect to PC ({hostIp})</a>
        <div class=""steps"">
            <strong>Easy Setup:</strong>
            <ol>
                <li>Tap <b>Download Companion APK</b> above.</li>
                <li>When downloaded, tap <b>Open</b> and <b>Install</b> (allow install from this source if prompted).</li>
                <li>Tap <b>Connect to PC</b> (or open <b>Suryacast</b> and scan the QR code) to start streaming!</li>
            </ol>
        </div>
    </div>
</body>
</html>";

                    byte[] htmlBody = Encoding.UTF8.GetBytes(html);
                    string htmlResponse = "HTTP/1.1 200 OK\r\n" +
                                         "Content-Type: text/html; charset=utf-8\r\n" +
                                         $"Content-Length: {htmlBody.Length}\r\n" +
                                         "Connection: close\r\n\r\n";

                    byte[] respHeader = Encoding.UTF8.GetBytes(htmlResponse);
                    await stream.WriteAsync(respHeader, 0, respHeader.Length);
                    await stream.WriteAsync(htmlBody, 0, htmlBody.Length);
                    await stream.FlushAsync();
                }
                catch {}
            }
        }

        public void Stop()
        {
            try
            {
                _cts?.Cancel();
                _listener?.Stop();
            }
            catch {}
            finally
            {
                _listener = null;
                IsRunning = false;
                Port = _configuredPort;
            }
        }

        public void Dispose()
        {
            Stop();
            _cts?.Dispose();
        }
    }
}