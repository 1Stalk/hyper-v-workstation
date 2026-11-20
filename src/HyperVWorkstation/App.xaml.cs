using System.Windows;
using HyperVWorkstation.Services;
using HyperVWorkstation.ViewModels;
using HyperVWorkstation.Views;

namespace HyperVWorkstation;

public partial class App : Application
{
    private AppServices? _services;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show(
                $"Непредвиденная ошибка интерфейса:\n\n{args.Exception.Message}",
                "Hyper-V Workstation",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            args.Handled = true;
        };

        var openSetup = e.Args.Any(a =>
            string.Equals(a, "--setup", StringComparison.OrdinalIgnoreCase)
            || string.Equals(a, "/setup", StringComparison.OrdinalIgnoreCase));

        _services = new AppServices();
        var mainVm = new MainWindowViewModel(_services, openSetup);
        var window = new MainWindow(mainVm);
        MainWindow = window;
        window.Show();
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        if (_services is not null)
        {
            await _services.VmMonitor.DisposeAsync();
        }
        base.OnExit(e);
    }
}
