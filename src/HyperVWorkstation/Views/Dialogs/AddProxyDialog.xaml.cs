using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HyperVWorkstation.Models;
using HyperVWorkstation.Services;
using Wpf.Ui.Controls;

namespace HyperVWorkstation.Views.Dialogs;

public partial class AddProxyDialog : FluentWindow
{
    private readonly AppServices _services;
    private CancellationTokenSource? _testCts;

    public ProxyProfile? CreatedProfile { get; private set; }

    public AddProxyDialog(AppServices services)
    {
        InitializeComponent();
        _services = services;
        Closed += (_, _) =>
        {
            _testCts?.Cancel();
            _testCts?.Dispose();
        };
    }

    private void ApplyQuickParse(string raw)
    {
        var parsed = ProxyQuickParser.TryParse(raw);
        if (parsed is null) return;

        TxtServer.Text = parsed.Server;
        TxtPort.Text = parsed.Port.ToString();
        TxtUser.Text = parsed.Username;
        TxtPass.Text = parsed.Password;

        if (string.IsNullOrWhiteSpace(TxtName.Text) || TxtName.Text.Trim() == "Новый SOCKS5")
        {
            TxtName.Text = parsed.SuggestedName;
        }

        var authInfo = string.IsNullOrWhiteSpace(parsed.Username) ? "Без авторизации" : $"Пользователь: {parsed.Username}";
        SetStatus($"Распознано: {parsed.Server}:{parsed.Port} ({authInfo})", Color.FromRgb(74, 222, 128));
    }

    private void TxtQuickInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        ApplyQuickParse(TxtQuickInput.Text);
    }

    private void BtnPaste_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var clip = Clipboard.GetText();
            if (!string.IsNullOrWhiteSpace(clip))
            {
                TxtQuickInput.Text = clip.Trim();
                ApplyQuickParse(clip);
            }
        }
        catch (Exception ex)
        {
            SetStatus($"Буфер обмена недоступен: {ex.Message}", Color.FromRgb(245, 158, 11));
        }
    }

    private async void BtnTest_Click(object sender, RoutedEventArgs e)
    {
        var server = TxtServer.Text.Trim();
        if (string.IsNullOrWhiteSpace(server))
        {
            SetStatus("Укажите IP адрес или хост сервера!", Color.FromRgb(245, 158, 11));
            return;
        }

        if (!int.TryParse(TxtPort.Text.Trim(), out var port) || port is <= 0 or > 65535)
        {
            port = 1080;
        }

        _testCts?.Cancel();
        _testCts?.Dispose();
        _testCts = new CancellationTokenSource();

        BtnTest.IsEnabled = false;
        TestRing.Visibility = Visibility.Visible;
        SetStatus($"Проверка подключения к {server}:{port}...", Color.FromRgb(56, 189, 248));

        try
        {
            var res = await _services.ProxyTest.TestEndpointAsync(
                server, port, TxtUser.Text.Trim(), TxtPass.Text.Trim(),
                timeoutSeconds: 5,
                cancellationToken: _testCts.Token);

            if (res.Success)
            {
                var geo = !string.IsNullOrWhiteSpace(res.Country) ? $" ({res.Country}, {res.City})" : string.Empty;
                SetStatus($"Успешно! Exit IP: {res.ExitIp}{geo}, Пинг: {res.LatencyMs} мс", Color.FromRgb(74, 222, 128));
            }
            else
            {
                SetStatus($"Ошибка подключения: {res.Error}", Color.FromRgb(248, 113, 113));
            }
        }
        finally
        {
            TestRing.Visibility = Visibility.Collapsed;
            BtnTest.IsEnabled = true;
        }
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        var server = TxtServer.Text.Trim();
        if (string.IsNullOrWhiteSpace(server))
        {
            SetStatus("Укажите IP адрес или хост сервера!", Color.FromRgb(245, 158, 11));
            return;
        }

        if (!int.TryParse(TxtPort.Text.Trim(), out var port) || port is <= 0 or > 65535)
        {
            SetStatus("Укажите корректный порт (1–65535).", Color.FromRgb(245, 158, 11));
            return;
        }

        CreatedProfile = _services.ProxyConfig.AddProfile(
            name: TxtName.Text.Trim(),
            server: server,
            port: port,
            username: TxtUser.Text.Trim(),
            password: TxtPass.Text.Trim());

        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void SetStatus(string text, Color color)
    {
        TxtStatus.Text = text;
        TxtStatus.Foreground = new SolidColorBrush(color);
    }
}
