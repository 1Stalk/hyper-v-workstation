using System.Management;
using System.Text.RegularExpressions;
using HyperVWorkstation.Models;
using Microsoft.Win32;

namespace HyperVWorkstation.Services;

public sealed partial class HyperVWmiService
{
    private const string HyperVScopePath = @"\\.\root\virtualization\v2";
    private const string CimScopePath = @"\\.\root\cimv2";
    private const string GamingSwitchName = "VM-Gaming-Switch";

    [GeneratedRegex(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex GuidRegex();

    private sealed record GpuCapacityCache(int VramMb, ulong TotalUnits);

    private readonly ProxyConfigService _proxyConfig;
    private volatile GpuCapacityCache? _cachedGpuCapacity;

    public HyperVWmiService(ProxyConfigService proxyConfig)
    {
        _proxyConfig = proxyConfig;
    }

    public Task<IReadOnlyList<VmSnapshot>> GetClusterVmsAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<VmSnapshot>>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            var cfg = _proxyConfig.LoadConfig();
            var assignedNames = new HashSet<string>(cfg.Assignments.Keys, StringComparer.OrdinalIgnoreCase);

            var scope = new ManagementScope(HyperVScopePath);
            scope.Connect();

            // 1. All VMs (locale-independent: VM Name is a GUID, host Name is machine name)
            var vmsByGuid = new Dictionary<string, (string Name, string Guid, VmPowerState State)>(StringComparer.OrdinalIgnoreCase);
            using (var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT Name, ElementName, EnabledState FROM Msvm_ComputerSystem")))
            using (var results = searcher.Get())
            {
                foreach (ManagementObject obj in results)
                {
                    using (obj)
                    {
                        var guid = obj["Name"]?.ToString();
                        var elementName = obj["ElementName"]?.ToString();
                        if (string.IsNullOrWhiteSpace(guid) || string.IsNullOrWhiteSpace(elementName)) continue;
                        if (!Guid.TryParse(guid, out _)) continue;

                        var rawState = obj["EnabledState"] is ushort u ? u : Convert.ToUInt16(obj["EnabledState"] ?? 0);
                        vmsByGuid[guid] = (elementName, guid, MapPowerState(rawState));
                    }
                }
            }

            if (vmsByGuid.Count == 0)
            {
                return Array.Empty<VmSnapshot>();
            }

            cancellationToken.ThrowIfCancellationRequested();

            // 2. Find VM-Gaming-Switch GUID (if exists)
            string? gamingSwitchGuid = null;
            try
            {
                using var swSearcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT Name, ElementName FROM Msvm_VirtualEthernetSwitch"));
                using var swResults = swSearcher.Get();
                foreach (ManagementObject sw in swResults)
                {
                    using (sw)
                    {
                        if (string.Equals(sw["ElementName"]?.ToString(), GamingSwitchName, StringComparison.OrdinalIgnoreCase))
                        {
                            gamingSwitchGuid = sw["Name"]?.ToString();
                            break;
                        }
                    }
                }
            }
            catch
            {
                // Ignore if switch not yet created
            }

            // 3. Realized CPU counts
            var cpuByGuid = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            QuerySettings(scope, "SELECT InstanceID, VirtualQuantity FROM Msvm_ProcessorSettingData", (obj, vmGuid) =>
            {
                if (obj["VirtualQuantity"] is not null)
                {
                    cpuByGuid[vmGuid] = Convert.ToInt32(obj["VirtualQuantity"]);
                }
            }, vmsByGuid);

            // 4. Realized Startup RAM (VirtualQuantity is in MB)
            var ramGbByGuid = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            QuerySettings(scope, "SELECT InstanceID, VirtualQuantity FROM Msvm_MemorySettingData", (obj, vmGuid) =>
            {
                if (obj["VirtualQuantity"] is not null)
                {
                    var mb = Convert.ToDouble(obj["VirtualQuantity"]);
                    ramGbByGuid[vmGuid] = Math.Round(mb / 1024.0, 1);
                }
            }, vmsByGuid);

            // 5. GPU-PV Partition VRAM
            var (hostVramMb, totalPartitionUnits) = GetOrDetectHostGpuCapacity(scope);
            var vramMbByGuid = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            try
            {
                QuerySettings(scope, "SELECT InstanceID, MaxPartitionVRAM FROM Msvm_GpuPartitionSettingData", (obj, vmGuid) =>
                {
                    if (obj["MaxPartitionVRAM"] is not null)
                    {
                        var maxUnits = Convert.ToUInt64(obj["MaxPartitionVRAM"]);
                        vramMbByGuid[vmGuid] = ProxyQuickParser.CalculateVramMb(maxUnits, hostVramMb, totalPartitionUnits);
                    }
                }, vmsByGuid);
            }
            catch
            {
                // Host may not have GPU-PV class if Hyper-V GPU-P unavailable
            }

            // 6. Gaming Switch membership
            var onGamingSwitch = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(gamingSwitchGuid))
            {
                try
                {
                    QuerySettings(scope, "SELECT InstanceID, HostResource FROM Msvm_EthernetPortAllocationSettingData", (obj, vmGuid) =>
                    {
                        if (obj["HostResource"] is string[] resources)
                        {
                            foreach (var res in resources)
                            {
                                if (res is not null && res.Contains(gamingSwitchGuid, StringComparison.OrdinalIgnoreCase))
                                {
                                    onGamingSwitch.Add(vmGuid);
                                    break;
                                }
                            }
                        }
                    }, vmsByGuid);
                }
                catch
                {
                    // Ignore switch allocation read failures
                }
            }

            // 7. Live Guest IP addresses (for running VMs)
            var liveIpsByGuid = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using var ipSearcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT InstanceID, IPAddresses FROM Msvm_GuestNetworkAdapterConfiguration"));
                using var ipResults = ipSearcher.Get();
                foreach (ManagementObject obj in ipResults)
                {
                    using (obj)
                    {
                        var instanceId = obj["InstanceID"]?.ToString();
                        var vmGuid = ExtractMatchingVmGuid(instanceId, vmsByGuid);
                        if (vmGuid is null) continue;

                        if (obj["IPAddresses"] is string[] ips && ips.Length > 0)
                        {
                            if (!liveIpsByGuid.TryGetValue(vmGuid, out var list))
                            {
                                list = new List<string>();
                                liveIpsByGuid[vmGuid] = list;
                            }
                            list.AddRange(ips);
                        }
                    }
                }
            }
            catch
            {
                // Guest integration services may be unavailable
            }

            // Assemble filtered cluster VM snapshots
            var snapshots = new List<VmSnapshot>();
            foreach (var (guid, vm) in vmsByGuid)
            {
                var isSwitchConnected = onGamingSwitch.Contains(guid);
                var matchesFilter = vm.Name.StartsWith("Gaming-", StringComparison.OrdinalIgnoreCase)
                                    || assignedNames.Contains(vm.Name)
                                    || isSwitchConnected;
                if (!matchesFilter)
                {
                    continue;
                }

                liveIpsByGuid.TryGetValue(guid, out var liveIps);
                var resolvedIp = _proxyConfig.ResolveVmIpAddress(
                    vm.Name,
                    vm.State == VmPowerState.Running ? liveIps : null,
                    cfg);

                snapshots.Add(new VmSnapshot(
                    Name: vm.Name,
                    Guid: guid,
                    State: vm.State,
                    CpuCount: cpuByGuid.GetValueOrDefault(guid, 0),
                    RamStartupGb: ramGbByGuid.GetValueOrDefault(guid, 0),
                    VramMb: vramMbByGuid.GetValueOrDefault(guid, 0),
                    IpAddress: resolvedIp,
                    IsGamingSwitchConnected: isSwitchConnected));
            }

            return snapshots
                .OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }, cancellationToken);
    }

    public Task<IReadOnlyList<string>> GetAllVmNamesAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<string>>(() =>
        {
            var names = new List<string>();
            var scope = new ManagementScope(HyperVScopePath);
            scope.Connect();

            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT Name, ElementName FROM Msvm_ComputerSystem"));
            using var results = searcher.Get();
            foreach (ManagementObject obj in results)
            {
                using (obj)
                {
                    var guid = obj["Name"]?.ToString();
                    var name = obj["ElementName"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(guid) && !string.IsNullOrWhiteSpace(name) && Guid.TryParse(guid, out _))
                    {
                        names.Add(name);
                    }
                }
            }

            return names;
        }, cancellationToken);
    }

    public Task StartVmAsync(string vmName, CancellationToken cancellationToken = default)
        => RequestStateChangeAsync(vmName, requestedState: 2, cancellationToken);

    public Task TurnOffVmAsync(string vmName, CancellationToken cancellationToken = default)
        => RequestStateChangeAsync(vmName, requestedState: 3, cancellationToken);

    private static Task RequestStateChangeAsync(string vmName, ushort requestedState, CancellationToken cancellationToken)
    {
        return Task.Run(async () =>
        {
            var scope = new ManagementScope(HyperVScopePath);
            scope.Connect();

            var escapedName = vmName.Replace("\\", "\\\\").Replace("'", "\\'");
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery($"SELECT * FROM Msvm_ComputerSystem WHERE ElementName = '{escapedName}'"));
            using var results = searcher.Get();

            ManagementObject? targetVm = null;
            foreach (ManagementObject obj in results)
            {
                var guid = obj["Name"]?.ToString();
                if (!string.IsNullOrWhiteSpace(guid) && Guid.TryParse(guid, out _))
                {
                    targetVm = obj;
                    break;
                }
                obj.Dispose();
            }

            if (targetVm is null)
            {
                throw new InvalidOperationException($"Виртуальная машина '{vmName}' не найдена в Hyper-V.");
            }

            using (targetVm)
            {
                using var inParams = targetVm.GetMethodParameters("RequestStateChange");
                inParams["RequestedState"] = requestedState;

                using var outParams = targetVm.InvokeMethod("RequestStateChange", inParams, null);
                var returnCode = Convert.ToUInt32(outParams["ReturnValue"]);

                if (returnCode == 0)
                {
                    return;
                }

                if (returnCode == 4096)
                {
                    var jobPath = outParams["Job"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(jobPath))
                    {
                        await WaitForConcreteJobAsync(scope, jobPath, cancellationToken).ConfigureAwait(false);
                        return;
                    }
                }

                // 32775 = Invalid state for this operation (e.g. already running or already off)
                if (returnCode == 32775)
                {
                    return;
                }

                throw new InvalidOperationException($"Hyper-V RequestStateChange вернул код ошибки {returnCode}.");
            }
        }, cancellationToken);
    }

    private static async Task WaitForConcreteJobAsync(ManagementScope scope, string jobPath, CancellationToken cancellationToken)
    {
        using var job = new ManagementObject(scope, new ManagementPath(jobPath), null);
        for (var i = 0; i < 200; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            job.Get();
            var state = Convert.ToUInt16(job["JobState"]);

            // 7 = Completed
            if (state == 7)
            {
                return;
            }

            // 8 = Terminated, 9 = Killed, 10 = Exception
            if (state is 8 or 9 or 10)
            {
                var desc = job["ErrorDescription"]?.ToString();
                var code = job["ErrorCode"]?.ToString();
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(desc)
                    ? $"Задача Hyper-V завершилась с ошибкой (код {code})."
                    : desc);
            }

            await Task.Delay(150, cancellationToken).ConfigureAwait(false);
        }

        throw new TimeoutException("Превышено время ожидания смены состояния виртуальной машины.");
    }

    public Task<HostHardwareInfo> GetHostHardwareInfoAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var cpuName = "Hyper-V Host CPU";
            var logicalCores = Environment.ProcessorCount;
            var totalRamGb = 16.0;
            var gpuName = "GPU-PV Adapter";
            var gpuVramMb = 4096;
            var totalPartitionUnits = 1_000_000_000UL;

            try
            {
                var scope = new ManagementScope(CimScopePath);
                scope.Connect();

                using (var s = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT Name FROM Win32_Processor")))
                using (var res = s.Get())
                {
                    foreach (ManagementObject obj in res)
                    {
                        using (obj)
                        {
                            var name = obj["Name"]?.ToString()?.Trim();
                            if (!string.IsNullOrWhiteSpace(name))
                            {
                                cpuName = Regex.Replace(name, @"\s+", " ");
                                break;
                            }
                        }
                    }
                }

                using (var s = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT NumberOfLogicalProcessors, TotalPhysicalMemory FROM Win32_ComputerSystem")))
                using (var res = s.Get())
                {
                    foreach (ManagementObject obj in res)
                    {
                        using (obj)
                        {
                            if (obj["NumberOfLogicalProcessors"] is not null)
                            {
                                logicalCores = Convert.ToInt32(obj["NumberOfLogicalProcessors"]);
                            }
                            if (obj["TotalPhysicalMemory"] is not null)
                            {
                                totalRamGb = Math.Round(Convert.ToDouble(obj["TotalPhysicalMemory"]) / (1024.0 * 1024.0 * 1024.0), 0);
                            }
                            break;
                        }
                    }
                }

                var detectedGpu = DetectHostPhysicalGpu(scope);
                if (!string.IsNullOrWhiteSpace(detectedGpu.GpuName))
                {
                    gpuName = detectedGpu.GpuName;
                }
                gpuVramMb = detectedGpu.VramMb;
                totalPartitionUnits = detectedGpu.TotalPartitionUnits;
                _cachedGpuCapacity = new GpuCapacityCache(gpuVramMb, totalPartitionUnits);
            }
            catch
            {
                // Keep defaults
            }

            return new HostHardwareInfo(cpuName, logicalCores, totalRamGb, gpuName, gpuVramMb, totalPartitionUnits);
        }, cancellationToken);
    }

    private (int VramMb, ulong TotalUnits) GetOrDetectHostGpuCapacity(ManagementScope? existingHyperVScope = null)
    {
        if (_cachedGpuCapacity is { } cached)
        {
            return (cached.VramMb, cached.TotalUnits);
        }

        try
        {
            var cimScope = new ManagementScope(CimScopePath);
            cimScope.Connect();
            var info = DetectHostPhysicalGpu(cimScope, existingHyperVScope);
            _cachedGpuCapacity = new GpuCapacityCache(info.VramMb, info.TotalPartitionUnits);
            return (info.VramMb, info.TotalPartitionUnits);
        }
        catch
        {
            return (4096, 1_000_000_000UL);
        }
    }

    private static (string GpuName, int VramMb, ulong TotalPartitionUnits) DetectHostPhysicalGpu(
        ManagementScope cimScope,
        ManagementScope? existingHyperVScope = null)
    {
        string? partPnpId = null;
        ulong totalPartitionUnits = 1_000_000_000UL;

        try
        {
            var hvScope = existingHyperVScope ?? new ManagementScope(HyperVScopePath);
            if (existingHyperVScope is null) hvScope.Connect();

            using var pgSearcher = new ManagementObjectSearcher(hvScope, new ObjectQuery("SELECT Name, MaxPartitionVRAM FROM Msvm_PartitionableGpu"));
            using var pgResults = pgSearcher.Get();
            foreach (ManagementObject obj in pgResults)
            {
                using (obj)
                {
                    var name = obj["Name"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        var m = Regex.Match(name, @"^\\\\\?\\(PCI#[^#]+#[^#]+)#\{", RegexOptions.IgnoreCase);
                        if (m.Success)
                        {
                            partPnpId = m.Groups[1].Value.Replace('#', '\\');
                        }
                    }
                    if (obj["MaxPartitionVRAM"] is not null)
                    {
                        var max = Convert.ToUInt64(obj["MaxPartitionVRAM"]);
                        if (max > 0) totalPartitionUnits = max;
                    }
                    break;
                }
            }
        }
        catch
        {
            // Ignore if Hyper-V GPU-PV class unavailable
        }

        var selectedName = string.Empty;
        var selectedVramMb = 4096;
        ulong? fallbackAdapterRam = null;

        using (var s = new ManagementObjectSearcher(cimScope, new ObjectQuery("SELECT Name, AdapterRAM, PNPDeviceID FROM Win32_VideoController")))
        using (var res = s.Get())
        {
            var candidates = new List<(string Name, string PnpId, ulong? AdapterRam)>();
            foreach (ManagementObject obj in res)
            {
                using (obj)
                {
                    var name = obj["Name"]?.ToString()?.Trim();
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    var pnpId = obj["PNPDeviceID"]?.ToString()?.Trim() ?? string.Empty;
                    ulong? adapterRam = obj["AdapterRAM"] is not null ? Convert.ToUInt64(obj["AdapterRAM"]) : null;
                    candidates.Add((name, pnpId, adapterRam));
                }
            }

            var physical = candidates
                .Where(c => c.PnpId.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase)
                            && !c.Name.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase)
                            && !c.Name.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase)
                            && !c.Name.Contains("Virtual Display", StringComparison.OrdinalIgnoreCase)
                            && !c.Name.Contains("MttVDD", StringComparison.OrdinalIgnoreCase))
                .ToList();

            var chosen = (!string.IsNullOrWhiteSpace(partPnpId)
                ? physical.FirstOrDefault(c => string.Equals(c.PnpId, partPnpId, StringComparison.OrdinalIgnoreCase))
                : default);

            if (string.IsNullOrWhiteSpace(chosen.Name))
            {
                chosen = physical.FirstOrDefault(c =>
                             c.Name.Contains("AMD", StringComparison.OrdinalIgnoreCase)
                             || c.Name.Contains("Radeon", StringComparison.OrdinalIgnoreCase)
                             || c.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
                             || c.Name.Contains("GeForce", StringComparison.OrdinalIgnoreCase))
                         is { Name: not null } discrete
                    ? discrete
                    : physical.FirstOrDefault();
            }

            if (string.IsNullOrWhiteSpace(chosen.Name))
            {
                chosen = candidates.FirstOrDefault();
            }

            if (!string.IsNullOrWhiteSpace(chosen.Name))
            {
                selectedName = chosen.Name;
                fallbackAdapterRam = chosen.AdapterRam;
            }
        }

        // Read 64-bit HardwareInformation.qwMemorySize from Display class registry for >4GB GPUs (e.g., 8GB RX 580)
        var regBytes = TryReadGpuMemoryBytesFromRegistry(selectedName, partPnpId);
        if (regBytes is >= 256UL * 1024 * 1024)
        {
            var mb = (int)Math.Round(regBytes.Value / (1024.0 * 1024.0));
            selectedVramMb = (mb >= 4090 && mb <= 4096) ? 4096 : mb;
        }
        else if (fallbackAdapterRam is >= 256UL * 1024 * 1024)
        {
            var mb = (int)Math.Round(fallbackAdapterRam.Value / (1024.0 * 1024.0));
            selectedVramMb = (mb >= 4090 && mb <= 4096) ? 4096 : mb;
        }

        return (selectedName, selectedVramMb, totalPartitionUnits);
    }

    private static ulong? TryReadGpuMemoryBytesFromRegistry(string gpuName, string? pnpId)
    {
        try
        {
            const string displayClassPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
            using var classKey = Registry.LocalMachine.OpenSubKey(displayClassPath);
            if (classKey is null) return null;

            foreach (var subName in classKey.GetSubKeyNames())
            {
                if (!Regex.IsMatch(subName, @"^\d{4}$")) continue;
                using var sub = classKey.OpenSubKey(subName);
                if (sub is null) continue;

                var desc = sub.GetValue("DriverDesc")?.ToString();
                var matchId = sub.GetValue("MatchingDeviceId")?.ToString();
                var matches = (!string.IsNullOrWhiteSpace(gpuName) && string.Equals(desc, gpuName, StringComparison.OrdinalIgnoreCase))
                              || (!string.IsNullOrWhiteSpace(pnpId) && !string.IsNullOrWhiteSpace(matchId)
                                  && pnpId.StartsWith(matchId, StringComparison.OrdinalIgnoreCase));
                if (!matches) continue;

                if (TryConvertRegistryBytes(sub.GetValue("HardwareInformation.qwMemorySize"), out var qw) && qw >= 256UL * 1024 * 1024)
                {
                    return qw;
                }
                if (TryConvertRegistryBytes(sub.GetValue("HardwareInformation.MemorySize"), out var mem) && mem >= 256UL * 1024 * 1024)
                {
                    return mem;
                }
            }
        }
        catch
        {
            // Ignore registry read failures
        }
        return null;
    }

    private static bool TryConvertRegistryBytes(object? raw, out ulong bytes)
    {
        bytes = 0;
        switch (raw)
        {
            case long l when l > 0:
                bytes = (ulong)l;
                return true;
            case ulong ul when ul > 0:
                bytes = ul;
                return true;
            case int i when i > 0:
                bytes = (ulong)i;
                return true;
            case uint ui when ui > 0:
                bytes = ui;
                return true;
            case byte[] buf when buf.Length >= 8:
                bytes = BitConverter.ToUInt64(buf, 0);
                return true;
            case byte[] buf when buf.Length >= 4:
                bytes = BitConverter.ToUInt32(buf, 0);
                return true;
            default:
                return false;
        }
    }

    public Task<bool> CheckSwitchExistsAsync(string switchName, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            try
            {
                var scope = new ManagementScope(HyperVScopePath);
                scope.Connect();
                using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT ElementName FROM Msvm_VirtualEthernetSwitch"));
                using var results = searcher.Get();
                foreach (ManagementObject sw in results)
                {
                    using (sw)
                    {
                        if (string.Equals(sw["ElementName"]?.ToString(), switchName, StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                }
            }
            catch
            {
                // Ignore
            }
            return false;
        }, cancellationToken);
    }

    public Task<IReadOnlyList<string>> GetPartitionableGpuNamesAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<string>>(() =>
        {
            var gpus = new List<string>();
            try
            {
                var scope = new ManagementScope(HyperVScopePath);
                scope.Connect();
                using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT Name FROM Msvm_PartitionableGpu"));
                using var results = searcher.Get();
                foreach (ManagementObject obj in results)
                {
                    using (obj)
                    {
                        var name = obj["Name"]?.ToString();
                        if (!string.IsNullOrWhiteSpace(name))
                        {
                            gpus.Add(name);
                        }
                    }
                }
            }
            catch
            {
                // Ignore
            }
            return gpus;
        }, cancellationToken);
    }

    private static void QuerySettings(
        ManagementScope scope,
        string query,
        Action<ManagementObject, string> handle,
        Dictionary<string, (string Name, string Guid, VmPowerState State)> vmsByGuid)
    {
        using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery(query));
        using var results = searcher.Get();
        foreach (ManagementObject obj in results)
        {
            using (obj)
            {
                var instanceId = obj["InstanceID"]?.ToString();
                var vmGuid = ExtractRealizedVmGuid(instanceId, vmsByGuid);
                if (vmGuid is not null)
                {
                    handle(obj, vmGuid);
                }
            }
        }
    }

    /// <summary>
    /// Extracts the VM GUID from a Hyper-V realized setting InstanceID ("Microsoft:{VM_GUID}\...").
    /// Ignores snapshots because snapshot InstanceIDs start with Snapshot GUID, which is not in vmsByGuid.
    /// </summary>
    public static string? ExtractRealizedVmGuid<T>(string? instanceId, IDictionary<string, T> vmsByGuid)
    {
        if (string.IsNullOrWhiteSpace(instanceId)) return null;

        const string prefix = "Microsoft:";
        if (!instanceId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var slashIdx = instanceId.IndexOf('\\', prefix.Length);
        var candidate = slashIdx > prefix.Length
            ? instanceId.Substring(prefix.Length, slashIdx - prefix.Length)
            : instanceId.Substring(prefix.Length);

        return vmsByGuid.ContainsKey(candidate) ? candidate : null;
    }

    /// <summary>
    /// Extracts any GUID segment from InstanceID that matches a known VM GUID (handles GuestNetworkAdapterConfiguration formats).
    /// </summary>
    public static string? ExtractMatchingVmGuid<T>(string? instanceId, IDictionary<string, T> vmsByGuid)
    {
        if (string.IsNullOrWhiteSpace(instanceId)) return null;

        foreach (Match match in GuidRegex().Matches(instanceId))
        {
            if (vmsByGuid.ContainsKey(match.Value))
            {
                return match.Value;
            }
        }

        return null;
    }

    public static VmPowerState MapPowerState(ushort enabledState) => enabledState switch
    {
        2 => VmPowerState.Running,
        3 => VmPowerState.Off,
        4 or 32773 => VmPowerState.Stopping,
        6 or 32769 or 32771 => VmPowerState.Saved,
        9 or 32768 or 32776 => VmPowerState.Paused,
        10 or 32770 or 32777 => VmPowerState.Starting,
        _ => VmPowerState.Unknown
    };
}
