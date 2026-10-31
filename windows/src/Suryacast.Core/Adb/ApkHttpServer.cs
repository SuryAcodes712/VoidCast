using System;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Suryacast.Core.Adb
{
    public class ApkHttpServer : IDisposable
    {
        private HttpListener? _listener;
        private CancellationTokenSource? _cts;
        private readonly int _port;
        private readonly string? _customApkPath;

        public bool IsRunning => _listener?.IsListening == true;
        public int Port => _port;

        public ApkHttpServer(int port = 8889, string? customApkPath = null)
        {
            _port = port;
            _customApkPath = customApkPath;
        }

        public static string GetLocalIpAddress()
        {
            try
            {
                foreach (var netInterface in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (netInterface.OperationalStatus != OperationalStatus.Up ||
                        netInterface.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                        continue;

                    var ipProps = netInterface.GetIPProperties();
                    foreach (var addr in ipProps.UnicastAddresses)
                    {
                        if (addr.Address.AddressFamily == AddressFamily.InterNetwork &&
                            !IPAddress.IsLoopback(addr.Address))
                        {
                            string ipStr = addr.Address.ToString();
                            // Prefer standard home subnets: 192.168.x.x or 10.x.x.x
                            if (ipStr.StartsWith("192.168.") || ipStr.StartsWith("10."))
                            {
                                return ipStr;
                            }
                        }
                    }
                }
            }
            catch {}

            return "127.0.0.1";
        }

        public string GetDownloadUrl()
        {
            string ip = GetLocalIpAddress();
            return $"http://{ip}:{_port}/";
        }

        public void Start()
        {
            if (IsRunning) return;

            try
            {
                _listener = new HttpListener();
                _listener.Prefixes.Add($"http://*:{_port}/");
                _listener.Start();

                _cts = new CancellationTokenSource();
                Task.Run(() => ListenLoopAsync(_cts.Token));
            }
            catch
            {
                // Fallback to localhost if wildcards require admin privileges
                try
                {
                    _listener = new HttpListener();
                    _listener.Prefixes.Add($"http://localhost:{_port}/");
                    _listener.Start();
                    _cts = new CancellationTokenSource();
                    Task.Run(() => ListenLoopAsync(_cts.Token));
                }
                catch {}
            }
        }

        private async Task ListenLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _listener != null && _listener.IsListening)
            {
                try
                {
                    var context = await _listener.GetContextAsync();
                    _ = ProcessRequestAsync(context);
                }
                catch (HttpListenerException)
                {
                    break;
                }
                catch (Exception)
                {
                    if (ct.IsCancellationRequested) break;
                }
            }
        }

        private async Task ProcessRequestAsync(HttpListenerContext context)
        {
            var req = context.Request;
            var res = context.Response;

            try
            {
                string rawUrl = req.RawUrl ?? "/";

                if (rawUrl.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) || rawUrl.Contains("download", StringComparison.OrdinalIgnoreCase))
                {
                    var adbService = new AdbService(customApkPath: _customApkPath);
                    string? apkPath = adbService.FindApkPath();

                    if (!string.IsNullOrEmpty(apkPath) && File.Exists(apkPath))
                    {
                        byte[] apkBytes = await File.ReadAllBytesAsync(apkPath);
                        res.ContentType = "application/vnd.android.package-archive";
                        res.AddHeader("Content-Disposition", "attachment; filename=\"SuryacastCompanion.apk\"");
                        res.ContentLength64 = apkBytes.Length;
                        await res.OutputStream.WriteAsync(apkBytes, 0, apkBytes.Length);
                        res.Close();
                        return;
                    }

                    res.StatusCode = 404;
                    byte[] err = Encoding.UTF8.GetBytes("APK file not found on PC.");
                    await res.OutputStream.WriteAsync(err, 0, err.Length);
                    res.Close();
                    return;
                }

                // Serve mobile friendly download web page
                string html = $@"<!DOCTYPE html>
<html lang=""en"">
<head>
    <meta charset=""UTF-8"">
    <meta name=""viewport"" content=""width=device-width, initial-scale=1.0"">
    <title>Suryacast 4K Companion Install</title>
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
        <div class=""steps"">
            <strong>Easy Setup:</strong>
            <ol>
                <li>Tap <b>Download Companion APK</b> above.</li>
                <li>When downloaded, tap <b>Open</b> and <b>Install</b> (if prompted, allow install from Chrome).</li>
                <li>Open <b>Suryacast</b> on phone and tap <b>Start 4K Streaming</b>!</li>
            </ol>
        </div>
    </div>
</body>
</html>";

                byte[] htmlBytes = Encoding.UTF8.GetBytes(html);
                res.ContentType = "text/html; charset=utf-8";
                res.ContentLength64 = htmlBytes.Length;
                await res.OutputStream.WriteAsync(htmlBytes, 0, htmlBytes.Length);
                res.Close();
            }
            catch
            {
                try { res.Close(); } catch {}
            }
        }

        public void Stop()
        {
            try
            {
                _cts?.Cancel();
                _listener?.Stop();
                _listener?.Close();
            }
            catch {}
            finally
            {
                _listener = null;
            }
        }

        public void Dispose()
        {
            Stop();
            _cts?.Dispose();
        }
    }
}