using System.Text.RegularExpressions;
using HyperVWorkstation.Models;

namespace HyperVWorkstation.Services;

public static partial class ProxyQuickParser
{
    [GeneratedRegex(@"^[a-zA-Z0-9]+://(.*)$")]
    private static partial Regex SchemeRegex();

    [GeneratedRegex(@"^(.*?):(.*?)@(.*?):(\d+)$")]
    private static partial Regex AtAuthRegex();

    [GeneratedRegex(@"^192\.168\.100\.(\d+)$")]
    private static partial Regex NatIpRegex();

    [GeneratedRegex(@"[\\/:*?""<>|]")]
    private static partial Regex InvalidVmNameCharsRegex();

    public static ParsedProxyInput? TryParse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var clean = raw.Trim();
        var schemeMatch = SchemeRegex().Match(clean);
        if (schemeMatch.Success)
        {
            clean = schemeMatch.Groups[1].Value.Trim();
        }

        // Format: user:pass@domain:port
        var atMatch = AtAuthRegex().Match(clean);
        if (atMatch.Success && int.TryParse(atMatch.Groups[4].Value, out var atPort) && atPort is > 0 and <= 65535)
        {
            var user = atMatch.Groups[1].Value.Trim();
            var pass = atMatch.Groups[2].Value.Trim();
            var host = atMatch.Groups[3].Value.Trim();
            if (!string.IsNullOrWhiteSpace(host))
            {
                return new ParsedProxyInput(host, atPort, user, pass, $"SOCKS5 {host}");
            }
        }

        // Format: domain:port:user:pass (password may contain ':'), domain:port:user, or domain:port
        var parts = clean.Split(':');
        if (parts.Length >= 2 && int.TryParse(parts[1].Trim(), out var port) && port is > 0 and <= 65535)
        {
            var host = parts[0].Trim();
            if (string.IsNullOrWhiteSpace(host))
            {
                return null;
            }

            if (parts.Length >= 4)
            {
                var user = parts[2].Trim();
                var pass = string.Join(':', parts.Skip(3)).Trim();
                return new ParsedProxyInput(host, port, user, pass, $"SOCKS5 {host}");
            }

            if (parts.Length == 3)
            {
                var user = parts[2].Trim();
                return new ParsedProxyInput(host, port, user, string.Empty, $"SOCKS5 {host}");
            }

            return new ParsedProxyInput(host, port, string.Empty, string.Empty, $"SOCKS5 {host}");
        }

        return null;
    }

    public static (bool IsValid, string? Error) ValidateNatIp(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip))
        {
            return (false, "IP адрес не может быть пустым.");
        }

        var match = NatIpRegex().Match(ip.Trim());
        if (!match.Success)
        {
            return (false, "IP адрес должен быть в сети 192.168.100.x");
        }

        var octet = int.Parse(match.Groups[1].Value);
        if (octet is < 2 or > 254)
        {
            return (false, $"Октет IP адреса ({octet}) должен быть в диапазоне 2 - 254.");
        }

        return (true, null);
    }

    public static (bool IsValid, string? Error) ValidateVmName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return (false, "Имя ВМ не может быть пустым.");
        }

        if (InvalidVmNameCharsRegex().IsMatch(name))
        {
            return (false, @"Недопустимые символы в имени (\ / : * ? "" < > |).");
        }

        return (true, null);
    }

    public static string SuggestNextFreeNatIp(IEnumerable<string?> usedIps, int startOctet = 11)
    {
        var usedOctets = new HashSet<int> { 1 };
        foreach (var ip in usedIps)
        {
            if (string.IsNullOrWhiteSpace(ip)) continue;
            var match = NatIpRegex().Match(ip.Trim());
            if (match.Success && int.TryParse(match.Groups[1].Value, out var octet))
            {
                usedOctets.Add(octet);
            }
        }

        var candidate = startOctet;
        while (candidate <= 254 && usedOctets.Contains(candidate))
        {
            candidate++;
        }

        return candidate <= 254 ? $"192.168.100.{candidate}" : "192.168.100.11";
    }

    public static ulong CalculateVramUnits(int vramMb)
        => CalculateVramUnits(vramMb, hostVramMb: 4096);

    public static ulong CalculateVramUnits(int vramMb, int hostVramMb, ulong totalPartitionUnits = 1_000_000_000UL)
    {
        if (vramMb <= 0) return 0;
        var effectiveHostMb = hostVramMb > 0 ? hostVramMb : 4096;
        var effectiveTotal = totalPartitionUnits > 0 ? totalPartitionUnits : 1_000_000_000UL;
        var scaled = (ulong)Math.Round(((double)vramMb / effectiveHostMb) * effectiveTotal);
        if (scaled == 0) return 1;
        return Math.Min(scaled, effectiveTotal);
    }

    public static int CalculateVramMb(ulong maxPartitionVramUnits)
        => CalculateVramMb(maxPartitionVramUnits, hostVramMb: 4096);

    public static int CalculateVramMb(ulong maxPartitionVramUnits, int hostVramMb, ulong totalPartitionUnits = 1_000_000_000UL)
    {
        if (maxPartitionVramUnits == 0) return 0;
        var effectiveHostMb = hostVramMb > 0 ? hostVramMb : 4096;
        var effectiveTotal = totalPartitionUnits > 0 ? totalPartitionUnits : 1_000_000_000UL;
        return (int)Math.Round(((double)maxPartitionVramUnits / effectiveTotal) * effectiveHostMb);
    }
}
