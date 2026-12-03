using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Management;
using System.Text;
using System.Text.RegularExpressions;
using HyperVWorkstation.Models;
using Microsoft.Win32;

namespace HyperVWorkstation.Services;

public sealed record VmStartPreflightResult(
    bool NeedsGpuRepair,
    IReadOnlyList<string> OrphanedInstanceIds,
    int HealthyGpuCount,
    string? BlockingReason);

public sealed partial class HyperVWmiService
{
    private const string HyperVScopePath = @"\\.\root\virtualization\v2";
    private const string CimScopePath = @"\\.\root\cimv2";
    private const string GamingSwitchName = "VM-Gaming-Switch";

    [GeneratedRegex(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex GuidRegex();

    [GeneratedRegex(@"\\\\\?\\PCI#VEN_[^""\x00]+GPUPARAV", RegexOptions.IgnoreCase)]
    private static partial Regex GpuParavPathRegex();

    [GeneratedRegex(@"99dcd00c-fbd6-42d3-9dfd-1b5ad7058f61.{0,40}?([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex VmcxGpuAdapterGuidRegex();

    private sealed record GpuCapacityCache(int VramMb, ulong TotalUnits);

    private readonly ProxyConfigService _proxyConfig;
    private volatile GpuCapacityCache? _cachedGpuCapacity;

    public HyperVWmiService(ProxyConfigService proxyConfig)
    {
        _proxyConfig = proxyConfig;
    }

    public void InvalidateGpuCapacityCache() => _cachedGpuCapacity = null;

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

    public Task<VmStartPreflightResult> PrepareOrValidateVmForStartAsync(string vmName, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var scope = new ManagementScope(HyperVScopePath);
            scope.Connect();

            var escapedName = vmName.Replace("\\", "\\\\").Replace("'", "\\'");
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery($"SELECT Name, EnabledState FROM Msvm_ComputerSystem WHERE ElementName = '{escapedName}'"));
            using var results = searcher.Get();

            string? vmGuid = null;
            ushort rawState = 0;
            foreach (ManagementObject obj in results)
            {
                using (obj)
                {
                    var guid = obj["Name"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(guid) && Guid.TryParse(guid, out _))
                    {
                        vmGuid = guid;
                        rawState = obj["EnabledState"] is ushort u ? u : Convert.ToUInt16(obj["EnabledState"] ?? 0);
                        break;
                    }
                }
            }

            if (vmGuid is null)
            {
                return new VmStartPreflightResult(false, Array.Empty<string>(), 0, $"Виртуальная машина '{vmName}' не найдена в Hyper-V.");
            }

            // Already running -> nothing to preflight
            if (MapPowerState(rawState) == VmPowerState.Running)
            {
                return new VmStartPreflightResult(false, Array.Empty<string>(), 0, null);
            }

            // 1. Live partitionable GPUs
            var liveGpuNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using var pgSearcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT Name FROM Msvm_PartitionableGpu"));
                using var pgResults = pgSearcher.Get();
                foreach (ManagementObject obj in pgResults)
                {
                    using (obj)
                    {
                        var name = obj["Name"]?.ToString();
                        if (!string.IsNullOrWhiteSpace(name))
                        {
                            liveGpuNames.Add(name);
                        }
                    }
                }
            }
            catch
            {
                // Ignore
            }

            // 2. VM CPU, RAM, and .vmcx path
            int vmCpu = 0;
            double vmRamMb = 0;
            string? vmcxPath = null;
            var healthyAdapterGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var vmPrefix = $"Microsoft:{vmGuid}";
            using (var cpuS = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT InstanceID, VirtualQuantity FROM Msvm_ProcessorSettingData")))
            using (var cpuR = cpuS.Get())
            {
                foreach (ManagementObject obj in cpuR)
                {
                    using (obj)
                    {
                        var iid = obj["InstanceID"]?.ToString();
                        if (iid is not null && iid.StartsWith(vmPrefix + "\\", StringComparison.OrdinalIgnoreCase) && obj["VirtualQuantity"] is not null)
                        {
                            vmCpu = Convert.ToInt32(obj["VirtualQuantity"]);
                            break;
                        }
                    }
                }
            }

            using (var memS = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT InstanceID, VirtualQuantity FROM Msvm_MemorySettingData")))
            using (var memR = memS.Get())
            {
                foreach (ManagementObject obj in memR)
                {
                    using (obj)
                    {
                        var iid = obj["InstanceID"]?.ToString();
                        if (iid is not null && iid.StartsWith(vmPrefix + "\\", StringComparison.OrdinalIgnoreCase) && obj["VirtualQuantity"] is not null)
                        {
                            vmRamMb = Convert.ToDouble(obj["VirtualQuantity"]);
                            break;
                        }
                    }
                }
            }

            using (var vssdS = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT InstanceID, ConfigurationDataRoot, ConfigurationFile FROM Msvm_VirtualSystemSettingData")))
            using (var vssdR = vssdS.Get())
            {
                foreach (ManagementObject obj in vssdR)
                {
                    using (obj)
                    {
                        var iid = obj["InstanceID"]?.ToString();
                        if (!string.Equals(iid, vmPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                        var root = obj["ConfigurationDataRoot"]?.ToString();
                        var file = obj["ConfigurationFile"]?.ToString();
                        if (!string.IsNullOrWhiteSpace(root) && !string.IsNullOrWhiteSpace(file))
                        {
                            vmcxPath = Path.Combine(root, file);
                        }
                        break;
                    }
                }
            }

            try
            {
                using var gpuS = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT InstanceID FROM Msvm_GpuPartitionSettingData"));
                using var gpuR = gpuS.Get();
                foreach (ManagementObject obj in gpuR)
                {
                    using (obj)
                    {
                        var iid = obj["InstanceID"]?.ToString();
                        if (iid is null || !iid.StartsWith(vmPrefix + "\\", StringComparison.OrdinalIgnoreCase)) continue;
                        var slash = iid.LastIndexOf('\\');
                        if (slash > 0 && slash + 1 < iid.Length)
                        {
                            healthyAdapterGuids.Add(iid[(slash + 1)..]);
                        }
                    }
                }
            }
            catch
            {
                // Ignore if GPU-PV class unavailable
            }

            // 3. Check host CPU & RAM limits
            var cimScope = new ManagementScope(CimScopePath);
            cimScope.Connect();
            var hostCores = Environment.ProcessorCount;
            double hostTotalRamMb = 0;
            double hostFreeRamMb = 0;

            using (var csS = new ManagementObjectSearcher(cimScope, new ObjectQuery("SELECT NumberOfLogicalProcessors, TotalPhysicalMemory FROM Win32_ComputerSystem")))
            using (var csR = csS.Get())
            {
                foreach (ManagementObject obj in csR)
                {
                    using (obj)
                    {
                        if (obj["NumberOfLogicalProcessors"] is not null)
                        {
                            hostCores = Convert.ToInt32(obj["NumberOfLogicalProcessors"]);
                        }
                        if (obj["TotalPhysicalMemory"] is not null)
                        {
                            hostTotalRamMb = Convert.ToDouble(obj["TotalPhysicalMemory"]) / (1024.0 * 1024.0);
                        }
                        break;
                    }
                }
            }

            using (var osS = new ManagementObjectSearcher(cimScope, new ObjectQuery("SELECT FreePhysicalMemory FROM Win32_OperatingSystem")))
            using (var osR = osS.Get())
            {
                foreach (ManagementObject obj in osR)
                {
                    using (obj)
                    {
                        if (obj["FreePhysicalMemory"] is not null)
                        {
                            hostFreeRamMb = Convert.ToDouble(obj["FreePhysicalMemory"]) / 1024.0;
                        }
                        break;
                    }
                }
            }

            if (vmCpu > 0 && hostCores > 0 && vmCpu > hostCores)
            {
                return new VmStartPreflightResult(false, Array.Empty<string>(), healthyAdapterGuids.Count,
                    $"На хосте недостаточно потоков CPU: ВМ '{vmName}' настроена на {vmCpu} vCPU, а доступно {hostCores}. Уменьшите количество ядер в Настройках ВМ.");
            }

            if (vmRamMb > 0 && hostTotalRamMb > 0 && vmRamMb > hostTotalRamMb)
            {
                return new VmStartPreflightResult(false, Array.Empty<string>(), healthyAdapterGuids.Count,
                    $"На хосте недостаточно физической памяти: ВМ '{vmName}' требует {vmRamMb / 1024.0:0.#} ГБ RAM, всего на хосте {hostTotalRamMb / 1024.0:0.#} ГБ.");
            }

            if (vmRamMb > 0 && hostFreeRamMb > 0 && (hostFreeRamMb + 256.0) < vmRamMb)
            {
                return new VmStartPreflightResult(false, Array.Empty<string>(), healthyAdapterGuids.Count,
                    $"Недостаточно свободной ОЗУ для запуска '{vmName}': требуется {vmRamMb / 1024.0:0.#} ГБ, свободно {hostFreeRamMb / 1024.0:0.#} ГБ. Закройте часть программ или других ВМ.");
            }

            // 4. Inspect .vmcx for orphaned GPU-PV adapters from previous hardware
            IReadOnlyList<string> orphanedInstanceIds = Array.Empty<string>();
            if (!string.IsNullOrWhiteSpace(vmcxPath) && File.Exists(vmcxPath))
            {
                try
                {
                    using var fs = new FileStream(vmcxPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    var bytes = new byte[fs.Length];
                    var totalRead = 0;
                    while (totalRead < bytes.Length)
                    {
                        var read = fs.Read(bytes, totalRead, bytes.Length - totalRead);
                        if (read == 0) break;
                        totalRead += read;
                    }

                    var orphanedGuids = ExtractOrphanedGpuAdapterGuidsFromVmcx(bytes, liveGpuNames, healthyAdapterGuids);
                    if (orphanedGuids.Count > 0)
                    {
                        var vmGuidUpper = vmGuid.ToUpperInvariant();
                        orphanedInstanceIds = orphanedGuids.Select(g => $"Microsoft:{vmGuidUpper}\\{g}").ToList();
                    }
                }
                catch
                {
                    // Ignore locked/unreadable .vmcx and let Hyper-V proceed
                }
            }

            var needsGpuRepair = orphanedInstanceIds.Count > 0;
            if ((healthyAdapterGuids.Count > 0 || needsGpuRepair) && liveGpuNames.Count == 0)
            {
                return new VmStartPreflightResult(needsGpuRepair, orphanedInstanceIds, healthyAdapterGuids.Count,
                    $"ВМ '{vmName}' настроена с GPU-PV, но на хосте не найден поддерживающий GPU-PV адаптер (Msvm_PartitionableGpu пуст). Проверьте драйвер видеокарты или выберите 0 MB VRAM в Настройках ВМ.");
            }

            return new VmStartPreflightResult(needsGpuRepair, orphanedInstanceIds, healthyAdapterGuids.Count, null);
        }, cancellationToken);
    }

    /// <summary>
    /// Detects orphaned GPU-PV adapter GUIDs in a Hyper-V .vmcx file whose bound PCI device path no longer exists on the host.
    /// </summary>
    public static IReadOnlyList<string> ExtractOrphanedGpuAdapterGuidsFromVmcx(
        byte[] vmcxBytes,
        ISet<string> livePartitionableGpuNames,
        ISet<string> healthyAdapterGuids)
    {
        if (vmcxBytes.Length == 0) return Array.Empty<string>();

        var text = Encoding.Unicode.GetString(vmcxBytes);
        var hasStalePath = false;
        foreach (Match pathMatch in GpuParavPathRegex().Matches(text))
        {
            if (!livePartitionableGpuNames.Contains(pathMatch.Value))
            {
                hasStalePath = true;
                break;
            }
        }

        if (!hasStalePath)
        {
            return Array.Empty<string>();
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match guidMatch in VmcxGpuAdapterGuidRegex().Matches(text))
        {
            var g = guidMatch.Groups[1].Value;
            if (!healthyAdapterGuids.Contains(g) && seen.Add(g))
            {
                result.Add(g);
            }
        }

        return result;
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

            var vmGuid = targetVm["Name"]?.ToString() ?? string.Empty;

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
                        await WaitForConcreteJobAsync(scope, jobPath, vmName, vmGuid, cancellationToken).ConfigureAwait(false);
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

    private static async Task WaitForConcreteJobAsync(
        ManagementScope scope,
        string jobPath,
        string vmName,
        string vmGuid,
        CancellationToken cancellationToken)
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
                var baseMessage = string.IsNullOrWhiteSpace(desc)
                    ? $"Задача Hyper-V завершилась с ошибкой (код {code})."
                    : desc;

                if (baseMessage.Contains("0x800705AA", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(code, "32768", StringComparison.Ordinal)
                    || baseMessage.Contains("ресурсов", StringComparison.OrdinalIgnoreCase))
                {
                    var vmmsHint = TryReadRecentVmmsGpuErrorHint();
                    if (!string.IsNullOrWhiteSpace(vmmsHint))
                    {
                        baseMessage = $"{baseMessage}\nПричина Hyper-V: {vmmsHint}";
                    }
                }

                throw new InvalidOperationException(baseMessage);
            }

            await Task.Delay(150, cancellationToken).ConfigureAwait(false);
        }

        throw new TimeoutException("Превышено время ожидания смены состояния виртуальной машины.");
    }

    private static string? TryReadRecentVmmsGpuErrorHint()
    {
        try
        {
            var query = new EventLogQuery("Microsoft-Windows-Hyper-V-VMMS-Admin", PathType.LogName, "*[System[(EventID=34506) and TimeCreated[timediff(@SystemTime) <= 30000]]]")
            {
                ReverseDirection = true
            };
            using var reader = new EventLogReader(query);
            using var record = reader.ReadEvent();
            return record?.FormatDescription()?.Trim();
        }
        catch
        {
            return null;
        }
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

    public sealed record VideoControllerCandidate(string Name, string PnpId, ulong? AdapterRam);
    public sealed record PartitionableGpuCandidate(string PnpId, ulong MaxPartitionVram);

    public static (VideoControllerCandidate? Controller, ulong TotalPartitionUnits) SelectPreferredPhysicalGpu(
        IReadOnlyList<VideoControllerCandidate> allControllers,
        IReadOnlyList<PartitionableGpuCandidate> partitionableGpus)
    {
        var physical = allControllers
            .Where(c => c.PnpId.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase)
                        && !c.Name.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase)
                        && !c.Name.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase)
                        && !c.Name.Contains("Virtual Display", StringComparison.OrdinalIgnoreCase)
                        && !c.Name.Contains("MttVDD", StringComparison.OrdinalIgnoreCase)
                        && !c.Name.Contains("Parsec", StringComparison.OrdinalIgnoreCase)
                        && !c.Name.Contains("LuminonCore", StringComparison.OrdinalIgnoreCase))
            .ToList();

        static int ScoreController(string name)
        {
            if (name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
                || name.Contains("GeForce", StringComparison.OrdinalIgnoreCase)
                || name.Contains("RTX", StringComparison.OrdinalIgnoreCase)
                || name.Contains("GTX", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Radeon RX", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Radeon Pro", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Arc", StringComparison.OrdinalIgnoreCase))
            {
                return 100;
            }
            if (name.Contains("AMD", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Radeon", StringComparison.OrdinalIgnoreCase))
            {
                return 50;
            }
            return 10;
        }

        if (partitionableGpus.Count > 0)
        {
            VideoControllerCandidate? bestMatched = null;
            ulong bestUnits = 1_000_000_000UL;
            var bestScore = -1;

            foreach (var pg in partitionableGpus)
            {
                var match = physical.FirstOrDefault(c => string.Equals(c.PnpId, pg.PnpId, StringComparison.OrdinalIgnoreCase));
                var score = match is not null ? ScoreController(match.Name) + 1000 : (pg.PnpId.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase) || pg.PnpId.Contains("VEN_1002", StringComparison.OrdinalIgnoreCase) ? 50 : 0);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestMatched = match;
                    bestUnits = pg.MaxPartitionVram > 0 ? pg.MaxPartitionVram : 1_000_000_000UL;
                }
            }

            if (bestMatched is not null)
            {
                return (bestMatched, bestUnits);
            }
        }

        var fallback = physical.OrderByDescending(c => ScoreController(c.Name)).FirstOrDefault()
                       ?? allControllers.FirstOrDefault();
        var fallbackUnits = partitionableGpus.FirstOrDefault(p => p.MaxPartitionVram > 0)?.MaxPartitionVram ?? 1_000_000_000UL;
        return (fallback, fallbackUnits);
    }

    private static (string GpuName, int VramMb, ulong TotalPartitionUnits) DetectHostPhysicalGpu(
        ManagementScope cimScope,
        ManagementScope? existingHyperVScope = null)
    {
        var partGpus = new List<PartitionableGpuCandidate>();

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
                    var pnpId = string.Empty;
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        var m = Regex.Match(name, @"^\\\\\?\\(PCI#[^#]+#[^#]+)#\{", RegexOptions.IgnoreCase);
                        if (m.Success)
                        {
                            pnpId = m.Groups[1].Value.Replace('#', '\\');
                        }
                    }
                    var max = obj["MaxPartitionVRAM"] is not null ? Convert.ToUInt64(obj["MaxPartitionVRAM"]) : 1_000_000_000UL;
                    partGpus.Add(new PartitionableGpuCandidate(pnpId, max > 0 ? max : 1_000_000_000UL));
                }
            }
        }
        catch
        {
            // Ignore if Hyper-V GPU-PV class unavailable
        }

        var selectedName = string.Empty;
        string? selectedPnpId = null;
        var selectedVramMb = 4096;
        ulong? fallbackAdapterRam = null;
        ulong totalPartitionUnits = 1_000_000_000UL;

        using (var s = new ManagementObjectSearcher(cimScope, new ObjectQuery("SELECT Name, AdapterRAM, PNPDeviceID FROM Win32_VideoController")))
        using (var res = s.Get())
        {
            var candidates = new List<VideoControllerCandidate>();
            foreach (ManagementObject obj in res)
            {
                using (obj)
                {
                    var name = obj["Name"]?.ToString()?.Trim();
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    var pnpId = obj["PNPDeviceID"]?.ToString()?.Trim() ?? string.Empty;
                    ulong? adapterRam = obj["AdapterRAM"] is not null ? Convert.ToUInt64(obj["AdapterRAM"]) : null;
                    candidates.Add(new VideoControllerCandidate(name, pnpId, adapterRam));
                }
            }

            var (chosen, units) = SelectPreferredPhysicalGpu(candidates, partGpus);
            totalPartitionUnits = units;
            if (chosen is not null)
            {
                selectedName = chosen.Name;
                selectedPnpId = chosen.PnpId;
                fallbackAdapterRam = chosen.AdapterRam;
            }
        }

        // Read 64-bit HardwareInformation.qwMemorySize from Display class registry for >4GB GPUs (e.g., 8GB RX 580 / RTX 2060S)
        var regBytes = TryReadGpuMemoryBytesFromRegistry(selectedName, selectedPnpId);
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
