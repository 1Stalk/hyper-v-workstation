using System.Windows;
using System.Windows.Media;
using HyperVWorkstation.Services;
using Wpf.Ui.Controls;

namespace HyperVWorkstation.Views.Dialogs;

public partial class CloneVmDialog : FluentWindow
{
    public string VmName { get; private set; } = string.Empty;
    public string GuestIp { get; private set; } = string.Empty;
    public bool SkipSunshine { get; private set; }

    public CloneVmDialog(string defaultName, string defaultIp, bool defaultSkipSunshine)
    {
        InitializeComponent();
        TxtName.Text = defaultName;
        TxtIp.Text = defaultIp;
        ChkSkipSunshine.IsChecked = defaultSkipSunshine;

        Loaded += (_, _) =>
        {
            TxtName.Focus();
            TxtName.SelectAll();
        };
    }

    private void BtnClone_Click(object sender, RoutedEventArgs e)
    {
        var name = TxtName.Text.Trim();
        var ip = TxtIp.Text.Trim();

        var (nameOk, nameErr) = ProxyQuickParser.ValidateVmName(name);
        if (!nameOk)
        {
            TxtStatus.Text = nameErr;
            TxtStatus.Foreground = new SolidColorBrush(Color.FromRgb(239, 68, 68));
            return;
        }

        var (ipOk, ipErr) = ProxyQuickParser.ValidateNatIp(ip);
        if (!ipOk)
        {
            TxtStatus.Text = ipErr;
            TxtStatus.Foreground = new SolidColorBrush(Color.FromRgb(239, 68, 68));
            return;
        }

        VmName = name;
        GuestIp = ip;
        SkipSunshine = ChkSkipSunshine.IsChecked == true;
        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
