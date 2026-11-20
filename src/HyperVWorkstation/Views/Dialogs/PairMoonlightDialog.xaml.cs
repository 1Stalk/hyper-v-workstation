using System.Windows;
using Wpf.Ui.Controls;

namespace HyperVWorkstation.Views.Dialogs;

public partial class PairMoonlightDialog : FluentWindow
{
    public string? PinResult { get; private set; }

    public PairMoonlightDialog(string vmName, string vmIp)
    {
        InitializeComponent();
        TxtHeader.Text = $"Связывание с {vmName} ({vmIp})";
        Loaded += (_, _) =>
        {
            TxtPin.Focus();
            TxtPin.SelectAll();
        };
    }

    private void BtnPair_Click(object sender, RoutedEventArgs e)
    {
        var pin = TxtPin.Text.Trim();
        if (string.IsNullOrWhiteSpace(pin)) return;

        PinResult = pin;
        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
