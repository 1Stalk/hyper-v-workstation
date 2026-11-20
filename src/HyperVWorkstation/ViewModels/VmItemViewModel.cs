using CommunityToolkit.Mvvm.ComponentModel;
using HyperVWorkstation.Models;

namespace HyperVWorkstation.ViewModels;

public sealed partial class VmItemViewModel : ObservableObject
{
    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string _guid = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRunning))]
    [NotifyPropertyChangedFor(nameof(StateText))]
    [NotifyPropertyChangedFor(nameof(StateBadgeText))]
    [NotifyPropertyChangedFor(nameof(StatusDotHex))]
    [NotifyPropertyChangedFor(nameof(StatusBadgeBgHex))]
    [NotifyPropertyChangedFor(nameof(StatusBadgeFgHex))]
    private VmPowerState _state = VmPowerState.Off;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CpuText))]
    private int _cpuCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RamText))]
    private double _ramStartupGb;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VramText))]
    private int _vramMb;

    [ObservableProperty]
    private string _ipAddress = "-";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProxyStatusText))]
    [NotifyPropertyChangedFor(nameof(ProxyBadgeBgHex))]
    [NotifyPropertyChangedFor(nameof(ProxyBadgeFgHex))]
    [NotifyPropertyChangedFor(nameof(KillSwitchText))]
    private bool _proxyEnabled;

    [ObservableProperty]
    private string? _proxyProfileId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProxyStatusText))]
    private string _proxyProfileName = "Прямой Интернет (IP Хоста)";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProxyStatusText))]
    private string? _proxyServer;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _busyText = string.Empty;

    public bool IsRunning => State == VmPowerState.Running;

    public string StateText => State switch
    {
        VmPowerState.Running => "Работает",
        VmPowerState.Starting => "Запускается...",
        VmPowerState.Stopping => "Останавливается...",
        VmPowerState.Paused => "Пауза",
        VmPowerState.Saved => "Сохранена",
        _ => "Остановлена"
    };

    public string StateBadgeText => StateText.ToUpperInvariant();

    public string StatusDotHex => State switch
    {
        VmPowerState.Running => "#22c55e",
        VmPowerState.Starting or VmPowerState.Stopping => "#38bdf8",
        VmPowerState.Paused or VmPowerState.Saved => "#f59e0b",
        _ => "#71717a"
    };

    public string StatusBadgeBgHex => State switch
    {
        VmPowerState.Running => "#14532d",
        VmPowerState.Starting or VmPowerState.Stopping => "#0c4a6e",
        VmPowerState.Paused or VmPowerState.Saved => "#451a03",
        _ => "#27272a"
    };

    public string StatusBadgeFgHex => State switch
    {
        VmPowerState.Running => "#86efac",
        VmPowerState.Starting or VmPowerState.Stopping => "#7dd3fc",
        VmPowerState.Paused or VmPowerState.Saved => "#fcd34d",
        _ => "#d4d4d8"
    };

    public string CpuText => $"{CpuCount} ядер";
    public string RamText => $"{RamStartupGb:0.#} ГБ";
    public string VramText => VramMb > 0 ? $"{VramMb} MB VRAM" : "0 MB";

    public string ProxyStatusText => ProxyEnabled && !string.IsNullOrWhiteSpace(ProxyServer)
        ? $"{ProxyProfileName} ({ProxyServer})"
        : "Прямой Интернет (IP Хоста)";

    public string ProxyBadgeBgHex => ProxyEnabled ? "#14532d" : "#27272a";
    public string ProxyBadgeFgHex => ProxyEnabled ? "#4ade80" : "#a1a1aa";
    public string KillSwitchText => ProxyEnabled ? "Kill-Switch: АКТИВЕН" : "Прямой NAT";

    public void ApplySnapshot(VmSnapshot snapshot, VmProxyState proxyState)
    {
        Name = snapshot.Name;
        Guid = snapshot.Guid;
        State = snapshot.State;
        CpuCount = snapshot.CpuCount;
        RamStartupGb = snapshot.RamStartupGb;
        VramMb = snapshot.VramMb;
        if (!string.IsNullOrWhiteSpace(snapshot.IpAddress))
        {
            IpAddress = snapshot.IpAddress;
        }

        ProxyEnabled = proxyState.Enabled;
        ProxyProfileId = proxyState.ProfileId;
        ProxyProfileName = proxyState.ProfileName;
        ProxyServer = proxyState.Server;
    }

    public static VmItemViewModel FromSnapshot(VmSnapshot snapshot, VmProxyState proxyState)
    {
        var vm = new VmItemViewModel();
        vm.ApplySnapshot(snapshot, proxyState);
        return vm;
    }
}
