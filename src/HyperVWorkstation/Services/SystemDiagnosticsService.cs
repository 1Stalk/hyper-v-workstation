using System.IO;
using System.Management;
using System.Security.Principal;
using System.ServiceProcess;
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
        var toolsTask = Task.Run(() => CheckTools(skipStreaming), cancellationToken);
        var isoTask = Task.Run(CheckIso, cancellationToken);
        var softTask = Task.Run(CheckDesktopSoftware, cancellationToken);
        var diskTask = Task.Run(() => CheckDiskSpace(vhdDir), cancellationToken);
        var netVmTask = CheckNetworkAndVmAsync(vhdDir, targetVmName, cancellationToken);

        await Task.WhenAll(adminTask, hyperVTask, gpuTask, toolsTask, isoTask, softTask, diskTask, netVmTask)
            .ConfigureAwait(false);

        var admin = await adminTask;
        var (hvCheck, showEnableHv) = await hyperVTask;
        var gpu = await gpuTask;
        var (toolsCheck, toolsReady, toolsBadge) = await toolsTask;
        var iso = await isoTask;
        var soft = await softTask;
        var disk = await diskTask;
        var (netCheck, swExists, baseExists, vmExists) = await netVmTask;

        var checks = new[] { admin, hvCheck, gpu, toolsCheck, iso, soft, disk, netCheck };
        var errors = checks.Count(c => c.State == DiagnosticState.Error);
        var warnings = checks.Count(c => c.State == DiagnosticState.Warning);

        var driversReady = Directory.Exists(Path.Combine(_paths.StagingDir, "drivers", "HostDriverStore"))
                           && File.Exists(Path.Combine(_paths.StagingDir, "guest_setup", "install_guest_tools.ps1"));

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
            ToolsBadgeLabel: toolsBadge);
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

    private async Task<DiagnosticCheckResult> CheckGpuAsync(CancellationToken ct)
    {
        var nvCount = await Task.Run(() =>
        {
            try
            {
                var dir = @"C:\Windows\System32\DriverStore\FileRepository";
                return Directory.Exists(dir) ? Directory.GetDirectories(dir, "nv_disp*").Length : 0;
            }
            catch
            {
                return 0;
            }
        }, ct).ConfigureAwait(false);

        var partGpus = await _wmi.GetPartitionableGpuNamesAsync(ct).ConfigureAwait(false);

        if (nvCount > 0 && partGpus.Count > 0)
        {
            return new DiagnosticCheckResult("GPU", DiagnosticState.Ok, "Драйвер найден • GPU-PV поддерживается",
                $"[OK] NVIDIA DriverStore: {nvCount} пакет(ов), GPU-PV: {string.Join(", ", partGpus)}");
        }

        if (nvCount > 0)
        {
            return new DiagnosticCheckResult("GPU", DiagnosticState.Warning, "Драйвер есть, GPU-PV не обнаружен",
                $"[!] NVIDIA DriverStore найден ({nvCount}), но Msvm_PartitionableGpu не вернул GPU.");
        }

        return new DiagnosticCheckResult("GPU", DiagnosticState.Error, "Драйвер NVIDIA не найден в DriverStore",
            @"[!] Драйверы NVIDIA не найдены в C:\Windows\System32\DriverStore\FileRepository\nv_disp*");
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
