using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HyperVWorkstation.Services;

namespace HyperVWorkstation.ViewModels;

public enum AppPageTab
{
    VmConsole = 0,
    SetupWizard = 1
}

public sealed partial class MainWindowViewModel : ObservableObject
{
    public AppServices Services { get; }
    public VmConsoleViewModel ConsoleVm { get; }
    public SetupWizardViewModel SetupVm { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConsoleTabActive))]
    [NotifyPropertyChangedFor(nameof(IsSetupTabActive))]
    private AppPageTab _activeTab = AppPageTab.VmConsole;

    public bool IsConsoleTabActive => ActiveTab == AppPageTab.VmConsole;
    public bool IsSetupTabActive => ActiveTab == AppPageTab.SetupWizard;

    public MainWindowViewModel(AppServices services, bool openSetupInitially)
    {
        Services = services;
        ConsoleVm = new VmConsoleViewModel(services);
        SetupVm = new SetupWizardViewModel(services);
        SetupVm.SwitchToConsoleRequested = () => ActiveTab = AppPageTab.VmConsole;

        if (openSetupInitially)
        {
            ActiveTab = AppPageTab.SetupWizard;
        }
    }

    [RelayCommand]
    private void SelectConsoleTab()
    {
        ActiveTab = AppPageTab.VmConsole;
    }

    [RelayCommand]
    private async Task SelectSetupTabAsync()
    {
        ActiveTab = AppPageTab.SetupWizard;
        await SetupVm.InitializeOnceAsync();
    }
}
