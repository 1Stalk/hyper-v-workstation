using System.Text.Json.Serialization;

namespace HyperVWorkstation.Models;

public sealed class ProxyConfigFile
{
    [JsonPropertyName("profiles")]
    public List<ProxyProfile> Profiles { get; set; } = new();

    [JsonPropertyName("assignments")]
    public Dictionary<string, VmProxyAssignment> Assignments { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ProxyProfile
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("server")]
    public string Server { get; set; } = string.Empty;

    [JsonPropertyName("port")]
    public int Port { get; set; } = 1080;

    [JsonPropertyName("username")]
    public string Username { get; set; } = string.Empty;

    [JsonPropertyName("password")]
    public string Password { get; set; } = string.Empty;

    [JsonPropertyName("country")]
    public string Country { get; set; } = "Custom";

    [JsonPropertyName("city")]
    public string City { get; set; } = "Custom";

    [JsonPropertyName("isp")]
    public string Isp { get; set; } = "Custom";

    [JsonIgnore]
    public string DisplayLabel => $"{Name} [{Server}:{Port}]";
}

public sealed class VmProxyAssignment
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("profileId")]
    public string? ProfileId { get; set; }

    [JsonPropertyName("ip")]
    public string? Ip { get; set; }
}

public sealed record VmProxyState(
    string VmName,
    bool Enabled,
    string? ProfileId,
    string ProfileName,
    string? Server,
    int Port,
    bool KillSwitchActive);

public sealed record ProxyTestResult(
    bool Success,
    string? ExitIp,
    string? Country,
    string? City,
    string? Isp,
    int LatencyMs,
    string? Error);

public sealed record ParsedProxyInput(
    string Server,
    int Port,
    string Username,
    string Password,
    string SuggestedName);
