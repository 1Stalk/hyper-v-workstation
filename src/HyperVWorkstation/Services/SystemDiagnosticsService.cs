using System.IO;
using System.Management;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text.Json;
using System.Text.RegularExpressions;
using HyperVWorkstation.Models;

namespace HyperVWorkstation.Services;

public sealed class SystemDiagnosticsService
{
    private readonly PathResolver _paths;
    private readonly HyperVWmiService _wmi;

    public SystemDiagnosticsService(PathResolver paths, HyperVWmiService wmi)
    {
        _paths = paths;
        _wmi = wmi;
    }

    public async Task<SystemDiagnosticsReport> RunDiagnosticsAsync(
        string vhdDir,
        string targetVmName,
        bool skipStreaming,
        CancellationToken cancellationToken = default)
    {
        var adminTask = CheckAdminAndOsAsync(cancellationToken);
        var hyperVTask = CheckHyperVAsync(cancellationToken);
        var gpuTask = CheckGpuAsync(cancellationToken);
        var hostHwTask = _wmi.GetHostHardwareInfoAsync(cancellationToken);
        var toolsTask = Task.Run(() => CheckTools(skipStreaming), cancellationToken);
        var isoTask = Task.Run(CheckIso, cancellationToken);
        var softTask = Task.Run(CheckDesktopSoftware, cancellationToken);
        var diskTask = Task.Run(() => CheckDiskSpace(vhdDir), cancellationToken);
        var netVmTask = CheckNetworkAndVmAsync(vhdDir, targetVmName, cancellationToken);

        await Task.WhenAll(adminTask, hyperVTask, gpuTask, hostHwTask, toolsTask, isoTask, softTask, diskTask, netVmTask)
            .ConfigureAwait(false);

        var admin = await adminTask;
        var (hvCheck, showEnableHv) = await hyperVTask;
        var (gpu, isAmdGpu, activeGpus) = await gpuTask;
        var hostHw = await hostHwTask;
        var (toolsCheck, toolsReady, toolsBadge) = await toolsTask;
        var iso = await isoTask;
        var soft = await softTask;
        var disk = await diskTask;
        var (netCheck, swExists, baseExists, vmExists) = await netVmTask;

        var gpuInfoPath = Path.Combine(_paths.StagingDir, "drivers", "gpu_info.json");
        var driversStaged = Directory.Exists(Path.Combine(_paths.StagingDir, "drivers", "HostDriverStore"))
                            && File.Exists(Path.Combine(_paths.StagingDir, "guest_setup", "install_guest_tools.ps1"));
        var driversMatchHost = !driversStaged || IsStagedGpuMatchingHost(gpuInfoPath, activeGpus);
        var driversReady = driversStaged && driversMatchHost;

        if (driversStaged && !driversMatchHost && gpu.State == DiagnosticState.Ok)
        {
            gpu = gpu with
            {
                State = DiagnosticState.Warning,
                Text = $"{gpu.Text} • staging устарел",
                LogMessage = $"{gpu.LogMessage} | [!] Драйверы в staging\\drivers не совпадают с текущим GPU хоста — перевыполните Шаг 2 (02-Prepare-Drivers.ps1)."
            };
        }

        var checks = new[] { admin, hvCheck, gpu, toolsCheck, iso, soft, disk, netCheck };
        var errors = checks.Count(c => c.State == DiagnosticState.Error);
        var warnings = checks.Count(c => c.State == DiagnosticState.Warning);

        return new SystemDiagnosticsReport(
            Checks: checks,
            ErrorCount: errors,
            WarningCount: warnings,
            ShowEnableHyperVButton: showEnableHv,
            ToolsReady: toolsReady,
            NetworkReady: swExists,
            DriversReady: driversReady,
            BaseVhdReady: baseExists,
            FirstVmReady: vmExists,
            ToolsBadgeLabel: toolsBadge,
            IsAmdGpu: isAmdGpu,
            HostGpuVramMb: hostHw.GpuVramMb,
            TotalPartitionUnits: hostHw.TotalPartitionUnits);
    }

