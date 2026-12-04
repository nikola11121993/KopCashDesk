using KopCashDesk.Core;
using KopCashDesk.Data;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace KopCashDesk.Desktop;

public sealed class FirstOfdSettingsWindow : Window
{
    private readonly Database _database;
    private readonly string _dataDirectory;
    private readonly FirstOfdCredentialStore _secrets;
    private readonly IReadOnlyList<Organization> _organizations;
    private readonly ComboBox _organization = new();
    private readonly TextBox _name = new();
    private readonly TextBox _baseUrl = new();
    private readonly TextBox _organizationKey = new();
    private readonly PasswordBox _apiKey = new();
    private readonly DatePicker _from = new();
    private readonly DatePicker _to = new();
    private readonly CheckBox _enabled = new() { Content = "Включить подключение", IsChecked = true };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DimGray, Margin = new Thickness(0, 10, 0, 0) };
    private IntegrationProfile? _current;
    public bool Changed { get; private set; }

    public FirstOfdSettingsWindow(Window owner, Database database, string dataDirectory,
        IReadOnlyList<Organization> organizations, Guid? selectedOrganizationId, IntegrationProfile? selected = null)
    {
        Owner = owner;
        Title = "Первый ОФД — подключение касс";
        Width = 700; Height = 760; MinWidth = 560; MinHeight = 620;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brushes.White;
        _database = database;
        _dataDirectory = dataDirectory;
        _secrets = new FirstOfdCredentialStore(dataDirectory);
        _organizations = organizations;
        _current = selected;

        _organization.ItemsSource = organizations;
        _organization.DisplayMemberPath = "Name";
        _organization.SelectedItem = organizations.FirstOrDefault(x => x.Id == selected?.OrganizationId)
            ?? organizations.FirstOrDefault(x => x.Id == selectedOrganizationId) ?? organizations.FirstOrDefault();
        _organization.SelectionChanged += (_, _) => FillOrganizationKeyIfEmpty();
        _name.Text = selected?.Name ?? "Первый ОФД";
        _baseUrl.Text = "https://universal-api.1-ofd.ru";
        _from.SelectedDate = DateTime.Today.AddDays(-7);
        _to.SelectedDate = DateTime.Today;
        _apiKey.ToolTip = "API-ключ для Universal API Первого ОФД. Токен интеграции с 1С сюда не подходит.";
        _apiKey.ContextMenu = new ContextMenu();
        var paste = new MenuItem { Header = "Вставить" }; paste.Click += (_, _) => _apiKey.Paste();
        var clear = new MenuItem { Header = "Очистить" }; clear.Click += (_, _) => _apiKey.Clear();
        _apiKey.ContextMenu.Items.Add(paste); _apiKey.ContextMenu.Items.Add(clear);

        if (selected is not null)
        {
            try
            {
                var settings = FirstOfdConnectionSettings.FromJson(selected.SettingsJson);
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) _baseUrl.Text = settings.BaseUrl;
                _organizationKey.Text = settings.OrganizationKey;
                _enabled.IsChecked = selected.Enabled;
                _status.Text = _secrets.HasCredentials(selected.Id) ? "API-ключ сохранён в защищённом хранилище Windows." : "API-ключ ещё не сохранён.";
            }
            catch (JsonException)
            {
                _status.Text = "Параметры подключения повреждены. Укажите адрес API и ключ организации заново.";
            }
        }
        FillOrganizationKeyIfEmpty();

        BuildLayout();
    }

    private void BuildLayout()
    {
        var root = new DockPanel { Margin = new Thickness(22, 18, 22, 18) };
        var footer = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var save = new Button { Content = "Сохранить", MinWidth = 105, Margin = new Thickness(4) };
        var check = new Button { Content = "Проверить API", MinWidth = 115, Margin = new Thickness(4) };
        var import = new Button { Content = "Импортировать чеки", MinWidth = 145, Margin = new Thickness(4) };
        var close = new Button { Content = "Закрыть", MinWidth = 90, Margin = new Thickness(4) };
        save.Click += (_, _) => SaveProfile();
        check.Click += async (_, _) => await CheckConnectionAsync();
        import.Click += async (_, _) => await ImportAsync();
        close.Click += (_, _) => Close();
        footer.Children.Add(save); footer.Children.Add(check); footer.Children.Add(import); footer.Children.Add(close);
        DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);

        var form = new StackPanel();
        form.Children.Add(new TextBlock { Text = "Кассы Первого ОФД", FontSize = 23, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12) });
        AddField(form, "Организация в КопКассе", _organization);
        AddField(form, "Название подключения", _name);
        AddField(form, "Адрес Universal API (из доступа ОФД)", _baseUrl);
        AddField(form, "Ключ организации для API (ИНН или ИНН.КПП)", _organizationKey);
        AddField(form, "API-ключ Первого ОФД", _apiKey);
        form.Children.Add(new TextBlock
        {
            Text = "На странице «1С-чеки ОФД» показан отдельный токен 1С. Для этого подключения нужен API-ключ Universal API Первого ОФД. Ключ хранится в DPAPI под вашей учётной записью Windows; в базу и журнал он не записывается.",
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Brushes.DimGray, Margin = new Thickness(2, 4, 2, 12)
        });
        var period = new StackPanel { Orientation = Orientation.Horizontal };
        period.Children.Add(new TextBlock { Text = "С даты", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0) });
        period.Children.Add(_from);
        period.Children.Add(new TextBlock { Text = "По дату", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 7, 0) });
        period.Children.Add(_to);
        form.Children.Add(new TextBlock { Text = "Период для загрузки чеков", FontWeight = FontWeights.Medium, Margin = new Thickness(2, 8, 2, 4) });
        form.Children.Add(period);
        form.Children.Add(_enabled);
        form.Children.Add(_status);
        root.Children.Add(new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;
    }

    private static void AddField(Panel panel, string label, Control control)
    {
        panel.Children.Add(new TextBlock { Text = label, FontWeight = FontWeights.Medium, Margin = new Thickness(2, 8, 2, 4) });
        control.HorizontalAlignment = HorizontalAlignment.Stretch;
        panel.Children.Add(control);
    }

    private void FillOrganizationKeyIfEmpty()
    {
        if (!string.IsNullOrWhiteSpace(_organizationKey.Text)) return;
        if (_organization.SelectedItem is Organization organization) _organizationKey.Text = organization.TaxId;
    }

    private IntegrationProfile? SaveProfile()
    {
        if (_organization.SelectedItem is not Organization organization || string.IsNullOrWhiteSpace(_name.Text))
        {
            MessageBox.Show(this, "Выберите организацию и укажите название подключения.", "Проверка", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
        if (!FirstOfdConnectionSettings.TryNormalizeBaseUrl(_baseUrl.Text, out _))
        {
            MessageBox.Show(this, "Адрес должен быть HTTPS-адресом домена Первого ОФД (.1-ofd.ru).", "Проверка", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
        if (string.IsNullOrWhiteSpace(_organizationKey.Text))
        {
            MessageBox.Show(this, "Укажите ключ организации для API: ИНН или ИНН.КПП.", "Проверка", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }

        var key = _apiKey.Password;
        if (string.IsNullOrWhiteSpace(key) && (_current is null || !_secrets.HasCredentials(_current.Id)))
        {
            MessageBox.Show(this, "Укажите API-ключ Первого ОФД. Токен со страницы интеграции 1С не используется.", "Проверка", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }

        var profile = new IntegrationProfile(_current?.Id ?? Guid.NewGuid(), organization.Id, IntegrationKind.FirstOfd,
            _name.Text.Trim(), JsonSerializer.Serialize(new FirstOfdConnectionSettings(_baseUrl.Text.Trim().TrimEnd('/'), _organizationKey.Text.Trim())), _enabled.IsChecked == true);
        try
        {
            if (!string.IsNullOrWhiteSpace(key)) _secrets.Save(profile.Id, new FirstOfdCredentials(key));
            _database.Save(profile);
            _database.Audit("integration.firstofd.save", profile.Id.ToString());
            _current = profile;
            _apiKey.Clear();
            Changed = true;
            _status.Text = "Параметры сохранены. API-ключ хранится отдельно от базы.";
            return profile;
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            MessageBox.Show(this, "Не удалось сохранить подключение. Проверьте права на папку данных и хранилище Windows.", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
            return null;
        }
    }

    private async Task CheckConnectionAsync()
    {
        var profile = SaveProfile();
        if (profile is null) return;
        _status.Text = "Проверяю API и доступ к списку касс…";
        try
        {
            var credentials = _secrets.Load(profile.Id) ?? throw new InvalidDataException("API-ключ не найден.");
            var settings = FirstOfdConnectionSettings.FromJson(profile.SettingsJson);
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            await new FirstOfdApiClient(http, settings.BaseUrl, credentials.ApiKey).CheckAsync(settings.OrganizationKey);
            _status.Text = "Связь с Первым ОФД подтверждена; API вернул список касс.";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or InvalidDataException or ArgumentException or JsonException or CryptographicException or UnauthorizedAccessException)
        {
            _status.Text = ex is HttpRequestException { StatusCode: not null } httpError
                ? $"ОФД отклонил запрос (HTTP {(int)httpError.StatusCode}). Проверьте API-ключ, ключ организации и разрешения API."
                : "Не удалось проверить соединение. Проверьте адрес API, ключ и доступ к сети.";
        }
    }

    private async Task ImportAsync()
    {
        if (_from.SelectedDate is not DateTime start || _to.SelectedDate is not DateTime end || end.Date < start.Date)
        {
            MessageBox.Show(this, "Укажите корректные даты периода.", "Период импорта", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var profile = SaveProfile();
        if (profile is null) return;
        var from = DateOnly.FromDateTime(start.Date);
        var to = DateOnly.FromDateTime(end.Date);
        if (MessageBox.Show(this, $"Загрузить документы касс Первого ОФД за период {from:dd.MM.yyyy}–{to:dd.MM.yyyy}? Повторная загрузка тех же чеков не создаст дубликаты.",
                "Импорт чеков ОФД", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        if (_organization.SelectedItem is not Organization organization) return;
        _status.Text = "Получаю кассы и загружаю фискальные документы…";
        IsEnabled = false;
        try
        {
            var credentials = _secrets.Load(profile.Id) ?? throw new InvalidDataException("API-ключ не найден.");
            var settings = FirstOfdConnectionSettings.FromJson(profile.SettingsJson);
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
            var api = new FirstOfdApiClient(http, settings.BaseUrl, credentials.ApiKey);
            var summary = await new FirstOfdApiImporter(_database).ImportAsync(api, organization, settings.OrganizationKey, from, to);
            _status.Text = summary.ToDisplayText();
            MessageBox.Show(this, summary.ToDisplayText(), "Импорт Первого ОФД", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or InvalidDataException or ArgumentException or JsonException or CryptographicException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            _status.Text = ex is HttpRequestException { StatusCode: not null } httpError
                ? $"Импорт остановлен: Первый ОФД вернул HTTP {(int)httpError.StatusCode}. Проверьте ключ и разрешения."
                : "Импорт остановлен из-за ошибки соединения или данных. Проверьте период, API-ключ и подключение.";
            MessageBox.Show(this, _status.Text, "Импорт Первого ОФД", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { IsEnabled = true; }
    }
}
