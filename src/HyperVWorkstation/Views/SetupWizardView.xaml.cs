using System.IO;
using System.Windows;
using System.Windows.Controls;
using HyperVWorkstation.ViewModels;
using Microsoft.Win32;

namespace HyperVWorkstation.Views;

public partial class SetupWizardView : UserControl
{
    private Window? _ownerWindow;

    public SetupWizardView()
    {
        InitializeComponent();
    }

    public void Configure(Window ownerWindow)
    {
        _ownerWindow = ownerWindow;

        if (DataContext is not SetupWizardViewModel vm) return;

        vm.ConfirmYesNo = (msg, title) =>
            MessageBox.Show(_ownerWindow, msg, title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

        vm.ConfirmYesNoCancel = (msg, title) =>
            MessageBox.Show(_ownerWindow, msg, title, MessageBoxButton.YesNoCancel, MessageBoxImage.Question);

        vm.BrowseFolder = currentPath =>
        {
            var dlg = new OpenFolderDialog
            {
                Title = "Выберите папку для хранения VHDX дисков"
            };
            if (!string.IsNullOrWhiteSpace(currentPath) && Directory.Exists(currentPath))
            {
                dlg.InitialDirectory = currentPath;
            }
            return dlg.ShowDialog(_ownerWindow) == true ? dlg.FolderName : null;
        };
    }

    private void TxtSetupLog_TextChanged(object sender, TextChangedEventArgs e)
    {
        TxtSetupLog.ScrollToEnd();
    }
}
