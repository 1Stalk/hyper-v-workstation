using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HyperVWorkstation.Models;
using HyperVWorkstation.Services;

namespace HyperVWorkstation.ViewModels;

public sealed partial class DiagnosticRowViewModel : ObservableObject
{
    public string Key { get; }
    public string Label { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IconText))]
    [NotifyPropertyChangedFor(nameof(ValueColorHex))]
    private DiagnosticState _state = DiagnosticState.Pending;

    [ObservableProperty]
    private string _valueText = "Проверка...";

    public string IconText => State switch
    {
        DiagnosticState.Ok => "✓",
        DiagnosticState.Warning => "!",
        DiagnosticState.Error => "✕",
        DiagnosticState.Info => "i",
        _ => "…"
    };

    public string ValueColorHex => State switch
    {
        DiagnosticState.Ok => "#4ade80",
        DiagnosticState.Warning => "#fbbf24",
        DiagnosticState.Error => "#f87171",
        DiagnosticState.Info => "#a1a1aa",
        _ => "#71717a"
    };

    public DiagnosticRowViewModel(string key, string label)
    {
        Key = key;
        Label = label;
    }
}

public sealed partial class SetupStepViewModel : ObservableObject
{
    public int StepNumber { get; }
    public string Title { get; }
    public string Description { get; }
    public bool HasTestButton { get; }
    public string RunButtonLabel { get; }

    [ObservableProperty]
    private bool _isChecked;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusColorHex))]
    private PipelineStepStatus _status = PipelineStepStatus.Wait;

    [ObservableProperty]
    private string _statusLabel = "Ожидает";

    public string StatusColorHex => Status switch
    {
        PipelineStepStatus.Running => "#60a5fa",
        PipelineStepStatus.Done => "#4ade80",
        PipelineStepStatus.Error => "#f87171",
        _ => "#a1a1aa"
    };

    public SetupStepViewModel(int stepNumber, string title, string description, bool isChecked, bool hasTestButton = false, string runButtonLabel = "Запустить")
    {
        StepNumber = stepNumber;
        Title = title;
        Description = description;
        _isChecked = isChecked;
        HasTestButton = hasTestButton;
        RunButtonLabel = runButtonLabel;
    }

    public void SetBadge(PipelineStepStatus status, string? label = null)
    {
        Status = status;
        StatusLabel = label ?? status switch
        {
            PipelineStepStatus.Running => "Выполняется...",
            PipelineStepStatus.Done => "Готово",
            PipelineStepStatus.Error => "Ошибка",
            _ => "Ожидает"
        };
    }
}

public sealed partial class SetupWizardViewModel : ObservableObject
{
    private const int MaxLogChars = 100_000;

    private readonly AppServices _services;
    private readonly StringBuilder _logBuilder = new();
    private readonly object _logSync = new();
    private CancellationTokenSource? _pipelineCts;
    private bool _initialized;
    private int _hostGpuVramMb = 4096;
    private ulong _totalPartitionUnits = 1_000_000_000UL;

    public ObservableCollection<DiagnosticRowViewModel> Diagnostics { get; }
    public ObservableCollection<SetupStepViewModel> Steps { get; }

    public Func<string, string, bool>? ConfirmYesNo { get; set; }
    public Func<string, string, MessageBoxResult>? ConfirmYesNoCancel { get; set; }
    public Func<string, string?>? BrowseFolder { get; set; }
    public Action? SwitchToConsoleRequested { get; set; }
    public event Action<string, string, bool>? ToastRequested;

    [ObservableProperty]
    private string _repoRootText;

    [ObservableProperty]
    private string _overallBadgeText = "Проверка...";

    [ObservableProperty]
    private string _overallBadgeColorHex = "#fbbf24";

    [ObservableProperty]
    private bool _showEnableHyperVButton;

