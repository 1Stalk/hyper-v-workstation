using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HyperVWorkstation.Models;
using HyperVWorkstation.Services;

namespace HyperVWorkstation.ViewModels;

public sealed partial class VmConsoleViewModel : ObservableObject
{
    private const int MaxLogChars = 80_000;

    private readonly AppServices _services;
    private readonly StringBuilder _logBuilder = new();
    private readonly object _logSync = new();
    private CancellationTokenSource? _proxyTestCts;
    private string? _lastSelectedVmNameForProxy;
    private int _activeTaskCount;

    public ObservableCollection<VmItemViewModel> Vms { get; } = new();
    public ObservableCollection<ProxyProfile> ProxyProfiles { get; } = new();

    public event Action<string, string, bool>? ToastRequested;

    // UI dialog hooks wired by VmConsoleView
    public Func<string, string?, bool>? ConfirmAction { get; set; }
    public Func<VmItemViewModel, string?, Task>? OpenSettingsDialogAsync { get; set; }
    public Func<VmItemViewModel, Task<string?>>? PromptRenameDialogAsync { get; set; }
    public Func<string, string, bool, Task<(string Name, string Ip, bool SkipSunshine)?>>? PromptCloneDialogAsync { get; set; }
    public Func<string, string, Task<string?>>? PromptPairPinDialogAsync { get; set; }
    public Func<Task<ProxyProfile?>>? OpenAddProxyDialogAsync { get; set; }
    public Func<Task>? OpenProxyListDialogAsync { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedVm))]
    private VmItemViewModel? _selectedVm;

    [ObservableProperty]
    private HostHardwareInfo _hostInfo = HostHardwareInfo.Default;

    [ObservableProperty]
    private bool _isInitialLoading = true;

    [ObservableProperty]
    private bool _isAnyBackgroundTaskRunning;

    [ObservableProperty]
    private string _activityStatusText = "Готово";

    [ObservableProperty]
    private bool _isProxyTesting;

    [ObservableProperty]
    private int _selectedProxyModeIndex;

    [ObservableProperty]
    private ProxyProfile? _selectedProxyProfile;

    [ObservableProperty]
    private int _selectedResolutionIndex;

    [ObservableProperty]
    private int _selectedFpsIndex;

    [ObservableProperty]
    private int _selectedStreamModeIndex;

    [ObservableProperty]
    private string _logText = string.Empty;

    public bool HasSelectedVm => SelectedVm is not null;

    public VmConsoleViewModel(AppServices services)
    {
        _services = services;
        _services.VmMonitor.SnapshotsUpdated += OnSnapshotsUpdated;
        _services.VmMonitor.PollError += OnPollError;
    }

    public async Task InitializeAsync()
    {
        AppendLog("Запуск консоли Hyper-V Workstation (.NET 8 Fluent UI)...");
        AppendLog("Режим мониторинга: асинхронный WMI-поллинг в фоне (без блокировки UI).");

        ReloadProxyProfilesFromConfig();

        // Start background monitor immediately (first poll fires right away)
        _services.VmMonitor.Start(TimeSpan.FromSeconds(3));

        // Load real host hardware info in background
        _ = LoadHostHardwareAsync();

        // Ensure sing-box proxy engine is running if any VM has active proxy assignment
        _ = EnsureProxyEngineOnStartupAsync();

        await Task.CompletedTask;
    }

    private async Task LoadHostHardwareAsync()
    {
        try
        {
            var info = await _services.Wmi.GetHostHardwareInfoAsync().ConfigureAwait(false);
            RunOnUi(() =>
            {
                HostInfo = info;
                AppendLog($"Хост: {info.CpuName} ({info.LogicalCores} потоков, {info.TotalRamGb:0} ГБ RAM) • {info.GpuName}");
            });
        }
        catch
        {
            // Keep default hardware info
        }
    }

    private async Task EnsureProxyEngineOnStartupAsync()
    {
        try
        {
            var cfg = await Task.Run(() => _services.ProxyConfig.LoadConfig()).ConfigureAwait(false);
            if (!_services.ProxyConfig.HasAnyEnabledProxy(cfg))
            {
                AppendLog("SOCKS5 маршрутизация: нет активных прокси-привязок (прямой режим).");
                return;
            }

            var singBoxRunning = Process.GetProcessesByName("sing-box").Length > 0;
            if (singBoxRunning)
            {
                AppendLog("Модуль внешней SOCKS5 маршрутизации уже активен (sing-box запущен).");
                return;
            }

            using var _ = BeginGlobalTask("Запуск Sing-box прокси-маршрутизатора...");
            AppendLog("Запуск фонового маршрутизатора Sing-box...");
            var res = await _services.PowerShell.RunHostProxyCommandAsync("Start-ProxyEngine").ConfigureAwait(false);
            if (res.Success)
            {
                AppendLog("Модуль внешней SOCKS5 маршрутизации активен (Kill-Switch • DNS Leak-Free).");
            }
            else
            {
                AppendLog($"[!] Замечание запуска прокси: {FirstNonEmpty(res.StandardError, res.StandardOutput)}");
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[!] Замечание запуска прокси: {ex.Message}");
        }
    }

    partial void OnSelectedVmChanged(VmItemViewModel? value)
    {
        if (value is null)
        {
            _lastSelectedVmNameForProxy = null;
            return;
        }

        if (!string.Equals(_lastSelectedVmNameForProxy, value.Name, StringComparison.OrdinalIgnoreCase))
        {
            _lastSelectedVmNameForProxy = value.Name;
            SyncProxyControlsFromVm(value);
        }
    }

    public void SyncProxyControlsFromVm(VmItemViewModel? vm)
    {
        if (vm is null) return;

        SelectedProxyModeIndex = vm.ProxyEnabled ? 1 : 0;
        if (!string.IsNullOrWhiteSpace(vm.ProxyProfileId))
        {
            var match = ProxyProfiles.FirstOrDefault(p =>
                string.Equals(p.Id, vm.ProxyProfileId, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                SelectedProxyProfile = match;
            }
        }
        else if (SelectedProxyProfile is null && ProxyProfiles.Count > 0)
        {
            SelectedProxyProfile = ProxyProfiles[0];
        }
    }

    public void ReloadProxyProfilesFromConfig(string? selectProfileId = null)
    {
        var cfg = _services.ProxyConfig.LoadConfig();
        var currentSelectedId = selectProfileId ?? SelectedProxyProfile?.Id;

        RunOnUi(() =>
        {
            ProxyProfiles.Clear();
            foreach (var p in cfg.Profiles)
            {
                ProxyProfiles.Add(p);
            }

            if (!string.IsNullOrWhiteSpace(currentSelectedId))
            {
                SelectedProxyProfile = ProxyProfiles.FirstOrDefault(p =>
                    string.Equals(p.Id, currentSelectedId, StringComparison.OrdinalIgnoreCase));
            }

            if (SelectedProxyProfile is null && ProxyProfiles.Count > 0)
            {
                SelectedProxyProfile = ProxyProfiles[0];
            }

            // Also refresh proxy badges on all VM items in memory without blocking
            foreach (var vm in Vms)
            {
                var pState = _services.ProxyConfig.GetVmProxyState(vm.Name, cfg);
                vm.ProxyEnabled = pState.Enabled;
                vm.ProxyProfileId = pState.ProfileId;
                vm.ProxyProfileName = pState.ProfileName;
                vm.ProxyServer = pState.Server;
            }
        });
    }

    private void OnSnapshotsUpdated(IReadOnlyList<VmSnapshot> snapshots)
    {
        var cfg = _services.ProxyConfig.LoadConfig();

        RunOnUi(() =>
        {
            IsInitialLoading = false;
            ApplySnapshotsDiff(Vms, snapshots, name => _services.ProxyConfig.GetVmProxyState(name, cfg));

            if (SelectedVm is null && Vms.Count > 0)
            {
                SelectedVm = Vms[0];
            }
            else if (SelectedVm is not null && !Vms.Contains(SelectedVm))
            {
                SelectedVm = Vms.FirstOrDefault();
            }
        });
    }

    /// <summary>
    /// Diff-updates the ObservableCollection in place without destroying visual containers or losing selection.
    /// </summary>
    public static void ApplySnapshotsDiff(
        ObservableCollection<VmItemViewModel> target,
        IReadOnlyList<VmSnapshot> snapshots,
        Func<string, VmProxyState> proxyStateLookup)
    {
        var byGuid = target.ToDictionary(v => v.Guid, StringComparer.OrdinalIgnoreCase);
        var byName = target.ToDictionary(v => v.Name, StringComparer.OrdinalIgnoreCase);
        var incomingIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var snap in snapshots)
        {
            var proxyState = proxyStateLookup(snap.Name);
            VmItemViewModel? existing = null;
            if (!string.IsNullOrWhiteSpace(snap.Guid) && byGuid.TryGetValue(snap.Guid, out var gMatch))
            {
                existing = gMatch;
            }
            else if (byName.TryGetValue(snap.Name, out var nMatch))
            {
                existing = nMatch;
            }

            if (existing is not null)
            {
                existing.ApplySnapshot(snap, proxyState);
                incomingIds.Add(existing.Guid);
            }
            else
            {
                var created = VmItemViewModel.FromSnapshot(snap, proxyState);
                target.Add(created);
                incomingIds.Add(created.Guid);
            }
        }

        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!incomingIds.Contains(target[i].Guid))
            {
                target.RemoveAt(i);
            }
        }
    }

    private void OnPollError(Exception ex)
    {
        RunOnUi(() =>
        {
            IsInitialLoading = false;
            AppendLog($"[!] Ошибка фонового опроса Hyper-V: {ex.Message}");
        });
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        using var taskScope = BeginGlobalTask("Обновление списка VM...");
        _services.ProxyConfig.InvalidateCache();
        _services.Wmi.InvalidateGpuCapacityCache();
        ReloadProxyProfilesFromConfig();
        await _services.VmMonitor.RefreshNowAsync();
        _ = LoadHostHardwareAsync();
        AppendLog("Список виртуальных машин обновлен.");
    }

    [RelayCommand]
    private async Task StartVmAsync(VmItemViewModel? target)
    {
        var vm = target ?? SelectedVm;
        if (vm is null || vm.IsBusy) return;

        vm.IsBusy = true;
        vm.BusyText = "Запуск...";
        using var taskScope = BeginGlobalTask($"Запуск {vm.Name}...");
        AppendLog($"Запуск виртуальной машины '{vm.Name}'...");

        try
        {
            var preflight = await _services.Wmi.PrepareOrValidateVmForStartAsync(vm.Name);
            if (!string.IsNullOrWhiteSpace(preflight.BlockingReason))
            {
                throw new InvalidOperationException(preflight.BlockingReason);
            }

            if (preflight.NeedsGpuRepair)
            {
                vm.BusyText = "Восстановление GPU-PV...";
                AppendLog($"[Авто-восстановление] Для '{vm.Name}' обнаружен устаревший GPU-PV адаптер (смена видеокарты). Перепривязка к текущему GPU...");
                var eName = PowerShellRunnerService.EscapeSingleQuoted(vm.Name);
                var repRes = await _services.PowerShell.RunHostProxyCommandAsync(
                    $"Repair-VMGpuPartitionAdapter -VMName '{eName}' -SyncDrivers",
                    AppendLog);
                if (!repRes.Success)
                {
                    throw new InvalidOperationException(FirstNonEmpty(repRes.StandardError, repRes.StandardOutput, "Не удалось восстановить GPU-PV адаптер."));
                }
                vm.BusyText = "Запуск...";
                _services.Wmi.InvalidateGpuCapacityCache();
                _ = LoadHostHardwareAsync();
            }

            await _services.Wmi.StartVmAsync(vm.Name);
            AppendLog($"Виртуальная машина '{vm.Name}' успешно запущена!");
            Notify("VM запущена", $"{vm.Name} успешно запущена.", false);
            await _services.VmMonitor.RefreshNowAsync();
        }
        catch (Exception ex)
        {
            AppendLog($"[!] ОШИБКА запуска '{vm.Name}': {ex.Message}");
            Notify("Ошибка запуска", ex.Message, true);
        }
        finally
        {
            vm.IsBusy = false;
            vm.BusyText = string.Empty;
        }
    }

    [RelayCommand]
    private async Task StopVmAsync(VmItemViewModel? target)
    {
        var vm = target ?? SelectedVm;
        if (vm is null || vm.IsBusy) return;

        if (ConfirmAction is not null && !ConfirmAction($"Выключить виртуальную машину '{vm.Name}'?", "Подтверждение"))
        {
            return;
        }

        vm.IsBusy = true;
        vm.BusyText = "Остановка...";
        using var _ = BeginGlobalTask($"Остановка {vm.Name}...");
        AppendLog($"Остановка виртуальной машины '{vm.Name}'...");

        try
        {
            await _services.Wmi.TurnOffVmAsync(vm.Name);
            AppendLog($"Виртуальная машина '{vm.Name}' остановлена.");
            Notify("VM остановлена", $"{vm.Name} выключена.", false);
            await _services.VmMonitor.RefreshNowAsync();
        }
        catch (Exception ex)
        {
            AppendLog($"[!] ОШИБКА остановки '{vm.Name}': {ex.Message}");
            Notify("Ошибка остановки", ex.Message, true);
        }
        finally
        {
            vm.IsBusy = false;
            vm.BusyText = string.Empty;
        }
    }

    [RelayCommand]
    private async Task OpenStreamAsync(VmItemViewModel? target)
    {
        var vm = target ?? SelectedVm;
        if (vm is null)
        {
            Notify("Внимание", "Выберите виртуальную машину из списка слева.", true);
            return;
        }

        var exe = _services.Moonlight.FindExecutable();
        if (exe is null)
        {
            var installer = _services.Moonlight.FindInstaller();
            if (installer is not null)
            {
                if (ConfirmAction?.Invoke($"Клиент Moonlight не найден.\n\nОбнаружен установщик:\n{installer}\n\nЗапустить установку Moonlight сейчас?", "Moonlight не найден") == true)
                {
                    Process.Start(new ProcessStartInfo { FileName = installer, UseShellExecute = true });
                }
                return;
            }

            Notify("Moonlight не найден", @"Установите Moonlight или поместите его в tools\moonlight\", true);
            return;
        }

        if (!vm.IsRunning)
        {
            if (ConfirmAction?.Invoke($"Виртуальная машина '{vm.Name}' не запущена. Запустить сейчас?", "Запуск VM") != true)
            {
                return;
            }

            await StartVmAsync(vm);
            if (!vm.IsRunning) return;
        }

        var guestIp = vm.IpAddress;
        var resLabel = SelectedResolutionIndex switch
        {
            0 => "1024x768",
            1 => "1280x720",
            _ => "1920x1080"
        };

        AppendLog($"Запуск окна Moonlight: {guestIp} ({resLabel}, {(SelectedFpsIndex == 0 ? "60" : "120")} FPS)...");
        try
        {
            _services.Moonlight.LaunchStream(guestIp, SelectedResolutionIndex, SelectedFpsIndex, SelectedStreamModeIndex);
            AppendLog("Сеанс Moonlight инициирован.");
        }
        catch (Exception ex)
        {
            AppendLog($"[!] Ошибка запуска Moonlight: {ex.Message}");
            Notify("Ошибка Moonlight", ex.Message, true);
        }
    }

    [RelayCommand]
    private async Task PairMoonlightAsync(VmItemViewModel? target)
    {
        var vm = target ?? SelectedVm;
        if (vm is null)
        {
            Notify("Связывание Moonlight", "Выберите виртуальную машину.", true);
            return;
        }

        if (PromptPairPinDialogAsync is null) return;
        var pin = await PromptPairPinDialogAsync(vm.Name, vm.IpAddress);
        if (string.IsNullOrWhiteSpace(pin)) return;

        vm.IsBusy = true;
        vm.BusyText = "Сопряжение...";
        using var _ = BeginGlobalTask($"Сопряжение Moonlight с {vm.Name}...");
        AppendLog($"Связывание Moonlight с хостом {vm.IpAddress} (PIN: {pin})...");

        try
        {
            await _services.Moonlight.PairAsync(vm.IpAddress, pin, AppendLog);
            AppendLog("Команда сопряжения Moonlight завершена.");
            Notify("Moonlight", $"Запрос сопряжения отправлен на {vm.Name} ({vm.IpAddress}).", false);
        }
        catch (Exception ex)
        {
            AppendLog($"[!] Ошибка сопряжения Moonlight: {ex.Message}");
            Notify("Ошибка сопряжения", ex.Message, true);
        }
        finally
        {
            vm.IsBusy = false;
            vm.BusyText = string.Empty;
        }
    }

    [RelayCommand]
    private async Task RandomizeHwidAsync(VmItemViewModel? target)
    {
        var vm = target ?? SelectedVm;
        if (vm is null || vm.IsBusy) return;

        if (vm.IsRunning)
        {
            var msg = $"ВМ '{vm.Name}' в данный момент работает.\n\nДля безопасной модификации SMBIOS, SCSI Disk Identifier и MAC-адреса ВМ должна быть выключена.\n\nВыключить ВМ и выполнить спуфинг HWID?";
            if (ConfirmAction?.Invoke(msg, "Требуется остановка ВМ") != true)
            {
                return;
            }
        }

        vm.IsBusy = true;
        vm.BusyText = "Спуфинг HWID...";
        using var _ = BeginGlobalTask($"Спуфинг HWID для {vm.Name}...");

        try
        {
            if (vm.IsRunning)
            {
                AppendLog($"Остановка ВМ '{vm.Name}' перед спуфингом HWID...");
                await _services.Wmi.TurnOffVmAsync(vm.Name);
            }

            AppendLog($"Запуск аппаратной рандомизации HWID для '{vm.Name}'...");
            var escapedName = PowerShellRunnerService.EscapeSingleQuoted(vm.Name);
            var res = await _services.PowerShell.RunScriptFileAsync(
                _services.Paths.RandomizeHwidScript,
                $"-VMName '{escapedName}'",
                AppendLog);

            if (res.Success)
            {
                AppendLog($"Спуфинг HWID для '{vm.Name}' успешно завершен!");
                Notify("HWID обновлён", $"Идентификаторы оборудования для {vm.Name} рандомизированы.", false);
            }
            else
            {
                AppendLog($"[!] Спуфинг HWID завершился с кодом {res.ExitCode}.");
                Notify("Ошибка спуфинга HWID", FirstNonEmpty(res.StandardError, $"Код возврата {res.ExitCode}"), true);
            }

            await _services.VmMonitor.RefreshNowAsync();
        }
        catch (Exception ex)
        {
            AppendLog($"[!] Ошибка при спуфинге HWID: {ex.Message}");
            Notify("Ошибка HWID", ex.Message, true);
        }
        finally
        {
            vm.IsBusy = false;
            vm.BusyText = string.Empty;
        }
    }

    [RelayCommand]
    private async Task OpenSettingsAsync(string? focusParam)
    {
        if (SelectedVm is null)
        {
            Notify("Настройки ВМ", "Выберите виртуальную машину.", true);
            return;
        }

        if (OpenSettingsDialogAsync is not null)
        {
            await OpenSettingsDialogAsync(SelectedVm, focusParam);
        }
    }

    [RelayCommand]
    private async Task RenameVmAsync(VmItemViewModel? target)
    {
        var vm = target ?? SelectedVm;
        if (vm is null || vm.IsBusy || PromptRenameDialogAsync is null) return;

        var newName = await PromptRenameDialogAsync(vm);
        if (string.IsNullOrWhiteSpace(newName) || string.Equals(newName, vm.Name, StringComparison.Ordinal))
        {
            return;
        }

        var oldName = vm.Name;
        vm.IsBusy = true;
        vm.BusyText = "Переименование...";
        using var _ = BeginGlobalTask($"Переименование {oldName} -> {newName}...");
        AppendLog($"Переименование виртуальной машины '{oldName}' в '{newName}'...");

        try
        {
            var eOld = PowerShellRunnerService.EscapeSingleQuoted(oldName);
            var eNew = PowerShellRunnerService.EscapeSingleQuoted(newName);
            var res = await _services.PowerShell.RunHostProxyCommandAsync(
                $"Rename-GamingVM -OldVMName '{eOld}' -NewVMName '{eNew}'",
                AppendLog);

            if (!res.Success)
            {
                throw new InvalidOperationException(FirstNonEmpty(res.StandardError, res.StandardOutput, "Ошибка переименования."));
            }

            _services.ProxyConfig.InvalidateCache();
            AppendLog($"Виртуальная машина '{oldName}' успешно переименована в '{newName}'!");
            Notify("Переименовано", $"{oldName} → {newName}", false);
            await _services.VmMonitor.RefreshNowAsync();
            ReloadProxyProfilesFromConfig();
            SelectVmByName(newName);
        }
        catch (Exception ex)
        {
            AppendLog($"[!] Ошибка переименования ВМ: {ex.Message}");
            Notify("Ошибка переименования", ex.Message, true);
        }
        finally
        {
            vm.IsBusy = false;
            vm.BusyText = string.Empty;
        }
    }

    [RelayCommand]
    private async Task DeleteVmAsync(VmItemViewModel? target)
    {
        var vm = target ?? SelectedVm;
        if (vm is null || vm.IsBusy) return;

        var msg = vm.IsRunning
            ? $"Виртуальная машина '{vm.Name}' сейчас запущена.\n\nУдаление остановит и полностью удалит ВМ '{vm.Name}', её виртуальный диск (.vhdx) и привязки прокси. Базовый диск Gaming-Base.vhdx затронут не будет.\n\nУдалить '{vm.Name}'?"
            : $"Полностью удалить виртуальную машину '{vm.Name}'?\n\nБудут удалены конфигурация ВМ в Hyper-V, её виртуальный диск (.vhdx) и запись в proxy-profiles.json. Базовый диск Gaming-Base.vhdx затронут не будет.";

        if (ConfirmAction is not null && !ConfirmAction(msg, "Удаление виртуальной машины"))
        {
            return;
        }

        var vmName = vm.Name;
        vm.IsBusy = true;
        vm.BusyText = "Удаление...";
        using var _ = BeginGlobalTask($"Удаление {vmName}...");
        AppendLog($"Удаление виртуальной машины '{vmName}'...");

        try
        {
            var eName = PowerShellRunnerService.EscapeSingleQuoted(vmName);
            var res = await _services.PowerShell.RunHostProxyCommandAsync(
                $"Remove-GamingVM -VMName '{eName}' -DeleteDiskFiles -ForceStop",
                AppendLog);

            if (!res.Success)
            {
                throw new InvalidOperationException(FirstNonEmpty(res.StandardError, res.StandardOutput, "Ошибка удаления ВМ."));
            }

            _services.ProxyConfig.InvalidateCache();
            AppendLog($"Виртуальная машина '{vmName}' успешно удалена.");
            Notify("VM удалена", $"Виртуальная машина '{vmName}' удалена.", false);
            await _services.VmMonitor.RefreshNowAsync();
            ReloadProxyProfilesFromConfig();
            if (SelectedVm is not null)
            {
                SyncProxyControlsFromVm(SelectedVm);
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[!] Ошибка удаления ВМ '{vmName}': {ex.Message}");
            Notify("Ошибка удаления", ex.Message, true);
        }
        finally
        {
            vm.IsBusy = false;
            vm.BusyText = string.Empty;
        }
    }

    [RelayCommand]
    private async Task CloneVmAsync()
    {
        if (PromptCloneDialogAsync is null) return;

        // Compute next free Gaming-VM<N> and IP instantaneously from already-cached state
        var existingNums = new HashSet<int>();
        foreach (var vm in Vms)
        {
            var m = Regex.Match(vm.Name, @"^Gaming-VM(\d+)$", RegexOptions.IgnoreCase);
            if (m.Success && int.TryParse(m.Groups[1].Value, out var n))
            {
                existingNums.Add(n);
            }
        }

        var nextNum = 1;
        while (existingNums.Contains(nextNum)) nextNum++;
        var defaultName = $"Gaming-VM{nextNum}";
        var cfg = _services.ProxyConfig.LoadConfig();
        var usedIps = Vms.Select(v => v.IpAddress).Concat(cfg.Assignments.Values.Select(a => a.Ip));
        var defaultIp = ProxyQuickParser.SuggestNextFreeNatIp(usedIps, 10 + nextNum);
        const bool defaultSkipSunshine = true;

        var dialogRes = await PromptCloneDialogAsync(defaultName, defaultIp, defaultSkipSunshine);
        if (dialogRes is null) return;

        var (newName, newIp, skipSunshine) = dialogRes.Value;
        var targetVhd = $@"C:\Hyper-V\VMs\{newName}.vhdx";

        using var _ = BeginGlobalTask($"Клонирование {newName}...");
        AppendLog($"Запуск асинхронного клонирования VM '{newName}' (IP: {newIp}, Диск: {targetVhd})...");

        try
        {
            var eName = PowerShellRunnerService.EscapeSingleQuoted(newName);
            var eVhd = PowerShellRunnerService.EscapeSingleQuoted(targetVhd);
            var eIp = PowerShellRunnerService.EscapeSingleQuoted(newIp);
            var skipArg = skipSunshine ? "-SkipSunshine" : "-SkipSunshine:$false";

            var res = await _services.PowerShell.RunScriptFileAsync(
                _services.Paths.CloneVmScript,
                $"-NewVMName '{eName}' -NewVHDPath '{eVhd}' -NewGuestIP '{eIp}' {skipArg}",
                AppendLog);

            if (res.Success)
            {
                _services.ProxyConfig.EnsureVmAssignmentIp(newName, newIp);
                AppendLog($"Клонирование успешно завершено! Создана VM '{newName}'.");
                Notify("Клонирование завершено", $"Создана новая ВМ {newName} ({newIp}).", false);
                await _services.VmMonitor.RefreshNowAsync();
                SelectVmByName(newName);
            }
            else
            {
                AppendLog($"[!] Ошибка клонирования VM (код {res.ExitCode}).");
                Notify("Ошибка клонирования", FirstNonEmpty(res.StandardError, $"Скрипт завершился с кодом {res.ExitCode}"), true);
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[!] Ошибка при вызове клонирования VM: {ex.Message}");
            Notify("Ошибка клонирования", ex.Message, true);
        }
    }

    [RelayCommand]
    private async Task ApplyProxyAsync()
    {
        var vm = SelectedVm;
        if (vm is null)
        {
            Notify("SOCKS5 Прокси", "Выберите виртуальную машину.", true);
            return;
        }

        if (vm.IsBusy) return;

        var isProxy = SelectedProxyModeIndex == 1;
        var selectedProfile = SelectedProxyProfile;
        var profileId = selectedProfile?.Id;
        if (isProxy && string.IsNullOrWhiteSpace(profileId))
        {
            Notify("SOCKS5 Прокси", "Выберите или добавьте профиль прокси.", true);
            return;
        }

        vm.IsBusy = true;
        vm.BusyText = isProxy ? "Применение прокси..." : "Отключение прокси...";
        using var _ = BeginGlobalTask($"Настройка маршрутизации {vm.Name}...");
        AppendLog(isProxy
            ? $"Применение SOCKS5 '{selectedProfile!.Name}' ({selectedProfile.Server}:{selectedProfile.Port}) для {vm.Name} ({vm.IpAddress})..."
            : $"Отключение прокси для {vm.Name} (перевод на прямой Интернет хоста)...");

        try
        {
            var eVm = PowerShellRunnerService.EscapeSingleQuoted(vm.Name);
            var enabledLit = isProxy ? "$true" : "$false";
            var profArg = !string.IsNullOrWhiteSpace(profileId)
                ? $" -ProfileId '{PowerShellRunnerService.EscapeSingleQuoted(profileId)}'"
                : string.Empty;
            var ipArg = !string.IsNullOrWhiteSpace(vm.IpAddress) && vm.IpAddress != "-"
                ? $" -VMIP '{PowerShellRunnerService.EscapeSingleQuoted(vm.IpAddress)}'"
                : string.Empty;

            var res = await _services.PowerShell.RunHostProxyCommandAsync(
                $"Set-VMProxyRouting -VMName '{eVm}' -Enabled {enabledLit}{profArg}{ipArg}",
                AppendLog);

            if (!res.Success)
            {
                throw new InvalidOperationException(FirstNonEmpty(res.StandardError, res.StandardOutput, "Ошибка применения маршрутизации."));
            }

            _services.ProxyConfig.InvalidateCache();
            if (isProxy)
            {
                AppendLog($"SOCKS5 Прокси '{selectedProfile!.Name}' ({selectedProfile.Server}:{selectedProfile.Port}) активирован для {vm.Name}! Kill-Switch включен.");
                Notify("Прокси активирован", $"{vm.Name} → {selectedProfile.Name} ({selectedProfile.Server}:{selectedProfile.Port}).", false);
            }
            else
            {
                AppendLog($"Прокси отключен для {vm.Name}. Восстановлен прямой Интернет (IP Хоста).");
                Notify("Прямое подключение", $"Прокси отключен для {vm.Name}.", false);
            }

            ReloadProxyProfilesFromConfig(profileId);
            await _services.VmMonitor.RefreshNowAsync();
            SyncProxyControlsFromVm(vm);
        }
        catch (Exception ex)
        {
            AppendLog($"[!] Ошибка применения прокси: {ex.Message}");
            Notify("Ошибка прокси", ex.Message, true);
        }
        finally
        {
            vm.IsBusy = false;
            vm.BusyText = string.Empty;
        }
    }

    [RelayCommand]
    private async Task TestSelectedProxyAsync()
    {
        var prof = SelectedProxyProfile;
        if (prof is null)
        {
            Notify("Проверка прокси", "Нет выбранного профиля прокси.", true);
            return;
        }

        _proxyTestCts?.Cancel();
        _proxyTestCts?.Dispose();
        _proxyTestCts = new CancellationTokenSource();

        IsProxyTesting = true;
        using var _ = BeginGlobalTask($"Тест прокси {prof.Server}:{prof.Port}...");
        AppendLog($"Тестирование прокси '{prof.Name}' ({prof.Server}:{prof.Port})...");

        try
        {
            var res = await _services.ProxyTest.TestEndpointAsync(
                prof.Server, prof.Port, prof.Username, prof.Password,
                timeoutSeconds: 6,
                cancellationToken: _proxyTestCts.Token);

            if (res.Success)
            {
                var geo = !string.IsNullOrWhiteSpace(res.Country) ? $" ({res.Country}, {res.City})" : string.Empty;
                AppendLog($"Результат теста: УСПЕХ! Внешний IP: {res.ExitIp}{geo}, Пинг: {res.LatencyMs} мс");
                Notify("Прокси работает", $"IP: {res.ExitIp}{geo} • {res.LatencyMs} мс", false);
            }
            else
            {
                AppendLog($"Результат теста: ОШИБКА ({res.Error})");
                Notify("Прокси недоступен", res.Error ?? "Ошибка соединения", true);
            }
        }
        finally
        {
            IsProxyTesting = false;
        }
    }

    [RelayCommand]
    private async Task AddProxyAsync()
    {
        if (OpenAddProxyDialogAsync is null) return;
        var created = await OpenAddProxyDialogAsync();
        if (created is null) return;

        ReloadProxyProfilesFromConfig(created.Id);
        AppendLog($"Профиль '{created.Name}' ({created.Server}:{created.Port}) успешно добавлен!");
        Notify("Прокси добавлен", $"{created.Name} ({created.Server}:{created.Port})", false);
    }

    [RelayCommand]
    private async Task OpenProxyListAsync()
    {
        if (OpenProxyListDialogAsync is not null)
        {
            await OpenProxyListDialogAsync();
        }
    }

    [RelayCommand]
    private void OpenHyperVManager()
    {
        try
        {
            if (SelectedVm is not null)
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "vmconnect.exe",
                    Arguments = $"localhost \"{SelectedVm.Name}\"",
                    UseShellExecute = true
                });
            }
            else
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "virtmgmt.msc",
                    UseShellExecute = true
                });
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[!] Ошибка запуска vmconnect: {ex.Message}");
        }
    }

    [RelayCommand]
    private void OpenRdp()
    {
        var vm = SelectedVm;
        if (vm is null)
        {
            Notify("RDP подключение", "Выберите виртуальную машину.", true);
            return;
        }

        if (string.IsNullOrWhiteSpace(vm.IpAddress) || vm.IpAddress == "-")
        {
            Notify("RDP подключение", $"Не удалось определить IP адрес для '{vm.Name}'.", true);
            return;
        }

        try
        {
            AppendLog($"Запуск RDP (mstsc) к {vm.Name} ({vm.IpAddress})...");
            Process.Start(new ProcessStartInfo
            {
                FileName = "mstsc.exe",
                Arguments = $"/v:{vm.IpAddress}",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AppendLog($"[!] Ошибка запуска RDP: {ex.Message}");
            Notify("Ошибка RDP", ex.Message, true);
        }
    }

    [RelayCommand]
    private void ClearLog()
    {
        lock (_logSync)
        {
            _logBuilder.Clear();
        }
        LogText = string.Empty;
    }

    [RelayCommand]
    private void CopyLog()
    {
        try
        {
            if (!string.IsNullOrEmpty(LogText))
            {
                Clipboard.SetText(LogText);
                Notify("Скопировано", "Журнал скопирован в буфер обмена.", false);
            }
        }
        catch { }
    }

    public async Task ApplyVmSettingsChangeAsync(
        string originalVmName,
        string newName,
        int newCpu,
        int curCpu,
        int newRamGb,
        int curRamGb,
        int newVramMb,
        int curVramMb,
        string newIp,
        string curIp,
        bool stopIfRunning,
        Action<string> reportProgress)
    {
        var hwChanged = newCpu != curCpu || newRamGb != curRamGb || newVramMb != curVramMb;
        var ipChanged = !string.Equals(newIp, curIp, StringComparison.OrdinalIgnoreCase);
        var nameChanged = !string.Equals(newName, originalVmName, StringComparison.Ordinal);

        using var _ = BeginGlobalTask($"Сохранение настроек {originalVmName}...");

        if (hwChanged && stopIfRunning)
        {
            reportProgress($"Остановка виртуальной машины '{originalVmName}'...");
            AppendLog($"Остановка ВМ '{originalVmName}' перед изменением оборудования...");
            await _services.Wmi.TurnOffVmAsync(originalVmName);
        }

        if (hwChanged)
        {
            reportProgress("Применение параметров CPU / RAM / GPU-PV...");
            var applyCpu = newCpu != curCpu ? newCpu : 0;
            var applyRam = newRamGb != curRamGb ? (long)newRamGb * 1024L * 1024L * 1024L : 0L;
            var applyVram = newVramMb != curVramMb ? newVramMb : -1;
            var eName = PowerShellRunnerService.EscapeSingleQuoted(originalVmName);

            var res = await _services.PowerShell.RunHostProxyCommandAsync(
                $"Set-VMHardwareConfig -VMName '{eName}' -CPUCount {applyCpu} -RAMBytes {applyRam} -VRAMMB {applyVram} -ForceStop:$false",
                AppendLog);

            if (!res.Success)
            {
                throw new InvalidOperationException(FirstNonEmpty(res.StandardError, res.StandardOutput, "Не удалось обновить конфигурацию оборудования."));
            }

            AppendLog($"Параметры оборудования для '{originalVmName}' обновлены: {newCpu} vCPU, {newRamGb} ГБ RAM, {newVramMb} MB VRAM.");
        }

        if (ipChanged)
        {
            reportProgress($"Назначение статического IP {newIp}...");
            var eName = PowerShellRunnerService.EscapeSingleQuoted(originalVmName);
            var eIp = PowerShellRunnerService.EscapeSingleQuoted(newIp);

            var res = await _services.PowerShell.RunHostProxyCommandAsync(
                $"Set-VMStaticIP -VMName '{eName}' -IPAddress '{eIp}'",
                AppendLog);

            if (!res.Success)
            {
                throw new InvalidOperationException(FirstNonEmpty(res.StandardError, res.StandardOutput, "Не удалось обновить статический IP."));
            }

            AppendLog($"IP адрес для '{originalVmName}' изменен на {newIp}.");
        }

        var effectiveName = originalVmName;
        if (nameChanged)
        {
            reportProgress($"Переименование в '{newName}'...");
            var eOld = PowerShellRunnerService.EscapeSingleQuoted(originalVmName);
            var eNew = PowerShellRunnerService.EscapeSingleQuoted(newName);

            var res = await _services.PowerShell.RunHostProxyCommandAsync(
                $"Rename-GamingVM -OldVMName '{eOld}' -NewVMName '{eNew}'",
                AppendLog);

            if (!res.Success)
            {
                throw new InvalidOperationException(FirstNonEmpty(res.StandardError, res.StandardOutput, "Не удалось переименовать ВМ."));
            }

            effectiveName = newName;
            AppendLog($"Виртуальная машина '{originalVmName}' переименована в '{newName}'.");
        }

        _services.ProxyConfig.InvalidateCache();
        ReloadProxyProfilesFromConfig();
        await _services.VmMonitor.RefreshNowAsync();
        SelectVmByName(effectiveName);
        if (SelectedVm is not null)
        {
            SyncProxyControlsFromVm(SelectedVm);
        }
        Notify("Настройки сохранены", $"Параметры ВМ '{effectiveName}' успешно обновлены.", false);
    }

    public async Task DeleteProxyProfileAsync(ProxyProfile profile)
    {
        using var _ = BeginGlobalTask($"Удаление прокси {profile.Name}...");
        AppendLog($"Удаление профиля '{profile.Name}' ({profile.Id})...");

        var eId = PowerShellRunnerService.EscapeSingleQuoted(profile.Id);
        var res = await _services.PowerShell.RunHostProxyCommandAsync(
            $"Remove-ProxyProfile -ProfileId '{eId}'",
            AppendLog);

        if (!res.Success)
        {
            throw new InvalidOperationException(FirstNonEmpty(res.StandardError, res.StandardOutput, "Ошибка удаления прокси."));
        }

        _services.ProxyConfig.InvalidateCache();
        AppendLog($"Профиль '{profile.Name}' успешно удален!");
        ReloadProxyProfilesFromConfig();
        await _services.VmMonitor.RefreshNowAsync();
        if (SelectedVm is not null)
        {
            SyncProxyControlsFromVm(SelectedVm);
        }
    }

    public void SelectVmByName(string name)
    {
        RunOnUi(() =>
        {
            var match = Vms.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                SelectedVm = match;
            }
        });
    }

    public void AppendLog(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        string snapshot;
        lock (_logSync)
        {
            _logBuilder.AppendLine(line);
            if (_logBuilder.Length > MaxLogChars)
            {
                _logBuilder.Remove(0, _logBuilder.Length - (MaxLogChars - 10_000));
            }
            snapshot = _logBuilder.ToString();
        }

        RunOnUi(() => LogText = snapshot);
    }

    private void Notify(string title, string message, bool isError)
        => RunOnUi(() => ToastRequested?.Invoke(title, message, isError));

    private IDisposable BeginGlobalTask(string statusText)
    {
        Interlocked.Increment(ref _activeTaskCount);
        RunOnUi(() =>
        {
            IsAnyBackgroundTaskRunning = true;
            ActivityStatusText = statusText;
        });

        return new ScopeAction(() =>
        {
            var remaining = Interlocked.Decrement(ref _activeTaskCount);
            RunOnUi(() =>
            {
                if (remaining <= 0)
                {
                    IsAnyBackgroundTaskRunning = false;
                    ActivityStatusText = "Готово";
                }
            });
        });
    }

    private static string FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "Неизвестная ошибка";

    private static void RunOnUi(Action action)
    {
        var disp = Application.Current?.Dispatcher;
        if (disp is null || disp.CheckAccess())
        {
            action();
        }
        else
        {
            disp.BeginInvoke(action);
        }
    }

    private sealed class ScopeAction(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }
}
