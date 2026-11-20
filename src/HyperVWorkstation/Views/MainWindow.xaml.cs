using System.Windows;
using HyperVWorkstation.ViewModels;
using Wpf.Ui;
using Wpf.Ui.Controls;

namespace HyperVWorkstation.Views;

public partial class MainWindow : FluentWindow
{
    private readonly MainWindowViewModel _viewModel;
    private readonly ISnackbarService _snackbarService;

    public MainWindow(MainWindowViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;

        _snackbarService = new SnackbarService();
        _snackbarService.SetSnackbarPresenter(RootSnackbarPresenter);

        _viewModel.ConsoleVm.ToastRequested += ShowToast;
        _viewModel.SetupVm.ToastRequested += ShowToast;

        ConsoleViewControl.Configure(_viewModel.ConsoleVm, _viewModel.Services, this);
        SetupViewControl.Configure(_viewModel.SetupVm, this);

        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        await _viewModel.ConsoleVm.InitializeAsync();
        if (_viewModel.IsSetupTabActive)
        {
            await _viewModel.SetupVm.InitializeOnceAsync();
        }
    }

    private void ShowToast(string title, string message, bool isError)
    {
        _snackbarService.Show(
            title,
            message,
            isError ? ControlAppearance.Danger : ControlAppearance.Success,
            new SymbolIcon(isError ? SymbolRegular.ErrorCircle24 : SymbolRegular.CheckmarkCircle24),
            TimeSpan.FromSeconds(isError ? 5 : 3));
    }
}
