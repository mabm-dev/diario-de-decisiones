using System.Windows;
using DiarioDeDecisiones.Models;
using DiarioDeDecisiones.Services;

namespace DiarioDeDecisiones.Dialogs;

public partial class SettingsWindow : Window
{
    private readonly AppSettings _settings;
    private readonly ServerSyncClient _serverClient;

    public SettingsWindow(AppSettings settings, ServerSyncClient serverClient, string settingsPath)
    {
        InitializeComponent();
        _settings = settings;
        _serverClient = serverClient;

        LocalModeRadio.IsChecked = settings.StorageMode != "RemoteServer";
        ServerModeRadio.IsChecked = settings.StorageMode == "RemoteServer";

        ServerUrlBox.Text = settings.ServerUrl;
        ServerUserBox.Text = string.IsNullOrWhiteSpace(settings.ServerUser) ? "admin" : settings.ServerUser;
        ServerPasswordBox.Password = DpapiHelper.Unprotect(settings.ServerPasswordProtected);

        GitHubTokenBox.Password = DpapiHelper.Unprotect(settings.GitHubTokenProtected);
        WatchedReposBox.Text = string.Join(Environment.NewLine, settings.WatchedRepos ?? new List<string>());
        WatchedLimitBox.Text = Math.Clamp(settings.WatchedReposLimit <= 0 ? 5 : settings.WatchedReposLimit, 1, 20).ToString();
        ToretoUrlBox.Text = settings.ToretoUrl;
        ToretoTokenBox.Password = DpapiHelper.Unprotect(settings.ToretoTokenProtected);
        OpenAiKeyBox.Password = DpapiHelper.Unprotect(settings.OpenAiApiKeyProtected);
        OpenAiModelBox.Text = string.IsNullOrWhiteSpace(settings.OpenAiModel) ? "gpt-4.1-mini" : settings.OpenAiModel;
        OpenAiBaseUrlBox.Text = string.IsNullOrWhiteSpace(settings.OpenAiBaseUrl)
            ? "https://api.openai.com/v1"
            : settings.OpenAiBaseUrl;

        SettingsPathHint.Text = $"Archivo de ajustes (tokens cifrados con DPAPI): {settingsPath}";
        UpdateServerPanelState();
    }

    private void ModeChanged(object sender, RoutedEventArgs e)
    {
        UpdateServerPanelState();
    }

    private void UpdateServerPanelState()
    {
        if (ServerPanel != null)
            ServerPanel.Opacity = ServerModeRadio.IsChecked == true ? 1.0 : 0.65;
    }

    private async void TestServerButton_Click(object sender, RoutedEventArgs e)
    {
        TestServerButton.IsEnabled = false;
        ServerTestStatus.Text = "Comprobando /health…";
        try
        {
            var ok = await _serverClient.CheckHealthAsync(ServerUrlBox.Text);
            ServerTestStatus.Text = ok
                ? "Conexión OK (/health respondió ok)."
                : "El servidor respondió, pero /health no devolvió ok.";
        }
        catch (Exception ex)
        {
            ServerTestStatus.Text = ex.Message;
        }
        finally
        {
            TestServerButton.IsEnabled = true;
        }
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var remote = ServerModeRadio.IsChecked == true;
        if (remote && string.IsNullOrWhiteSpace(ServerUrlBox.Text))
        {
            MessageBox.Show(this, "Introduce la URL del servidor antes de guardar.", "Ajustes", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _settings.StorageMode = remote ? "RemoteServer" : "LocalFile";
        _settings.ServerUrl = ServerUrlBox.Text.Trim();
        _settings.ServerUser = string.IsNullOrWhiteSpace(ServerUserBox.Text) ? "admin" : ServerUserBox.Text.Trim();
        _settings.ServerPasswordProtected = DpapiHelper.Protect(ServerPasswordBox.Password);
        _settings.GitHubTokenProtected = DpapiHelper.Protect(GitHubTokenBox.Password.Trim());
        _settings.WatchedRepos = WatchedReposBox.Text
            .Split(new[] { '\r', '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(r => r.Trim())
            .Where(r => r.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        _settings.WatchedReposLimit = int.TryParse(WatchedLimitBox.Text.Trim(), out var lim)
            ? Math.Clamp(lim, 1, 20)
            : 5;
        _settings.ToretoUrl = ToretoUrlBox.Text.Trim();
        _settings.ToretoTokenProtected = DpapiHelper.Protect(ToretoTokenBox.Password.Trim());
        _settings.OpenAiApiKeyProtected = DpapiHelper.Protect(OpenAiKeyBox.Password.Trim());
        _settings.OpenAiModel = string.IsNullOrWhiteSpace(OpenAiModelBox.Text) ? "gpt-4.1-mini" : OpenAiModelBox.Text.Trim();
        _settings.OpenAiBaseUrl = string.IsNullOrWhiteSpace(OpenAiBaseUrlBox.Text)
            ? "https://api.openai.com/v1"
            : OpenAiBaseUrlBox.Text.Trim();

        DialogResult = true;
    }
}