    [ObservableProperty]
    private bool _isDiagnosticsRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditAndRun))]
    private bool _isPipelineRunning;

    [ObservableProperty]
    private string _vhdDir = @"C:\Hyper-V\VMs";

    [ObservableProperty]
    private string _vmName = "Gaming-VM1";

    [ObservableProperty]
    private string _guestIp = "192.168.100.11";

    [ObservableProperty]
    private string _isoIndex = "3";

    [ObservableProperty]
    private string _cpuCount = "4";

    [ObservableProperty]
    private string _ramGb = "8";

    [ObservableProperty]
    private string _vramMb = "1024";

    [ObservableProperty]
    private bool _skipStreaming = true;

    [ObservableProperty]
    private string _logText = string.Empty;

    [ObservableProperty]
    private string _footerStatus = "Готов к проверке и настройке.";

    [ObservableProperty]
    private double _progressPercent;

    public bool CanEditAndRun => !IsPipelineRunning;

    public SetupWizardViewModel(AppServices services)
    {
        _services = services;
        _repoRootText = $"Каталог проекта: {services.Paths.RepoRoot}";

        Diagnostics = new ObservableCollection<DiagnosticRowViewModel>
        {
            new("Admin", "Права / ОС:"),
            new("HyperV", "Hyper-V (vmms):"),
            new("GPU", "GPU + GPU-PV:"),
            new("Tools", "Утилиты (00):"),
            new("ISO", "Windows 11 ISO:"),
            new("Soft", "Софт Desktop:"),
            new("Disk", "Свободно места:"),
            new("NetVM", "Сеть / База / VM1:")
        };

        Steps = new ObservableCollection<SetupStepViewModel>
        {
            new(0, "Шаг 0. Проверка / Докачка утилит (00-Download-Tools.ps1)",
                "Сверяет sing-box, sunshine, VDD, nefcon, VolumeId, Moonlight. Офлайн-проверка или догрузка.",
                isChecked: false, hasTestButton: true, runButtonLabel: "Скачать"),
            new(1, "Шаг 1. Настройка сети Hyper-V и NAT (01-Setup-Network.ps1)",
                "Создаёт VM-Gaming-Switch (192.168.100.1/24), WinNAT и правила Firewall для Moonlight/Sunshine.",
                isChecked: true),
            new(2, "Шаг 2. Стейджинг видеодрайвера GPU хоста (02-Prepare-Drivers.ps1)",
                "Извлекает драйвер GPU хоста (AMD / NVIDIA / Intel) из DriverStore, собирает VDD и скрипты.",
                isChecked: true),
            new(3, "Шаг 3. Сборка базового диска Gaming-Base.vhdx (03-Build-GamingVM.ps1)",
                @"Offline DISM из ISO (~3-5 мин): Windows 11 Pro, драйверы GPU, unattend, софт из software\desktop.",
                isChecked: true),
            new(4, "Шаг 4. Создание и настройка первой VM (04-Configure-GPU-PV.ps1)",
                "Differencing VHDX, уникальный HWID/SMBIOS/MAC, выделение GPU-PV и автоконфигурация.",
                isChecked: true)
        };
    }

    public async Task InitializeOnceAsync()
    {
        if (_initialized) return;

        try
        {
            var hw = await _services.Wmi.GetHostHardwareInfoAsync();
            _hostGpuVramMb = hw.GpuVramMb;
            _totalPartitionUnits = hw.TotalPartitionUnits;
        }
        catch { }

        SkipStreaming = true;
        _initialized = true;
        await RunDiagnosticsAsync();
    }

    partial void OnSkipStreamingChanged(bool value)
    {
        if (_initialized && !IsPipelineRunning)
        {
            _ = RunDiagnosticsAsync();
        }
    }

    [RelayCommand]
    public async Task RunDiagnosticsAsync()
    {
        if (IsDiagnosticsRunning) return;
        IsDiagnosticsRunning = true;
        OverallBadgeText = "Проверка...";
        OverallBadgeColorHex = "#38bdf8";
        FooterStatus = "Выполняется асинхронный аудит системы...";

        foreach (var row in Diagnostics)
        {
            row.State = DiagnosticState.Pending;
            row.ValueText = "Проверка...";
        }

        AppendLog("=== Запуск комплексной проверки системы и проекта ===");

        try
        {
            var report = await _services.Diagnostics.RunDiagnosticsAsync(VhdDir.Trim(), VmName.Trim(), SkipStreaming);
            _hostGpuVramMb = report.HostGpuVramMb > 0 ? report.HostGpuVramMb : 4096;
            _totalPartitionUnits = report.TotalPartitionUnits > 0 ? report.TotalPartitionUnits : 1_000_000_000UL;

            foreach (var check in report.Checks)
            {
                var row = Diagnostics.FirstOrDefault(r => r.Key == check.Key);
                if (row is not null)
                {
                    row.State = check.State;
                    row.ValueText = check.Text;
                }
                AppendLog(check.LogMessage);
            }

            ShowEnableHyperVButton = report.ShowEnableHyperVButton;

            Steps[0].SetBadge(report.ToolsReady ? PipelineStepStatus.Done : PipelineStepStatus.Wait, report.ToolsBadgeLabel);
            Steps[0].IsChecked = !report.ToolsReady;
            Steps[1].SetBadge(report.NetworkReady ? PipelineStepStatus.Done : PipelineStepStatus.Wait, report.NetworkReady ? "Уже настроено" : "Ожидает");
            Steps[2].SetBadge(report.DriversReady ? PipelineStepStatus.Done : PipelineStepStatus.Wait, report.DriversReady ? "Подготовлено" : "Ожидает");
            Steps[3].SetBadge(report.BaseVhdReady ? PipelineStepStatus.Done : PipelineStepStatus.Wait, report.BaseVhdReady ? "Образ есть" : "Ожидает");
            Steps[4].SetBadge(report.FirstVmReady ? PipelineStepStatus.Done : PipelineStepStatus.Wait, report.FirstVmReady ? "VM создана" : "Ожидает");

            if (report.ErrorCount == 0 && report.WarningCount == 0)
            {
                OverallBadgeText = "Полностью готов";
                OverallBadgeColorHex = "#4ade80";
                FooterStatus = "Диагностика пройдена: система готова к развёртыванию.";
            }
            else if (report.ErrorCount == 0)
            {
                OverallBadgeText = $"Есть замечания ({report.WarningCount})";
                OverallBadgeColorHex = "#fbbf24";
                FooterStatus = $"Система готова с незначительными замечаниями ({report.WarningCount}).";
            }
            else
            {
                OverallBadgeText = $"Нужна подготовка ({report.ErrorCount} ош.)";
                OverallBadgeColorHex = "#f87171";
                FooterStatus = $"Обнаружены блокирующие проблемы ({report.ErrorCount}). См. журнал.";
            }

            AppendLog("=== Проверка завершена ===");
        }
        catch (Exception ex)
        {
            AppendLog($"[!] Ошибка диагностики: {ex.Message}");
            FooterStatus = $"Ошибка диагностики: {ex.Message}";
        }
        finally
        {
            IsDiagnosticsRunning = false;
        }
    }

    [RelayCommand]
    private async Task EnableHyperVAsync()
    {
        if (IsPipelineRunning) return;
        if (ConfirmYesNo?.Invoke("Включить компонент Windows 'Microsoft-Hyper-V' (потребуется перезагрузка ПК)?", "Включение Hyper-V") != true)
        {
            return;
        }

        IsPipelineRunning = true;
        FooterStatus = "Включение компонента Microsoft-Hyper-V...";
        AppendLog("Включение компонента Microsoft-Hyper-V...");

        try
        {
            var res = await _services.PowerShell.RunInlineScriptAsync(
                "$r = Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V -All -NoRestart; Write-Output \"RESTART:$($r.RestartNeeded)\"",
                AppendLog);

            if (!res.Success)
            {
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(res.StandardError) ? "Не удалось включить Hyper-V." : res.StandardError);
            }

            var restartNeeded = res.StandardOutput.Contains("RESTART:True", StringComparison.OrdinalIgnoreCase);
            AppendLog($"[+] Hyper-V включён. Необходима перезагрузка: {restartNeeded}");

            if (restartNeeded && ConfirmYesNo?.Invoke("Hyper-V успешно включён! Для активации необходимо перезагрузить компьютер.\n\nПерезагрузить сейчас?", "Требуется перезагрузка") == true)
            {
                await _services.PowerShell.RunInlineScriptAsync("Restart-Computer -Force");
                return;
            }

            await RunDiagnosticsAsync();
        }
        catch (Exception ex)
        {
            AppendLog($"[!] Ошибка включения Hyper-V: {ex.Message}");
            Notify("Ошибка Hyper-V", ex.Message, true);
        }
        finally
        {
            IsPipelineRunning = false;
        }
    }

    [RelayCommand]
    private void BrowseVhdDirectory()
    {
        if (BrowseFolder is null) return;
        var selected = BrowseFolder(VhdDir);
        if (!string.IsNullOrWhiteSpace(selected))
        {
            VhdDir = selected;
            _ = RunDiagnosticsAsync();
        }
    }

    [RelayCommand]
    private Task CheckToolsOnlyAsync() => ExecuteStepsAsync([BuildStepSpec(0, checkOnly: true)]);

    [RelayCommand]
    private async Task RunSingleStepAsync(SetupStepViewModel? step)
    {
        if (step is null || IsPipelineRunning) return;

        if (step.StepNumber == 3)
        {
            var baseVhd = Path.Combine(VhdDir.Trim(), "Gaming-Base.vhdx");
            if (File.Exists(baseVhd) && ConfirmYesNo?.Invoke($"Базовый диск уже существует:\n{baseVhd}\n\nПересобрать его заново (старый файл будет удалён)?", "Подтверждение") != true)
            {
                return;
            }
        }

        await ExecuteStepsAsync([BuildStepSpec(step.StepNumber, checkOnly: false)]);
    }

    [RelayCommand]
    private async Task RunAllSelectedAsync()
    {
        if (IsPipelineRunning) return;

        var specs = new List<SetupStepSpec>();
        foreach (var step in Steps)
        {
            if (!step.IsChecked) continue;

            if (step.StepNumber == 3)
            {
                var baseVhd = Path.Combine(VhdDir.Trim(), "Gaming-Base.vhdx");
                if (File.Exists(baseVhd) && ConfirmYesNoCancel is not null)
                {
                    var ans = ConfirmYesNoCancel(
                        $"Базовый диск уже существует:\n{baseVhd}\n\nПересобрать Шаг 3 заново? (Нажмите 'Нет', чтобы пропустить пересборку базы и перейти сразу к Шагу 4).",
                        "Базовый образ найден");
                    if (ans == MessageBoxResult.Cancel) return;
                    if (ans == MessageBoxResult.No) continue;
                }
            }

            specs.Add(BuildStepSpec(step.StepNumber, checkOnly: false));
        }

        if (specs.Count == 0)
        {
            Notify("Внимание", "Не выбран ни один шаг для выполнения.", true);
            return;
        }

        await ExecuteStepsAsync(specs);
    }

    [RelayCommand]
    private void CancelPipeline()
    {
        if (_pipelineCts is not null && !_pipelineCts.IsCancellationRequested)
        {
            AppendLog("[!] Запрошена остановка текущего процесса...");
            _pipelineCts.Cancel();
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

    private SetupStepSpec BuildStepSpec(int stepNum, bool checkOnly)
    {
        var vhdRoot = VhdDir.Trim();
        var baseVhd = Path.Combine(vhdRoot, "Gaming-Base.vhdx");
        var vmName = VmName.Trim();
        var vmVhd = Path.Combine(vhdRoot, $"{vmName}.vhdx");
        var guestIp = GuestIp.Trim();

        _ = int.TryParse(IsoIndex.Trim(), out var isoIdx);
        if (isoIdx <= 0) isoIdx = 3;

        _ = int.TryParse(CpuCount.Trim(), out var cpu);
        if (cpu <= 0) cpu = 4;

        _ = int.TryParse(RamGb.Trim(), out var ram);
        if (ram <= 0) ram = 8;
        var ramBytes = (long)ram * 1024L * 1024L * 1024L;

        _ = int.TryParse(VramMb.Trim(), out var vram);
        var vramUnits = ProxyQuickParser.CalculateVramUnits(vram, _hostGpuVramMb, _totalPartitionUnits);

        var skipStreamFlag = SkipStreaming ? "-SkipStreaming" : "-SkipStreaming:$false";
        var skipSunFlag = SkipStreaming ? "-SkipSunshine" : "-SkipSunshine:$false";

        static string E(string s) => PowerShellRunnerService.EscapeSingleQuoted(s);

        return stepNum switch
        {
            0 => new SetupStepSpec(0,
                checkOnly ? "Проверка утилит (00)" : "Загрузка утилит (00)",
                Path.Combine(_services.Paths.ScriptsDir, "00-Download-Tools.ps1"),
                $"{(checkOnly ? "-CheckOnly " : string.Empty)}{skipStreamFlag}".Trim()),
            1 => new SetupStepSpec(1,
                "Настройка сети и NAT (01)",
                Path.Combine(_services.Paths.ScriptsDir, "01-Setup-Network.ps1"),
                skipStreamFlag),
            2 => new SetupStepSpec(2,
                "Подготовка драйверов GPU (02)",
                Path.Combine(_services.Paths.ScriptsDir, "02-Prepare-Drivers.ps1"),
                skipSunFlag),
            3 => new SetupStepSpec(3,
                "Сборка базового VHDX (03)",
                Path.Combine(_services.Paths.ScriptsDir, "03-Build-GamingVM.ps1"),
                $"-VHDPath '{E(baseVhd)}' -ImageIndex {isoIdx} -GuestIP '{E(guestIp)}' {skipSunFlag}"),
            _ => new SetupStepSpec(4,
                $"Создание VM '{vmName}' (04)",
                Path.Combine(_services.Paths.ScriptsDir, "04-Configure-GPU-PV.ps1"),
                $"-MasterVHDPath '{E(baseVhd)}' -VMName '{E(vmName)}' -VHDPath '{E(vmVhd)}' -GuestIP '{E(guestIp)}' -CPUCount {cpu} -MemoryBytes {ramBytes} -VRAMUnits {vramUnits} {skipSunFlag}")
        };
    }

    private async Task ExecuteStepsAsync(IReadOnlyList<SetupStepSpec> specs)
    {
        if (IsPipelineRunning || specs.Count == 0) return;

        IsPipelineRunning = true;
        ProgressPercent = 0;
        _pipelineCts?.Dispose();
        _pipelineCts = new CancellationTokenSource();
        var ct = _pipelineCts.Token;

        var completed = 0;
        try
        {
            foreach (var spec in specs)
            {
                ct.ThrowIfCancellationRequested();

                var stepVm = Steps[spec.StepNumber];
                stepVm.SetBadge(PipelineStepStatus.Running);
                FooterStatus = $"Выполняется: {spec.Title}...";
                AppendLog($">>> Запуск этапа: {spec.Title}");

                var result = await _services.PowerShell.RunScriptFileAsync(
                    spec.ScriptPath,
                    spec.Arguments,
                    AppendLog,
                    ct);

                if (result.Success)
                {
                    stepVm.SetBadge(PipelineStepStatus.Done);
                    completed++;
                    ProgressPercent = Math.Round((double)completed / specs.Count * 100.0);
                    AppendLog($"<<< Этап '{spec.Title}' завершён успешно.");
                }
                else
                {
                    stepVm.SetBadge(PipelineStepStatus.Error, $"Ошибка ({result.ExitCode})");
                    FooterStatus = $"Ошибка на этапе: {spec.Title} (код {result.ExitCode}).";
                    AppendLog($"[!] Этап '{spec.Title}' завершился с ошибкой (код {result.ExitCode}).");
                    Notify("Ошибка настройки", $"Этап '{spec.Title}' завершился с кодом {result.ExitCode}.", true);
                    return;
                }
            }

            ProgressPercent = 100;
            FooterStatus = "Все выбранные этапы успешно завершены.";
            AppendLog("=== Все выбранные этапы успешно выполнены! ===");
            Notify("Настройка завершена", "Выбранные этапы выполнены успешно.", false);

            await _services.VmMonitor.RefreshNowAsync();
            await RunDiagnosticsAsync();

            if (specs.Count > 1 && ConfirmYesNo?.Invoke("Автоматическая настройка завершена!\n\nПерейти в главную консоль управления Hyper-V Workstation?", "Готово") == true)
            {
                SwitchToConsoleRequested?.Invoke();
            }
        }
        catch (OperationCanceledException)
        {
            FooterStatus = "Операция остановлена пользователем.";
            AppendLog("[!] Выполнение прервано пользователем.");
            foreach (var s in Steps.Where(s => s.Status == PipelineStepStatus.Running))
            {
                s.SetBadge(PipelineStepStatus.Wait, "Прервано");
            }
        }
        catch (Exception ex)
        {
            FooterStatus = $"Ошибка: {ex.Message}";
            AppendLog($"[!] Исключение при выполнении этапа: {ex.Message}");
            Notify("Ошибка", ex.Message, true);
        }
        finally
        {
            IsPipelineRunning = false;
        }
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
}
