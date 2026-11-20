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

    public async Task<ProxyTestResult> TestEndpointAsync(
        string server,
        int port,
        string? username,
        string? password,
        int timeoutSeconds = 6,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();

        try
        {
            // 1. Async TCP connect latency check
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

            using (var tcp = new TcpClient())
            {
                await tcp.ConnectAsync(server, port, connectCts.Token).ConfigureAwait(false);
            }

            sw.Stop();
            var latencyMs = (int)sw.ElapsedMilliseconds;

            // 2. Native .NET 8 SOCKS5h HTTP check (remote DNS resolution via socks5h://)
            var proxyUri = new Uri($"socks5h://{server}:{port}");
            var webProxy = new WebProxy(proxyUri);
            if (!string.IsNullOrEmpty(username))
            {
                webProxy.Credentials = new NetworkCredential(username, password ?? string.Empty);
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
            catch
            {
                // Fallback to api.ipify.org
            }

            var ipText = (await http.GetStringAsync("https://api.ipify.org", cancellationToken).ConfigureAwait(false)).Trim();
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

            return new ProxyTestResult(false, null, null, null, null, latencyMs, "Не удалось получить внешний IP через прокси.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new ProxyTestResult(false, null, null, null, null, 0, "Проверка отменена.");
        }
        catch (OperationCanceledException)
        {
            return new ProxyTestResult(false, null, null, null, null, 0, $"Превышен таймаут подключения ({timeoutSeconds}с) к {server}:{port}.");
        }
        catch (Exception ex)
        {
            return new ProxyTestResult(false, null, null, null, null, 0, ex.Message);
        }
    }
}
