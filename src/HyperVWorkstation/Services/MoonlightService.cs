using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace HyperVWorkstation.Services;

public sealed class MoonlightService
{
    private readonly PathResolver _paths;

    public MoonlightService(PathResolver paths)
    {
        _paths = paths;
    }

    public string? FindExecutable() => _paths.FindMoonlightExecutable();
    public string? FindInstaller() => _paths.FindMoonlightInstaller();

    public void LaunchStream(string guestIp, int resolutionIndex, int fpsIndex, int modeIndex)
    {
        var exe = FindExecutable()
                  ?? throw new FileNotFoundException("Клиент Moonlight.exe не найден.");

        var modeArg = modeIndex == 0 ? "--display-mode windowed" : "--display-mode fullscreen";
        var resArg = resolutionIndex switch
        {
            0 => "--width 1024 --height 768",
            1 => "--720",
            _ => "--1080"
        };
        var fpsArg = fpsIndex == 0 ? "--fps 60" : "--fps 120";
        var args = $"stream {guestIp} Desktop {modeArg} {resArg} {fpsArg}";

        Process.Start(new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args,
            UseShellExecute = true
        });
    }

    public async Task PairAsync(string guestIp, string pin, Action<string> log, CancellationToken cancellationToken = default)
    {
        var exe = FindExecutable();
        if (!string.IsNullOrWhiteSpace(exe))
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = $"pair {guestIp} --pin {pin}",
                    UseShellExecute = true
                });
                await Task.Delay(2000, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log($"[!] Ошибка запуска Moonlight: {ex.Message}");
            }
        }
        else
        {
            log("[!] Moonlight.exe не найден — отправляю PIN напрямую в Sunshine API...");
        }

        // Submit PIN to Sunshine Web API on guest
        try
        {
            using var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
            };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };

            var authToken = Convert.ToBase64String(Encoding.ASCII.GetBytes("admin:admin1234"));
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", authToken);

            var pairUrl = $"https://{guestIp}:47990/api/pin";
            string? pendingJson = null;
            try
            {
                pendingJson = await http.GetStringAsync(pairUrl, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Ignore GET error and attempt direct POST fallback
            }

            string postPayload;
            string? deviceName = null;
            if (!string.IsNullOrWhiteSpace(pendingJson))
            {
                using var doc = JsonDocument.Parse(pendingJson);
                if (doc.RootElement.TryGetProperty("pairings", out var pairings)
                    && pairings.ValueKind == JsonValueKind.Array
                    && pairings.GetArrayLength() > 0)
                {
                    var first = pairings[0];
                    var pId = first.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
                    deviceName = first.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : "Moonlight";
                    postPayload = JsonSerializer.Serialize(new { pairing_id = pId, pin, name = deviceName });
                }
                else
                {
                    postPayload = JsonSerializer.Serialize(new { pin });
                }
            }
            else
            {
                postPayload = JsonSerializer.Serialize(new { pin });
            }

            using var content = new StringContent(postPayload, Encoding.UTF8, "application/json");
            using var resp = await http.PostAsync(pairUrl, content, cancellationToken).ConfigureAwait(false);

            if (resp.IsSuccessStatusCode)
            {
                log(deviceName is not null
                    ? $"[+] PIN успешно подтвержден в Sunshine API для устройства '{deviceName}'."
                    : "[+] Запрос PIN отправлен в Sunshine API.");
            }
            else
            {
                log($"[!] Sunshine API ответил статусом {(int)resp.StatusCode} ({resp.ReasonPhrase}).");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            log($"[!] Замечание при передаче PIN через API: {ex.Message}");
        }
    }
}
