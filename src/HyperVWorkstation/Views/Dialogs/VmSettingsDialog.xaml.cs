using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HyperVWorkstation.Services;
using HyperVWorkstation.ViewModels;
using Wpf.Ui.Controls;
using ComboBoxItem = System.Windows.Controls.ComboBoxItem;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace HyperVWorkstation.Views.Dialogs;

public partial class VmSettingsDialog : FluentWindow
{
    private readonly VmItemViewModel _targetVm;
    private readonly VmConsoleViewModel _consoleVm;
    private readonly AppServices _services;
    private readonly string? _focusParam;
    private readonly int _curCpu;
    private readonly int _curRamGb;
    private readonly int _curVramMb;
    private readonly string _curIp;
    private bool _isSaving;

    public VmSettingsDialog(VmItemViewModel targetVm, VmConsoleViewModel consoleVm, AppServices services, string? focusParam = null)
    {
        InitializeComponent();
        _targetVm = targetVm;
        _consoleVm = consoleVm;
        _services = services;
        _focusParam = focusParam;

        _curCpu = targetVm.CpuCount > 0 ? targetVm.CpuCount : 4;
        _curRamGb = (int)Math.Round(targetVm.RamStartupGb > 0 ? targetVm.RamStartupGb : 8);
        _curVramMb = targetVm.VramMb;
        _curIp = targetVm.IpAddress;

        DlgTitleBar.Title = $"Настройки ВМ — {targetVm.Name}";
        TxtHostLimits.Text = $"Хост: {consoleVm.HostInfo.CpuName} ({consoleVm.HostInfo.LogicalCores} vCPU, {consoleVm.HostInfo.TotalRamGb:0} ГБ RAM)";
        TxtVramLabel.Text = $"GPU-PV Видеопамять ({consoleVm.HostInfo.GpuName}):";

        TxtVmName.Text = targetVm.Name;
        TxtIp.Text = _curIp;

        if (targetVm.IsRunning)
        {
            PnlRunningWarning.Visibility = Visibility.Visible;
            BadgeState.Background = new SolidColorBrush(Color.FromRgb(21, 128, 61));
            TxtState.Text = "РАБОТАЕТ";
            TxtState.Foreground = new SolidColorBrush(Color.FromRgb(134, 239, 172));
        }

        PopulateCpuOptions(consoleVm.HostInfo.LogicalCores);
        PopulateRamOptions((int)Math.Max(16, consoleVm.HostInfo.TotalRamGb));
        PopulateVramOptions();

        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        switch (_focusParam?.ToUpperInvariant())
        {
            case "CPU": CmbCpu.Focus(); break;
            case "RAM": CmbRam.Focus(); break;
            case "VRAM": CmbVram.Focus(); break;
            case "IP": TxtIp.Focus(); TxtIp.SelectAll(); break;
            default: TxtVmName.Focus(); TxtVmName.SelectAll(); break;
        }
    }

    private void PopulateCpuOptions(int maxCores)
    {
        var presets = new[] { 1, 2, 4, 6, 8, 12, 16, 24, 32, 36, 48, 64 }
            .Where(c => c <= Math.Max(maxCores, _curCpu))
            .ToList();
        if (!presets.Contains(maxCores) && maxCores > 0) presets.Add(maxCores);
        if (!presets.Contains(_curCpu)) presets.Add(_curCpu);
        presets.Sort();

        foreach (var c in presets)
        {
            var suffix = c == 4 ? " (Рекомендуется)" : c == maxCores ? " (Максимум хоста)" : string.Empty;
            var word = c == 1 ? "ядро" : c is >= 2 and <= 4 ? "ядра" : "ядер";
            var item = new ComboBoxItem { Content = $"{c} {word}{suffix}", Tag = c };
            var idx = CmbCpu.Items.Add(item);
            if (c == _curCpu) CmbCpu.SelectedIndex = idx;
        }
    }

