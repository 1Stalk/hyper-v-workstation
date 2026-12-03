using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using HyperVWorkstation.Models;

namespace HyperVWorkstation.Services;

public sealed partial class ProxyTestService
{
    [GeneratedRegex(@"^\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}$")]
    private static partial Regex IpOnlyRegex();

    public static Uri BuildSocks5ProxyUri(string server, int port)
    {
        var cleanHost = server.Trim();
        if (IPAddress.TryParse(cleanHost, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6 && !cleanHost.StartsWith('['))
        {
            cleanHost = $"[{cleanHost}]";
        }
        return new Uri($"socks5://{cleanHost}:{port}");
    }

    public async Task<ProxyTestResult> TestEndpointAsync(
        string server,
        int port,
        string? username,
        string? password,
        int timeoutSeconds = 6,
        CancellationToken cancellationToken = default)
    {
        var cleanServer = server.Trim();
        var cleanUser = username?.Trim();
        var cleanPass = password?.Trim();
        var sw = Stopwatch.StartNew();

        try
        {
            // 1. Async TCP connect latency check
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

            using (var tcp = new TcpClient())
            {
                await tcp.ConnectAsync(cleanServer, port, connectCts.Token).ConfigureAwait(false);
            }

            sw.Stop();
            var latencyMs = (int)sw.ElapsedMilliseconds;

            // 2. Native .NET 8 SOCKS5 HTTP check (.NET SocketsHttpHandler uses remote DNS with socks5:// and rejects socks5h://)
            var proxyUri = BuildSocks5ProxyUri(cleanServer, port);
            var webProxy = new WebProxy(proxyUri);
            if (!string.IsNullOrEmpty(cleanUser))
            {
                webProxy.Credentials = new NetworkCredential(cleanUser, cleanPass ?? string.Empty);
            }

            using var handler = new SocketsHttpHandler
            {
                Proxy = webProxy,
                UseProxy = true,
                ConnectTimeout = TimeSpan.FromSeconds(timeoutSeconds),
                PooledConnectionLifetime = TimeSpan.Zero
            };

            using var http = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(timeoutSeconds + 2)
            };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("HyperVWorkstation/2.0");

            Exception? lastHttpError = null;
            try
            {
                var json = await http.GetStringAsync("https://ipinfo.io/json", cancellationToken).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.TryGetProperty("ip", out var ipProp) && !string.IsNullOrWhiteSpace(ipProp.GetString()))
                {
                    return new ProxyTestResult(
                        Success: true,
                        ExitIp: ipProp.GetString(),
                        Country: root.TryGetProperty("country", out var c) ? c.GetString() : null,
                        City: root.TryGetProperty("city", out var city) ? city.GetString() : null,
                        Isp: root.TryGetProperty("org", out var org) ? org.GetString() : null,
                        LatencyMs: latencyMs,
                        Error: null);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastHttpError = ex;
            }

            foreach (var fallbackUrl in new[] { "https://api.ipify.org", "https://ifconfig.me/ip" })
            {
                try
                {
                    var ipText = (await http.GetStringAsync(fallbackUrl, cancellationToken).ConfigureAwait(false)).Trim();
                    if (IpOnlyRegex().IsMatch(ipText))
                    {
                        return new ProxyTestResult(
                            Success: true,
                            ExitIp: ipText,
                            Country: null,
                            City: null,
                            Isp: null,
                            LatencyMs: latencyMs,
                            Error: null);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastHttpError = ex;
                }
            }

            var detail = lastHttpError?.InnerException?.Message ?? lastHttpError?.Message;
            return new ProxyTestResult(
                false, null, null, null, null, latencyMs,
                string.IsNullOrWhiteSpace(detail) ? "Не удалось получить внешний IP через прокси." : detail);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new ProxyTestResult(false, null, null, null, null, 0, "Проверка отменена.");
        }
        catch (OperationCanceledException)
        {
            return new ProxyTestResult(false, null, null, null, null, 0, $"Превышен таймаут подключения ({timeoutSeconds}с) к {cleanServer}:{port}.");
        }
        catch (Exception ex)
        {
            var msg = ex.InnerException is not null && !string.IsNullOrWhiteSpace(ex.InnerException.Message)
                ? ex.InnerException.Message
                : ex.Message;
            return new ProxyTestResult(false, null, null, null, null, 0, msg);
        }
    }
}
