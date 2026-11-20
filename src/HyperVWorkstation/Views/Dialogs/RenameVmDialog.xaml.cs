using System.Windows;
using System.Windows.Media;
using HyperVWorkstation.Services;
using Wpf.Ui.Controls;

namespace HyperVWorkstation.Views.Dialogs;

public partial class RenameVmDialog : FluentWindow
{
    private readonly string _currentName;
    private readonly HashSet<string> _existingNames;

    public string? NewVmName { get; private set; }

    public RenameVmDialog(string currentName, IEnumerable<string> existingNames)
    {
        InitializeComponent();
        _currentName = currentName;
        _existingNames = new HashSet<string>(existingNames, StringComparer.OrdinalIgnoreCase);

        TxtCurrentName.Text = $"Текущее имя: {currentName}";
        TxtNewName.Text = currentName;

        Loaded += (_, _) =>
        {
            TxtNewName.Focus();
            TxtNewName.SelectAll();
        };
    }

    private void BtnRename_Click(object sender, RoutedEventArgs e)
    {
        var candidate = TxtNewName.Text.Trim();
        var (isValid, err) = ProxyQuickParser.ValidateVmName(candidate);
        if (!isValid)
        {
            TxtStatus.Text = err;
            TxtStatus.Foreground = new SolidColorBrush(Color.FromRgb(239, 68, 68));
            return;
        }

        if (!string.Equals(candidate, _currentName, StringComparison.OrdinalIgnoreCase) && _existingNames.Contains(candidate))
        {
            TxtStatus.Text = $"ВМ с именем '{candidate}' уже существует.";
            TxtStatus.Foreground = new SolidColorBrush(Color.FromRgb(239, 68, 68));
            return;
        }

        NewVmName = candidate;
        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