    private void PopulateRamOptions(int maxRamGb)
    {
        var presets = new[] { 2, 4, 6, 8, 12, 16, 24, 32, 48, 64, 96, 128 }
            .Where(r => r <= Math.Max(maxRamGb, _curRamGb))
            .ToList();
        if (!presets.Contains(_curRamGb)) presets.Add(_curRamGb);
        presets.Sort();

        foreach (var r in presets)
        {
            var suffix = r == 8 ? " (Стандарт)" : r == 16 ? " (Рекомендуется)" : string.Empty;
            var item = new ComboBoxItem { Content = $"{r} ГБ{suffix}", Tag = r };
            var idx = CmbRam.Items.Add(item);
            if (r == _curRamGb) CmbRam.SelectedIndex = idx;
        }
    }

    private void PopulateVramOptions()
    {
        var hostVram = _consoleVm.HostInfo.GpuVramMb > 0 ? _consoleVm.HostInfo.GpuVramMb : 4096;
        var fractions = new (double Ratio, string UnitLabel, string Note)[]
        {
            (1.0 / 16.0, "62.5M", "1/16 GPU"),
            (1.0 / 8.0,  "125M",  "1/8 GPU"),
            (1.0 / 4.0,  "250M",  "1/4 GPU"),
            (3.0 / 8.0,  "375M",  "3/8 GPU"),
            (1.0 / 2.0,  "500M",  "1/2 GPU"),
            (3.0 / 4.0,  "750M",  "3/4 GPU"),
            (1.0,        "1000M", "Полный GPU")
        };

        var presets = new List<(int Mb, string Label)>
        {
            (0, "0 MB (Без GPU адаптера)")
        };

        var seenMb = new HashSet<int> { 0 };
        foreach (var (ratio, unitLabel, note) in fractions)
        {
            var mb = (int)Math.Round(hostVram * ratio);
            if (mb <= 0 || !seenMb.Add(mb)) continue;
            presets.Add((mb, $"{mb} MB VRAM ({unitLabel} единиц • {note})"));
        }

        foreach (var stdMb in new[] { 512, 1024, 2048, 4096 })
        {
            if (stdMb < hostVram && seenMb.Add(stdMb))
            {
                var pct = Math.Round((double)stdMb / hostVram * 100.0, 0);
                presets.Add((stdMb, $"{stdMb} MB VRAM (~{pct:0}% GPU)"));
            }
        }

        presets.Sort((a, b) => a.Mb.CompareTo(b.Mb));

        var matched = false;
        foreach (var (mb, label) in presets)
        {
            var idx = CmbVram.Items.Add(new ComboBoxItem { Content = label, Tag = mb });
            if (mb == _curVramMb)
            {
                CmbVram.SelectedIndex = idx;
                matched = true;
            }
        }

        if (!matched)
        {
            var idx = CmbVram.Items.Add(new ComboBoxItem { Content = $"{_curVramMb} MB VRAM (Текущее)", Tag = _curVramMb });
            CmbVram.SelectedIndex = idx;
        }
    }

    private void BtnSuggestIp_Click(object sender, RoutedEventArgs e)
    {
        var cfg = _services.ProxyConfig.LoadConfig();
        var used = _consoleVm.Vms.Select(v => v.IpAddress)
            .Concat(cfg.Assignments.Values.Select(a => a.Ip));

        var suggested = ProxyQuickParser.SuggestNextFreeNatIp(used);
        TxtIp.Text = suggested;
        SetStatus($"Выбран свободный IP: {suggested}", Color.FromRgb(56, 189, 248));
    }

    private async void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        if (_isSaving) return;

        var newName = TxtVmName.Text.Trim();
        var newCpu = (CmbCpu.SelectedItem as ComboBoxItem)?.Tag is int cpuVal ? cpuVal : _curCpu;
        var newRamGb = (CmbRam.SelectedItem as ComboBoxItem)?.Tag is int ramVal ? ramVal : _curRamGb;
        var newVramMb = (CmbVram.SelectedItem as ComboBoxItem)?.Tag is int vramVal ? vramVal : _curVramMb;
        var newIp = TxtIp.Text.Trim();

        var (nameOk, nameErr) = ProxyQuickParser.ValidateVmName(newName);
        if (!nameOk)
        {
            SetStatus(nameErr!, Color.FromRgb(239, 68, 68));
            return;
        }

        if (!string.Equals(newName, _targetVm.Name, StringComparison.OrdinalIgnoreCase)
            && _consoleVm.Vms.Any(v => string.Equals(v.Name, newName, StringComparison.OrdinalIgnoreCase)))
        {
            SetStatus($"ВМ с именем '{newName}' уже существует.", Color.FromRgb(239, 68, 68));
            return;
        }

