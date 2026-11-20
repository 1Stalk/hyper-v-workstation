using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HyperVWorkstation.Models;
using HyperVWorkstation.Services;
using HyperVWorkstation.ViewModels;
using HyperVWorkstation.Views.Dialogs;

namespace HyperVWorkstation.Views;

public partial class VmConsoleView : UserControl
{
    private AppServices? _services;
    private Window? _ownerWindow;

    public VmConsoleView()
    {
        InitializeComponent();
    }

    public void Configure(AppServices services, Window ownerWindow)
    {
        _services = services;
        _ownerWindow = ownerWindow;

        if (DataContext is not VmConsoleViewModel vm) return;

        vm.ConfirmAction = (message, title) =>
            MessageBox.Show(_ownerWindow, message, title ?? "Подтверждение", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

        vm.PromptPairPinDialogAsync = (vmName, vmIp) =>
        {
            var dlg = new PairMoonlightDialog(vmName, vmIp) { Owner = _ownerWindow };
            return Task.FromResult(dlg.ShowDialog() == true ? dlg.PinResult : null);
        };

        vm.PromptRenameDialogAsync = targetVm =>
        {
            var existingNames = vm.Vms.Select(v => v.Name).ToList();
            var dlg = new RenameVmDialog(targetVm.Name, existingNames) { Owner = _ownerWindow };
            return Task.FromResult(dlg.ShowDialog() == true ? dlg.NewVmName : null);
        };

        vm.PromptCloneDialogAsync = (defaultName, defaultIp, defaultSkip) =>
        {
            var dlg = new CloneVmDialog(defaultName, defaultIp, defaultSkip) { Owner = _ownerWindow };
            return Task.FromResult<(string, string, bool)?>(
                dlg.ShowDialog() == true ? (dlg.VmName, dlg.GuestIp, dlg.SkipSunshine) : null);
        };

        vm.OpenSettingsDialogAsync = (targetVm, focusParam) =>
        {
            if (_services is null) return Task.CompletedTask;
            var dlg = new VmSettingsDialog(targetVm, vm, _services, focusParam) { Owner = _ownerWindow };
            dlg.ShowDialog();
            return Task.CompletedTask;
        };

        vm.OpenAddProxyDialogAsync = () =>
        {
            if (_services is null) return Task.FromResult<ProxyProfile?>(null);
            var dlg = new AddProxyDialog(_services) { Owner = _ownerWindow };
            return Task.FromResult(dlg.ShowDialog() == true ? dlg.CreatedProfile : null);
        };

        vm.OpenProxyListDialogAsync = () =>
        {
            if (_services is null) return Task.CompletedTask;
            var dlg = new ProxyListDialog(vm, _services) { Owner = _ownerWindow };
            dlg.ShowDialog();
            return Task.CompletedTask;
        };
    }

    private void ListVMs_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var hit = VisualTreeHelper.HitTest(ListVMs, e.GetPosition(ListVMs));
        var current = hit?.VisualHit;
        while (current is not null && current != ListVMs)
        {
            if (current is ListBoxItem item && item.DataContext is VmItemViewModel vmItem)
            {
                ListVMs.SelectedItem = vmItem;
                break;
            }
            current = VisualTreeHelper.GetParent(current);
        }
    }

    private void TxtLog_TextChanged(object sender, TextChangedEventArgs e)
    {
        TxtLog.ScrollToEnd();
    }
}
