using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using HyperVWorkstation.Models;
using HyperVWorkstation.Services;
using HyperVWorkstation.ViewModels;
using Wpf.Ui.Controls;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace HyperVWorkstation.Views.Dialogs;

public sealed partial class ProxyCardItem : ObservableObject
{
    public ProxyProfile Profile { get; }
    public IReadOnlyList<string> ActiveVms { get; }

    public bool IsActive => ActiveVms.Count > 0;
    public string CardBgHex => IsActive ? "#16241C" : "#1C1C21";
    public string CardBorderHex => IsActive ? "#059669" : "#2D2D35";
    public string BadgeBgHex => IsActive ? "#064E3B" : "#27272A";
    public string BadgeFgHex => IsActive ? "#34D399" : "#71717A";
    public string BadgeText => IsActive ? $"АКТИВЕН: {string.Join(", ", ActiveVms)}" : "Не привязан";

    public string Subtitle
    {
        get
        {
            var auth = string.IsNullOrWhiteSpace(Profile.Username) ? "Без авторизации" : $"Пользователь: {Profile.Username}";
            var geo = !string.IsNullOrWhiteSpace(Profile.Country) && Profile.Country != "Custom"
                ? $" • {Profile.Country} {Profile.City}"
                : string.Empty;
            return $"{Profile.Server}:{Profile.Port} • {auth}{geo}";
        }
    }

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private string _statusColorHex = "#38BDF8";

    public bool HasStatus => !string.IsNullOrWhiteSpace(StatusText);

    public ProxyCardItem(ProxyProfile profile, IReadOnlyList<string> activeVms)
    {
        Profile = profile;
        ActiveVms = activeVms;
    }
}

public partial class ProxyListDialog : FluentWindow
{
    private readonly VmConsoleViewModel _consoleVm;
    private readonly AppServices _services;
    private readonly ObservableCollection<ProxyCardItem> _items = new();
    private readonly CancellationTokenSource _dialogCts = new();

    public ProxyListDialog(VmConsoleViewModel consoleVm, AppServices services)
    {
        InitializeComponent();
        _consoleVm = consoleVm;
        _services = services;
        ListCards.ItemsSource = _items;

        Closed += (_, _) =>
        {
            _dialogCts.Cancel();
            _dialogCts.Dispose();
        };

        ReloadCards();
    }

    private void ReloadCards()
    {
        _items.Clear();
        var cfg = _services.ProxyConfig.LoadConfig();

        foreach (var p in cfg.Profiles)
        {
            var activeVms = cfg.Assignments
                .Where(kv => kv.Value.Enabled && string.Equals(kv.Value.ProfileId, p.Id, StringComparison.OrdinalIgnoreCase))
                .Select(kv => kv.Key)
                .ToList();

            _items.Add(new ProxyCardItem(p, activeVms));
        }

        TxtEmpty.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void BtnCardTest_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ProxyCardItem card } || card.IsBusy) return;

        card.IsBusy = true;
        card.StatusColorHex = "#38BDF8";
        card.StatusText = $"Проверка {card.Profile.Server}:{card.Profile.Port}...";

        try
        {
            var res = await _services.ProxyTest.TestEndpointAsync(
                card.Profile.Server,
                card.Profile.Port,
                card.Profile.Username,
                card.Profile.Password,
                timeoutSeconds: 5,
                cancellationToken: _dialogCts.Token);

            if (res.Success)
            {
                var geo = !string.IsNullOrWhiteSpace(res.Country) ? $" ({res.Country}, {res.City})" : string.Empty;
                card.StatusColorHex = "#4ADE80";
                card.StatusText = $"OK! IP: {res.ExitIp}{geo}, Пинг: {res.LatencyMs} мс";
            }
            else
            {
                card.StatusColorHex = "#F87171";
                card.StatusText = $"Ошибка: {res.Error}";
            }
        }
        finally
        {
            card.IsBusy = false;
        }
    }

    private async void BtnCardDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ProxyCardItem card } || card.IsBusy) return;

        var msg = card.IsActive
            ? $"Прокси '{card.Profile.Name}' в данный момент АКТИВЕН для: {string.Join(", ", card.ActiveVms)}!\n\nПри удалении прокси будет отключен, а VM переведена на прямое подключение (Kill-Switch будет снят).\n\nУдалить этот прокси?"
            : $"Удалить профиль прокси '{card.Profile.Name}' ({card.Profile.Server}:{card.Profile.Port})?";

        var ans = MessageBox.Show(this, msg, "Удаление прокси", MessageBoxButton.YesNo,
            card.IsActive ? MessageBoxImage.Warning : MessageBoxImage.Question);
        if (ans != MessageBoxResult.Yes) return;

        card.IsBusy = true;
        card.StatusColorHex = "#38BDF8";
        card.StatusText = "Удаление профиля и обновление маршрутов...";

        try
        {
            await _consoleVm.DeleteProxyProfileAsync(card.Profile);
            ReloadCards();
        }
        catch (Exception ex)
        {
            card.StatusColorHex = "#F87171";
            card.StatusText = $"Ошибка удаления: {ex.Message}";
            card.IsBusy = false;
        }
    }

    private void BtnAdd_Click(object sender, RoutedEventArgs e)
    {
        var addDlg = new AddProxyDialog(_services) { Owner = this };
        if (addDlg.ShowDialog() == true && addDlg.CreatedProfile is not null)
        {
            _consoleVm.ReloadProxyProfilesFromConfig(addDlg.CreatedProfile.Id);
            _consoleVm.AppendLog($"Профиль '{addDlg.CreatedProfile.Name}' ({addDlg.CreatedProfile.Server}:{addDlg.CreatedProfile.Port}) успешно добавлен!");
            ReloadCards();
        }
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