        var (ipOk, ipErr) = ProxyQuickParser.ValidateNatIp(newIp);
        if (!ipOk)
        {
            SetStatus(ipErr!, Color.FromRgb(239, 68, 68));
            return;
        }

        if (!string.Equals(newIp, _curIp, StringComparison.OrdinalIgnoreCase))
        {
            var cfg = _services.ProxyConfig.LoadConfig();
            var conflictVm = _consoleVm.Vms
                .Where(v => !string.Equals(v.Name, _targetVm.Name, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(v.IpAddress, newIp, StringComparison.OrdinalIgnoreCase))
                .Select(v => v.Name)
                .FirstOrDefault();

            conflictVm ??= cfg.Assignments
                .Where(kv => !string.Equals(kv.Key, _targetVm.Name, StringComparison.OrdinalIgnoreCase)
                             && string.Equals(kv.Value.Ip, newIp, StringComparison.OrdinalIgnoreCase))
                .Select(kv => kv.Key)
                .FirstOrDefault();

            if (conflictVm is not null)
            {
                SetStatus($"IP адрес '{newIp}' уже назначен ВМ '{conflictVm}'.", Color.FromRgb(239, 68, 68));
                return;
            }
        }

        var hwChanged = newCpu != _curCpu || newRamGb != _curRamGb || newVramMb != _curVramMb;
        var ipChanged = !string.Equals(newIp, _curIp, StringComparison.OrdinalIgnoreCase);
        var nameChanged = !string.Equals(newName, _targetVm.Name, StringComparison.Ordinal);

        if (!hwChanged && !ipChanged && !nameChanged)
        {
            DialogResult = true;
            Close();
            return;
        }

        var stopIfRunning = false;
        if (hwChanged && _targetVm.IsRunning)
        {
            var ans = MessageBox.Show(
                this,
                $"Виртуальная машина '{_targetVm.Name}' работает.\n\nДля изменения CPU ({newCpu}), RAM ({newRamGb} ГБ) и GPU-PV ({newVramMb} MB) виртуальная машина должна быть выключена.\n\nВыключить ВМ сейчас и применить новые параметры?",
                "Требуется остановка ВМ",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (ans != MessageBoxResult.Yes)
            {
                SetStatus("Применение отменено: ВМ должна быть выключена.", Color.FromRgb(245, 158, 11));
                return;
            }
            stopIfRunning = true;
        }

        SetBusy(true, "Применение настроек...");
        try
        {
            await _consoleVm.ApplyVmSettingsChangeAsync(
                originalVmName: _targetVm.Name,
                newName: newName,
                newCpu: newCpu,
                curCpu: _curCpu,
                newRamGb: newRamGb,
                curRamGb: _curRamGb,
                newVramMb: newVramMb,
                curVramMb: _curVramMb,
                newIp: newIp,
                curIp: _curIp,
                stopIfRunning: stopIfRunning,
                reportProgress: msg => Dispatcher.BeginInvoke(() => SetStatus(msg, Color.FromRgb(56, 189, 248))));

            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            SetStatus($"Ошибка сохранения: {ex.Message}", Color.FromRgb(239, 68, 68));
        }
        finally
        {
            SetBusy(false, null);
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        if (_isSaving) return;
        DialogResult = false;
        Close();
    }

    private void SetBusy(bool busy, string? statusText)
    {
        _isSaving = busy;
        BusyRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        BtnSave.IsEnabled = !busy;
        BtnCancel.IsEnabled = !busy;
        BtnSuggestIp.IsEnabled = !busy;
        TxtVmName.IsEnabled = !busy;
        CmbCpu.IsEnabled = !busy;
        CmbRam.IsEnabled = !busy;
        CmbVram.IsEnabled = !busy;
        TxtIp.IsEnabled = !busy;
        if (statusText is not null)
        {
            SetStatus(statusText, Color.FromRgb(56, 189, 248));
        }
    }

    private void SetStatus(string text, Color color)
    {
        TxtStatus.Text = text;
        TxtStatus.Foreground = new SolidColorBrush(color);
    }
}