    private static Task<DiagnosticCheckResult> CheckAdminAndOsAsync(CancellationToken ct)
    {
        return Task.Run(() =>
        {
            var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            var isAdmin = principal.IsInRole(WindowsBuiltInRole.Administrator);

            var osCaption = Environment.OSVersion.VersionString;
            try
            {
                using var s = new ManagementObjectSearcher(@"\\.\root\cimv2", "SELECT Caption FROM Win32_OperatingSystem");
                foreach (ManagementObject obj in s.Get())
                {
                    using (obj)
                    {
                        var cap = obj["Caption"]?.ToString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(cap))
                        {
                            osCaption = cap;
                            break;
                        }
                    }
                }
            }
            catch { }

            return isAdmin
                ? new DiagnosticCheckResult("Admin", DiagnosticState.Ok, $"Админ • {osCaption}", $"[OK] Права Администратора активны ({osCaption})")
                : new DiagnosticCheckResult("Admin", DiagnosticState.Error, "Нет прав Администратора", "[!] Нет прав Администратора.");
        }, ct);
    }

    private static Task<(DiagnosticCheckResult Check, bool ShowEnableButton)> CheckHyperVAsync(CancellationToken ct)
    {
        return Task.Run(() =>
        {
            var vmmsRunning = false;
            var vmmsExists = false;
            try
            {
                using var sc = new ServiceController("vmms");
                vmmsExists = true;
                vmmsRunning = sc.Status == ServiceControllerStatus.Running;
            }
            catch
            {
                vmmsExists = false;
            }

            if (vmmsRunning)
            {
                return (new DiagnosticCheckResult("HyperV", DiagnosticState.Ok, "Активен (служба vmms работает)", "[OK] Hyper-V включён, служба vmms работает."), false);
            }

            if (vmmsExists)
            {
                return (new DiagnosticCheckResult("HyperV", DiagnosticState.Warning, "Установлен, но служба vmms не запущена", "[!] Hyper-V установлен, но служба vmms не запущена (возможно, нужна перезагрузка)."), false);
            }

            bool? virtEnabled = null;
            try
            {
                using var s = new ManagementObjectSearcher(@"\\.\root\cimv2", "SELECT VirtualizationFirmwareEnabled FROM Win32_Processor");
                foreach (ManagementObject obj in s.Get())
                {
                    using (obj)
                    {
                        if (obj["VirtualizationFirmwareEnabled"] is bool b)
                        {
                            virtEnabled = b;
                            break;
                        }
                    }
                }
            }
            catch { }

            var info = virtEnabled == false ? "Отключен Hyper-V и VT-x/SVM в BIOS" : "Hyper-V не установлен";
            return (new DiagnosticCheckResult("HyperV", DiagnosticState.Error, info, $"[!] {info}. Нажмите кнопку 'Включить Hyper-V' вверху."), true);
        }, ct);
    }

    public static bool IsStagedGpuMatchingHost(
        string gpuInfoPath,
        IReadOnlyList<(string Name, string Version)> activeHostGpus)
    {
        if (activeHostGpus.Count == 0 || !File.Exists(gpuInfoPath)) return true;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(gpuInfoPath));
            var root = doc.RootElement;
            if (!root.TryGetProperty("Gpus", out var gpusProp) || gpusProp.ValueKind != JsonValueKind.Array)
            {
                return true;
            }

            var stagedNames = gpusProp.EnumerateArray()
                .Select(e => e.GetString()?.Trim())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (stagedNames.Count == 0) return true;

            var anyGpuMatches = activeHostGpus.Any(g => stagedNames.Contains(g.Name));
            if (!anyGpuMatches) return false;

            if (root.TryGetProperty("DriverVersions", out var versProp) && versProp.ValueKind == JsonValueKind.Array)
            {
                var stagedVers = versProp.EnumerateArray()
                    .Select(e => e.GetString()?.Trim())
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (stagedVers.Count > 0 && activeHostGpus.All(g => !string.IsNullOrWhiteSpace(g.Version) && !stagedVers.Contains(g.Version)))
                {
                    return false;
                }
            }

            return true;
        }
        catch
        {
            return true;
        }
    }

    private async Task<(DiagnosticCheckResult Check, bool IsAmdGpu, IReadOnlyList<(string Name, string Version)> ActiveGpus)> CheckGpuAsync(CancellationToken ct)
    {
        var drivers = await Task.Run(() =>
        {
            var list = new List<(string Name, string Provider, string Version, string Inf)>();
            try
            {
                using var s = new ManagementObjectSearcher(
                    @"\\.\root\cimv2",
                    "SELECT DeviceName, DriverProviderName, DriverVersion, InfName, DeviceID FROM Win32_PnPSignedDriver WHERE DeviceClass = 'DISPLAY'");
                foreach (ManagementObject obj in s.Get())
                {
                    using (obj)
                    {
                        var name = obj["DeviceName"]?.ToString()?.Trim() ?? string.Empty;
                        var devId = obj["DeviceID"]?.ToString()?.Trim() ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        if (!devId.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase)) continue;
                        if (name.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase)
                            || name.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase)
                            || name.Contains("Virtual Display", StringComparison.OrdinalIgnoreCase)
                            || name.Contains("MttVDD", StringComparison.OrdinalIgnoreCase)
                            || name.Contains("Parsec", StringComparison.OrdinalIgnoreCase)
                            || name.Contains("LuminonCore", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        list.Add((
                            name,
                            obj["DriverProviderName"]?.ToString()?.Trim() ?? string.Empty,
                            obj["DriverVersion"]?.ToString()?.Trim() ?? string.Empty,
                            obj["InfName"]?.ToString()?.Trim() ?? string.Empty));
                    }
                }
            }
            catch
            {
                // Ignore WMI query failures
            }
            return list;
        }, ct).ConfigureAwait(false);

        var partGpus = await _wmi.GetPartitionableGpuNamesAsync(ct).ConfigureAwait(false);
        var activeGpus = drivers.Select(d => (d.Name, d.Version)).ToList();
        var primary = drivers.FirstOrDefault();
        var isAmd = drivers.Any(d =>
            d.Provider.Contains("AMD", StringComparison.OrdinalIgnoreCase)
            || d.Provider.Contains("Advanced Micro Devices", StringComparison.OrdinalIgnoreCase)
            || d.Name.Contains("AMD", StringComparison.OrdinalIgnoreCase)
            || d.Name.Contains("Radeon", StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(primary.Name) && partGpus.Count > 0)
        {
            return (new DiagnosticCheckResult("GPU", DiagnosticState.Ok, $"{primary.Name} • GPU-PV OK",
                $"[OK] GPU: {primary.Name} ({primary.Provider}, v{primary.Version}, INF: {primary.Inf}), GPU-PV: {string.Join(", ", partGpus)}"), isAmd, activeGpus);
        }

        if (!string.IsNullOrWhiteSpace(primary.Name))
        {
            return (new DiagnosticCheckResult("GPU", DiagnosticState.Warning, $"{primary.Name}, GPU-PV не обнаружен",
                $"[!] GPU обнаружен ({primary.Name}, {primary.Provider}), но Msvm_PartitionableGpu не вернул GPU."), isAmd, activeGpus);
        }

        return (new DiagnosticCheckResult("GPU", DiagnosticState.Error, "Драйвер видеокарты не найден",
            "[!] Физическая видеокарта с активным драйвером (AMD / NVIDIA / Intel) не найдена."), false, activeGpus);
    }

    private (DiagnosticCheckResult Check, bool Ready, string BadgeLabel) CheckTools(bool skipStreaming)
    {
        var required = new List<(string Name, string Path)>
        {
            ("sing-box", Path.Combine(_paths.ToolsDir, "sing-box", "sing-box.exe")),
            ("VDD", Path.Combine(_paths.StagingDir, "VDD", "VirtualDisplayDriver", "MttVDD.dll")),
            ("nefcon", Path.Combine(_paths.StagingDir, "nefcon", "x64", "nefconw.exe")),
            ("VolumeId", Path.Combine(_paths.StagingDir, "Volumeid64.exe"))
        };
        if (!skipStreaming)
        {
            required.Add(("sunshine", Path.Combine(_paths.StagingDir, "sunshine.msi")));
        }

        var missing = required.Where(r => !File.Exists(r.Path)).Select(r => r.Name).ToList();
        if (!skipStreaming && _paths.FindMoonlightExecutable() is null)
        {
            missing.Add("Moonlight");
        }

        if (missing.Count == 0)
        {
            if (skipStreaming)
            {
                return (new DiagnosticCheckResult("Tools", DiagnosticState.Ok, "4/4 базовых (без Sunshine/Moonlight)",
                    "[OK] Базовые компоненты присутствуют (Sunshine/Moonlight отключены)."), true, "Готово (4/4)");
            }

            return (new DiagnosticCheckResult("Tools", DiagnosticState.Ok, "Все 6/6 компонентов готовы",
                "[OK] Все 6 внешних компонентов присутствуют локально (офлайн-режим готов)."), true, "Готово (6/6)");
        }

        var missingStr = string.Join(", ", missing);
        return (new DiagnosticCheckResult("Tools", DiagnosticState.Warning, $"Не хватает: {missingStr}",
            $"[!] Отсутствуют утилиты: {missingStr}. Отмечен Шаг 0 для загрузки."), false, "Нужна загрузка");
    }

    private DiagnosticCheckResult CheckIso()
    {
        if (Directory.Exists(_paths.IsoDir))
        {
            var iso = Directory.EnumerateFiles(_paths.IsoDir, "*.iso", SearchOption.TopDirectoryOnly)
                .Select(f => new FileInfo(f))
                .FirstOrDefault();
            if (iso is not null)
            {
                var gb = iso.Length / (1024.0 * 1024.0 * 1024.0);
                return new DiagnosticCheckResult("ISO", DiagnosticState.Ok, $"{iso.Name} ({gb:N2} ГБ)",
                    $"[OK] Найден ISO-образ: {iso.Name} ({gb:N2} ГБ)");
            }
        }

        return new DiagnosticCheckResult("ISO", DiagnosticState.Error, @"Положите Windows 11 .iso в папку iso\",
            @"[!] В папке iso\ не найден установочный .iso файл Windows 11.");
    }

    private DiagnosticCheckResult CheckDesktopSoftware()
    {
        var ignored = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".gitkeep", "README.md", "Thumbs.db", "desktop.ini" };
        if (Directory.Exists(_paths.SoftwareDesktopDir))
        {
            var dirs = Directory.GetDirectories(_paths.SoftwareDesktopDir)
                .Where(d => !ignored.Contains(Path.GetFileName(d)))
                .ToList();
            var files = Directory.GetFiles(_paths.SoftwareDesktopDir)
                .Where(f => !ignored.Contains(Path.GetFileName(f)))
                .ToList();

            var total = dirs.Count + files.Count;
            if (total > 0)
            {
                return new DiagnosticCheckResult("Soft", DiagnosticState.Ok, $"{total} эл. (папок: {dirs.Count}, файлов: {files.Count})",
                    $@"[OK] В software\desktop\ найдено {total} эл. (папок: {dirs.Count}, файлов: {files.Count})");
            }
        }

        return new DiagnosticCheckResult("Soft", DiagnosticState.Info, "Папка пуста (опционально)",
            @"[*] Папка software\desktop\ пуста.");
    }

    private static DiagnosticCheckResult CheckDiskSpace(string vhdDir)
    {
        var match = Regex.Match(vhdDir ?? "", @"^([A-Za-z]):");
        var driveLetter = match.Success ? match.Groups[1].Value.ToUpperInvariant() : "C";

        try
        {
            var di = new DriveInfo(driveLetter);
            if (!di.IsReady)
            {
                return new DiagnosticCheckResult("Disk", DiagnosticState.Warning, $"Диск {driveLetter}: не готов",
                    $"[!] Диск {driveLetter}: не готов.");
            }

            var freeGb = Math.Round(di.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0), 1);
            if (freeGb >= 40)
            {
                return new DiagnosticCheckResult("Disk", DiagnosticState.Ok, $"Диск {driveLetter}: свободно {freeGb} ГБ",
                    $"[OK] На диске {driveLetter}: доступно {freeGb} ГБ.");
            }

            if (freeGb >= 20)
            {
                return new DiagnosticCheckResult("Disk", DiagnosticState.Warning, $"Диск {driveLetter}: {freeGb} ГБ (впритык)",
                    $"[!] На диске {driveLetter}: всего {freeGb} ГБ. Рекомендуется от 40 ГБ.");
            }

            return new DiagnosticCheckResult("Disk", DiagnosticState.Error, $"Мало места на {driveLetter}: ({freeGb} ГБ)",
                $"[!] Критически мало места на диске {driveLetter}: ({freeGb} ГБ).");
        }
        catch
        {
            return new DiagnosticCheckResult("Disk", DiagnosticState.Warning, $"Диск {driveLetter}: не найден",
                $"[!] Диск {driveLetter}: не найден.");
        }
    }

    private async Task<(DiagnosticCheckResult Check, bool SwExists, bool BaseExists, bool VmExists)> CheckNetworkAndVmAsync(
        string vhdDir,
        string targetVmName,
        CancellationToken ct)
    {
        var swTask = _wmi.CheckSwitchExistsAsync("VM-Gaming-Switch", ct);
        var vmNamesTask = _wmi.GetAllVmNamesAsync(ct);

        var swExists = await swTask.ConfigureAwait(false);
        var baseExists = File.Exists(Path.Combine(vhdDir, "Gaming-Base.vhdx"));

        var vmExists = false;
        try
        {
            var allNames = await vmNamesTask.ConfigureAwait(false);
            vmExists = !string.IsNullOrWhiteSpace(targetVmName)
                       && allNames.Any(n => string.Equals(n, targetVmName.Trim(), StringComparison.OrdinalIgnoreCase));
        }
        catch { }

        var netText = swExists ? "Сеть OK" : "Сеть не созд.";
        var baseText = baseExists ? "База OK" : "Базы нет";
        var vmText = vmExists ? $"{targetVmName} OK" : "VM нет";
        var state = (swExists && baseExists && vmExists) ? DiagnosticState.Ok : DiagnosticState.Info;

        return (new DiagnosticCheckResult("NetVM", state, $"{netText} • {baseText} • {vmText}",
            $"[*] Инфраструктура: {netText}, {baseText}, {vmText}"), swExists, baseExists, vmExists);
    }
}
