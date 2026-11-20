using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HyperVWorkstation.Models;

namespace HyperVWorkstation.Services;

public sealed partial class ProxyConfigService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly Dictionary<string, string> DefaultVmIpMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Gaming-VM1"] = "192.168.100.11",
        ["Gaming-VM2"] = "192.168.100.12",
        ["Gaming-VM3"] = "192.168.100.13",
        ["Gaming-VM4"] = "192.168.100.14",
        ["Gaming-VM5"] = "192.168.100.15",
        ["Gaming-VM6"] = "192.168.100.16",
        ["AM1"] = "192.168.100.11",
        ["AM2"] = "192.168.100.12",
        ["AM3"] = "192.168.100.13",
        ["AM4"] = "192.168.100.14",
        ["AM5"] = "192.168.100.15",
        ["AM6"] = "192.168.100.16"
    };

    [GeneratedRegex(@"(\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex VmNumberRegex();

    [GeneratedRegex(@"^\d+\.\d+\.\d+\.\d+$")]
    private static partial Regex Ipv4Regex();

    private readonly string _profilesFile;
    private readonly string _exampleFile;
    private readonly object _sync = new();
    private ProxyConfigFile? _cachedConfig;
    private DateTime _cachedWriteTimeUtc = DateTime.MinValue;

    public ProxyConfigService(PathResolver paths)
        : this(paths.ProfilesFile, paths.ProfilesExampleFile)
    {
    }

    public ProxyConfigService(string profilesFile, string exampleFile)
    {
        _profilesFile = profilesFile;
        _exampleFile = exampleFile;
    }

    public void InvalidateCache()
    {
        lock (_sync)
        {
            _cachedConfig = null;
            _cachedWriteTimeUtc = DateTime.MinValue;
        }
    }

    public ProxyConfigFile LoadConfig()
    {
        lock (_sync)
        {
            var dir = Path.GetDirectoryName(_profilesFile);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            if (File.Exists(_profilesFile))
            {
                var writeTime = File.GetLastWriteTimeUtc(_profilesFile);
                if (_cachedConfig is not null && writeTime == _cachedWriteTimeUtc)
                {
                    return CloneConfig(_cachedConfig);
                }

                try
                {
                    var raw = File.ReadAllText(_profilesFile, Encoding.UTF8);
                    var parsed = JsonSerializer.Deserialize<ProxyConfigFile>(raw, JsonOptions) ?? new ProxyConfigFile();
                    parsed.Profiles ??= new List<ProxyProfile>();
                    parsed.Assignments = parsed.Assignments is null
                        ? new Dictionary<string, VmProxyAssignment>(StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, VmProxyAssignment>(parsed.Assignments, StringComparer.OrdinalIgnoreCase);

                    if (RepairDuplicateProfileIds(parsed))
                    {
                        SaveConfigInternal(parsed);
                        return CloneConfig(parsed);
                    }

                    _cachedConfig = parsed;
                    _cachedWriteTimeUtc = writeTime;
                    return CloneConfig(parsed);
                }
                catch
                {
                    if (_cachedConfig is not null)
                    {
                        return CloneConfig(_cachedConfig);
                    }
                }
            }

            if (File.Exists(_exampleFile))
            {
                try
                {
                    File.Copy(_exampleFile, _profilesFile, overwrite: true);
                    return LoadConfig();
                }
                catch
                {
                    // Fall through to clean default
                }
            }

            var clean = new ProxyConfigFile();
            SaveConfigInternal(clean);
            return CloneConfig(clean);
        }
    }

    public void SaveConfig(ProxyConfigFile config)
    {
        lock (_sync)
        {
            SaveConfigInternal(config);
        }
    }

    public ProxyProfile AddProfile(string name, string server, int port, string username, string password)
    {
        lock (_sync)
        {
            var cfg = LoadConfig();
            var nextIndex = cfg.Profiles.Count + 1;
            var newId = $"proxy-{nextIndex}";
            while (cfg.Profiles.Any(p => string.Equals(p.Id, newId, StringComparison.OrdinalIgnoreCase)))
            {
                nextIndex++;
                newId = $"proxy-{nextIndex}";
            }

            var profile = new ProxyProfile
            {
                Id = newId,
                Name = string.IsNullOrWhiteSpace(name) ? "SOCKS5 Proxy" : name.Trim(),
                Server = server.Trim(),
                Port = port,
                Username = username.Trim(),
                Password = password.Trim(),
                Country = "Custom",
                City = "Custom",
                Isp = "Custom"
            };

            cfg.Profiles.Add(profile);
            SaveConfigInternal(cfg);
            return profile;
        }
    }

    public void EnsureVmAssignmentIp(string vmName, string ip)
    {
        lock (_sync)
        {
            var cfg = LoadConfig();
            if (!cfg.Assignments.TryGetValue(vmName, out var assignment))
            {
                cfg.Assignments[vmName] = new VmProxyAssignment
                {
                    Enabled = false,
                    ProfileId = null,
                    Ip = ip
                };
            }
            else if (string.IsNullOrWhiteSpace(assignment.Ip))
            {
                assignment.Ip = ip;
            }
            SaveConfigInternal(cfg);
        }
    }

    public VmProxyState GetVmProxyState(string vmName, ProxyConfigFile? config = null)
    {
        var cfg = config ?? LoadConfig();
        cfg.Assignments.TryGetValue(vmName, out var assign);

        var enabled = assign?.Enabled ?? false;
        var profileId = assign?.ProfileId;

        if (enabled && !string.IsNullOrWhiteSpace(profileId))
        {
            var profile = cfg.Profiles.FirstOrDefault(p =>
                string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase));
            if (profile is not null)
            {
                return new VmProxyState(
                    VmName: vmName,
                    Enabled: true,
                    ProfileId: profile.Id,
                    ProfileName: profile.Name,
                    Server: profile.Server,
                    Port: profile.Port,
                    KillSwitchActive: true);
            }
        }

        return new VmProxyState(
            VmName: vmName,
            Enabled: false,
            ProfileId: profileId,
            ProfileName: "Прямой Интернет (IP Хоста)",
            Server: null,
            Port: 0,
            KillSwitchActive: false);
    }

    public bool HasAnyEnabledProxy(ProxyConfigFile? config = null)
    {
        var cfg = config ?? LoadConfig();
        return cfg.Assignments.Values.Any(a => a.Enabled && !string.IsNullOrWhiteSpace(a.ProfileId));
    }

    public string ResolveVmIpAddress(string vmName, IEnumerable<string>? liveIps, ProxyConfigFile? config = null)
    {
        // 1. Live IP from Hyper-V GuestNetworkAdapterConfiguration
        if (liveIps is not null)
        {
            var validLive = liveIps
                .Where(ip => !string.IsNullOrWhiteSpace(ip)
                             && Ipv4Regex().IsMatch(ip)
                             && !ip.StartsWith("169.254.", StringComparison.Ordinal)
                             && ip != "0.0.0.0")
                .ToList();

            var natIp = validLive.FirstOrDefault(ip => ip.StartsWith("192.168.100.", StringComparison.Ordinal));
            if (!string.IsNullOrWhiteSpace(natIp))
            {
                return natIp;
            }

            if (validLive.Count > 0)
            {
                return validLive[0];
            }
        }

        // 2. Static IP from proxy-profiles.json
        var cfg = config ?? LoadConfig();
        if (cfg.Assignments.TryGetValue(vmName, out var assign)
            && !string.IsNullOrWhiteSpace(assign.Ip)
            && Ipv4Regex().IsMatch(assign.Ip))
        {
            return assign.Ip;
        }

        // 3. Static table fallback
        if (DefaultVmIpMap.TryGetValue(vmName, out var mapped))
        {
            return mapped;
        }

        // 4. Number suffix fallback (Gaming-VM<N> / AM<N>)
        var match = VmNumberRegex().Match(vmName);
        if (match.Success && int.TryParse(match.Groups[1].Value, out var num))
        {
            return $"192.168.100.{10 + num}";
        }

        return "192.168.100.11";
    }

    private static bool RepairDuplicateProfileIds(ProxyConfigFile config)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var changed = false;

        foreach (var profile in config.Profiles)
        {
            if (string.IsNullOrWhiteSpace(profile.Id) || !seen.Add(profile.Id))
            {
                var nextIdx = 1;
                string candidate;
                do
                {
                    candidate = $"proxy-{nextIdx++}";
                } while (seen.Contains(candidate));

                profile.Id = candidate;
                seen.Add(candidate);
                changed = true;
            }
        }

        return changed;
    }

    private void SaveConfigInternal(ProxyConfigFile config)
    {
        var dir = Path.GetDirectoryName(_profilesFile);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var json = JsonSerializer.Serialize(config, JsonOptions);
        File.WriteAllText(_profilesFile, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        _cachedConfig = CloneConfig(config);
        _cachedWriteTimeUtc = File.GetLastWriteTimeUtc(_profilesFile);
    }

    private static ProxyConfigFile CloneConfig(ProxyConfigFile source)
    {
        return new ProxyConfigFile
        {
            Profiles = source.Profiles.Select(p => new ProxyProfile
            {
                Id = p.Id,
                Name = p.Name,
                Server = p.Server,
                Port = p.Port,
                Username = p.Username,
                Password = p.Password,
                Country = p.Country,
                City = p.City,
                Isp = p.Isp
            }).ToList(),
            Assignments = source.Assignments.ToDictionary(
                kv => kv.Key,
                kv => new VmProxyAssignment
                {
                    Enabled = kv.Value.Enabled,
                    ProfileId = kv.Value.ProfileId,
                    Ip = kv.Value.Ip
                },
                StringComparer.OrdinalIgnoreCase)
        };
    }
}
