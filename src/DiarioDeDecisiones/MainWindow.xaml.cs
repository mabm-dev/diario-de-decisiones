using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using DiarioDeDecisiones.Dialogs;
using DiarioDeDecisiones.Models;
using DiarioDeDecisiones.Services;
using Microsoft.Win32;

namespace DiarioDeDecisiones;

public partial class MainWindow : Window
{
    private readonly SettingsStore _settingsStore = new();
    private readonly GitHubImportService _gitHub = new();
    private readonly AiConsultationService _ai = new();
    private readonly ServerSyncClient _server = new();

    private AppSettings _settings = new();
    private List<DecisionCard> _cards = new();
    private DecisionCard? _selectedCard;
    private List<string> _editingEvidence = new();
    private string _currentFilePath = "";
    private bool _suppressFilters;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += MainWindow_Loaded;
    }

    private bool IsServerMode => _settings.StorageMode == "RemoteServer";

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        _settings = _settingsStore.Load();
        ApplyCliArgs();
        await InitializeDataSourceAsync();
    }

    private void ApplyCliArgs()
    {
        var args = Environment.GetCommandLineArgs();
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] == "--url" && i + 1 < args.Length)
            {
                _settings.ServerUrl = args[++i].Trim();
                _settings.StorageMode = "RemoteServer";
            }
            else if (args[i] == "--file" && i + 1 < args.Length)
            {
                _settings.LastJournalPath = Path.GetFullPath(args[++i]);
                _settings.StorageMode = "LocalFile";
            }
        }
    }

    private async Task InitializeDataSourceAsync()
    {
        UpdateModeBadge();
        if (IsServerMode)
        {
            await ReloadFromServerAsync();
        }
        else
        {
            _currentFilePath = !string.IsNullOrWhiteSpace(_settings.LastJournalPath)
                ? _settings.LastJournalPath
                : _settingsStore.DefaultJournalPath;

            if (File.Exists(_currentFilePath))
            {
                try
                {
                    _cards = JournalStore.LoadFromFile(_currentFilePath);
                    _settingsStore.RecordRecent(_settings, _currentFilePath);
                    SetStatus($"Diario cargado: {_currentFilePath} ({_cards.Count} fichas).");
                }
                catch (Exception ex)
                {
                    _cards = new List<DecisionCard>();
                    SetStatus($"No se pudo abrir {_currentFilePath}: {ex.Message}");
                }
            }
            else
            {
                _cards = new List<DecisionCard>();
                SetStatus($"Diario nuevo listo ({Path.GetFileName(_currentFilePath)}). Importa una URL o carga la demo.");
            }
            UpdateModeBadge();
            RefreshCardList(_cards.FirstOrDefault()?.Id);
        }
    }

    private void UpdateModeBadge()
    {
        if (IsServerMode)
        {
            ModeBadgeText.Text = $"Servidor: {_settings.ServerUrl}";
            Title = $"Diario de decisiones · Servidor";
        }
        else
        {
            var name = string.IsNullOrWhiteSpace(_currentFilePath)
                ? Path.GetFileName(_settingsStore.DefaultJournalPath)
                : Path.GetFileName(_currentFilePath);
            ModeBadgeText.Text = $"Local: {name}";
            Title = $"Diario de decisiones · {name}";
        }
    }

    private async Task ReloadFromServerAsync(int? selectId = null)
    {
        await RunBusyAsync("Conectando con el servidor…", async () =>
        {
            _cards = await _server.GetCardsAsync(_settings);
            RefreshCardList(selectId ?? _selectedCard?.Id);
            SetStatus($"Sincronizado con el servidor ({_cards.Count} fichas).");
        });
    }

    private void SaveLocalJournalQuietly()
    {
        if (IsServerMode)
            return;
        if (string.IsNullOrWhiteSpace(_currentFilePath))
            _currentFilePath = _settingsStore.DefaultJournalPath;
        JournalStore.SaveToFile(_currentFilePath, _cards);
        _settingsStore.RecordRecent(_settings, _currentFilePath);
        UpdateModeBadge();
    }

    private void RefreshCardList(int? selectCardId = null)
    {
        _suppressFilters = true;
        try
        {
            var previousRepo = (RepoFilterCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";
            var repos = _cards.Select(c => c.RepoLabel).Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(r => r, StringComparer.OrdinalIgnoreCase).ToList();

            RepoFilterCombo.Items.Clear();
            RepoFilterCombo.Items.Add(new ComboBoxItem { Content = "Todos los repos", Tag = "" });
            foreach (var repo in repos)
                RepoFilterCombo.Items.Add(new ComboBoxItem { Content = repo, Tag = repo });

            int repoIndex = 0;
            for (int i = 0; i < RepoFilterCombo.Items.Count; i++)
            {
                if (((ComboBoxItem)RepoFilterCombo.Items[i]).Tag?.ToString() == previousRepo)
                {
                    repoIndex = i;
                    break;
                }
            }
            RepoFilterCombo.SelectedIndex = repoIndex;
        }
        finally
        {
            _suppressFilters = false;
        }

        ApplyFilters(selectCardId);
    }

    private void ApplyFilters(int? selectCardId = null)
    {
        if (_suppressFilters)
            return;

        var search = NormalizeForSearch(SearchBox.Text.Trim());
        var terms = search.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var stage = (StageFilterCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "all";
        var status = (StatusFilterCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";
        var repo = (RepoFilterCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";

        var filtered = _cards.Where(card =>
        {
            if (stage == "draft" && card.Published) return false;
            if (stage == "published" && !card.Published) return false;
            if (!string.IsNullOrEmpty(status) && card.Status != status) return false;
            if (!string.IsNullOrEmpty(repo) && !string.Equals(card.RepoLabel, repo, StringComparison.OrdinalIgnoreCase))
                return false;
            if (terms.Length > 0)
            {
                var haystack = NormalizeForSearch($"{card.Title} {card.Reason} {card.Status} {card.RepoLabel}");
                if (!terms.All(haystack.Contains))
                    return false;
            }
            return true;
        })
        .OrderBy(c => c.Published)
        .ThenByDescending(c => c.UpdatedAt, StringComparer.Ordinal)
        .ThenByDescending(c => c.Id)
        .ToList();

        CardsCountText.Text = filtered.Count == _cards.Count
            ? $"{_cards.Count} fichas"
            : $"{filtered.Count} de {_cards.Count}";

        var targetId = selectCardId ?? _selectedCard?.Id;
        CardsListBox.ItemsSource = filtered;
        var match = targetId.HasValue ? filtered.FirstOrDefault(c => c.Id == targetId.Value) : null;
        if (match != null)
        {
            CardsListBox.SelectedItem = match;
            ShowCardDetails(match);
        }
        else if (filtered.Count > 0)
        {
            CardsListBox.SelectedIndex = 0;
        }
        else
        {
            _selectedCard = null;
            EmptyStatePanel.Visibility = Visibility.Visible;
            DetailScrollViewer.Visibility = Visibility.Collapsed;
        }
    }

    private void FilterChanged(object sender, EventArgs e)
    {
        ApplyFilters();
    }

    private void CardsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CardsListBox.SelectedItem is DecisionCard card)
            ShowCardDetails(card);
    }

    private void ShowCardDetails(DecisionCard card)
    {
        _selectedCard = card;
        _editingEvidence = new List<string>(card.Evidence);

        EmptyStatePanel.Visibility = Visibility.Collapsed;
        DetailScrollViewer.Visibility = Visibility.Visible;

        DetailHeading.Text = card.Published
            ? $"Ficha publicada #{card.Id}"
            : $"Borrador en revisión #{card.Id}";
        DetailUpdatedText.Text = string.IsNullOrWhiteSpace(card.UpdatedAt)
            ? ""
            : $"Actualizada: {card.UpdatedAt.Replace('T', ' ').TrimEnd('Z')} UTC";

        TitleBox.Text = card.Title;
        ReasonBox.Text = card.Reason;
        CardStatusCombo.SelectedIndex = card.Status == "confirmada" ? 0 : 1;

        SaveDraftButton.Visibility = card.Published ? Visibility.Collapsed : Visibility.Visible;
        PublishButton.Content = card.Published ? "Guardar cambios" : "Publicar";
        UnpublishButton.Visibility = card.Published ? Visibility.Visible : Visibility.Collapsed;

        AiPanel.Visibility = card.Source.IsGitHub && !card.Published ? Visibility.Visible : Visibility.Collapsed;
        RefreshThreadButton.Visibility = card.Source.IsGitHub ? Visibility.Visible : Visibility.Collapsed;
        OpenInBrowserButton.Visibility = card.Source.IsGitHub ? Visibility.Visible : Visibility.Collapsed;

        var kindLabel = card.Source.Tipo == "pull_request" ? "PR" : card.Source.Tipo == "issue" ? "Issue" : "Demo";
        ThreadHeaderTitle.Text = $"{card.RepoLabel} · {kindLabel} #{card.Source.Numero} ({card.Source.Mensajes.Count} mensajes)";

        RenderEvidencePanel();
        RenderMessagesPanel(card);
    }

    private void RenderEvidencePanel()
    {
        EvidenceLinksPanel.Children.Clear();
        NoEvidenceText.Visibility = _editingEvidence.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        for (int i = 0; i < _editingEvidence.Count; i++)
        {
            var url = _editingEvidence[i];
            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };

            if (_selectedCard?.Source.IsGitHub == true)
            {
                var removeBtn = new Button
                {
                    Content = "Quitar",
                    Style = (Style)FindResource("SmallSecondaryButton"),
                    Margin = new Thickness(8, 0, 0, 0),
                };
                removeBtn.Click += (_, _) => SetEvidenceUrl(url, false);
                DockPanel.SetDock(removeBtn, Dock.Right);
                row.Children.Add(removeBtn);
            }

            var link = new Hyperlink(new Run($"Fuente {i + 1}: {url}"));
            link.Click += (_, _) => OpenExternalUrl(url);
            var text = new TextBlock(link)
            {
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            row.Children.Add(text);
            EvidenceLinksPanel.Children.Add(row);
        }
    }

    private void RenderMessagesPanel(DecisionCard card)
    {
        MessagesPanel.Children.Clear();
        for (int i = 0; i < card.Source.Mensajes.Count; i++)
        {
            var msg = card.Source.Mensajes[i];
            var msgIndex = i + 1;
            var msgBorder = new Border
            {
                Background = Brushes.White,
                BorderBrush = (Brush)FindResource("BorderBrushSoft"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 6),
            };

            var stack = new StackPanel();
            var header = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };

            if (card.Source.IsGitHub && !string.IsNullOrEmpty(msg.Url))
            {
                var citeCheck = new CheckBox
                {
                    Content = "Citar",
                    IsChecked = _editingEvidence.Contains(msg.Url),
                    Tag = msg.Url,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 12,
                };
                citeCheck.Checked += (_, _) => SetEvidenceUrl(msg.Url, true);
                citeCheck.Unchecked += (_, _) => SetEvidenceUrl(msg.Url, false);
                DockPanel.SetDock(citeCheck, Dock.Right);
                header.Children.Add(citeCheck);
            }

            if (!string.IsNullOrEmpty(msg.Url))
            {
                var link = new Hyperlink(new Run($"#{msgIndex} · {msg.HeaderText}"));
                link.Click += (_, _) => OpenExternalUrl(msg.Url);
                header.Children.Add(new TextBlock(link) { FontWeight = FontWeights.SemiBold, FontSize = 12.5 });
            }
            else
            {
                header.Children.Add(new TextBlock
                {
                    Text = $"#{msgIndex} · {msg.HeaderText}",
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 12.5,
                    Foreground = (Brush)FindResource("InkBrush"),
                });
            }

            stack.Children.Add(header);
            if (!string.IsNullOrWhiteSpace(msg.Text))
            {
                stack.Children.Add(new TextBox
                {
                    Text = msg.Text,
                    IsReadOnly = true,
                    BorderThickness = new Thickness(0),
                    Background = Brushes.Transparent,
                    TextWrapping = TextWrapping.Wrap,
                    Padding = new Thickness(0),
                    FontSize = 12.5,
                    Foreground = (Brush)FindResource("InkBrush"),
                });
            }

            msgBorder.Child = stack;
            MessagesPanel.Children.Add(msgBorder);
        }
    }

    private void SetEvidenceUrl(string url, bool included)
    {
        if (included)
        {
            if (!_editingEvidence.Contains(url))
                _editingEvidence.Add(url);
        }
        else
        {
            _editingEvidence.RemoveAll(u => u == url);
        }
        RenderEvidencePanel();
        SyncMessageCheckboxes();
    }

    private void SyncMessageCheckboxes()
    {
        var set = _editingEvidence.ToHashSet();
        foreach (var child in MessagesPanel.Children)
        {
            if (child is Border b && b.Child is StackPanel sp && sp.Children.Count > 0 && sp.Children[0] is DockPanel dp)
            {
                foreach (var item in dp.Children)
                {
                    if (item is CheckBox cb && cb.Tag is string url)
                    {
                        var shouldBeChecked = set.Contains(url);
                        if (cb.IsChecked != shouldBeChecked)
                            cb.IsChecked = shouldBeChecked;
                    }
                }
            }
        }
    }

    private async Task SaveSelectedCardAsync(bool published, string successMessage)
    {
        if (_selectedCard == null)
            return;

        var title = TitleBox.Text.Trim();
        var reason = ReasonBox.Text.Trim();
        var status = (CardStatusCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "pendiente";

        if (title.Length == 0 || title.Length > 200)
        {
            MessageBox.Show(this, "La decisión debe tener entre 1 y 200 caracteres.", "Validación", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (reason.Length > 4000)
        {
            MessageBox.Show(this, "El motivo no puede superar los 4000 caracteres.", "Validación", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _selectedCard.Title = title;
        _selectedCard.Reason = reason;
        _selectedCard.Status = status;
        _selectedCard.Published = published;
        _selectedCard.Evidence = new List<string>(_editingEvidence.Distinct());
        _selectedCard.UpdatedAt = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");

        var cardId = _selectedCard.Id;
        await RunBusyAsync("Guardando ficha…", async () =>
        {
            if (IsServerMode)
            {
                await _server.SaveCardAsync(_selectedCard, _settings);
                _cards = await _server.GetCardsAsync(_settings);
            }
            else
            {
                SaveLocalJournalQuietly();
            }
            RefreshCardList(cardId);
            SetStatus(successMessage);
        });
    }

    private async void SaveDraftButton_Click(object sender, RoutedEventArgs e)
    {
        await SaveSelectedCardAsync(false, "Borrador guardado.");
    }

    private async void PublishButton_Click(object sender, RoutedEventArgs e)
    {
        await SaveSelectedCardAsync(true, _selectedCard?.Published == true ? "Cambios guardados." : "Ficha publicada.");
    }

    private async void UnpublishButton_Click(object sender, RoutedEventArgs e)
    {
        await SaveSelectedCardAsync(false, "Ficha devuelta a borrador.");
    }

    private async void DeleteCardButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedCard == null)
            return;
        if (MessageBox.Show(this, $"¿Eliminar la ficha «{_selectedCard.Title}»?", "Eliminar ficha",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        var id = _selectedCard.Id;
        await RunBusyAsync("Eliminando ficha…", async () =>
        {
            if (IsServerMode)
            {
                await _server.DeleteCardAsync(id, _settings);
                _cards = await _server.GetCardsAsync(_settings);
            }
            else
            {
                _cards.RemoveAll(c => c.Id == id);
                SaveLocalJournalQuietly();
            }
            _selectedCard = null;
            RefreshCardList();
            SetStatus("Ficha eliminada.");
        });
    }

    private async void GitHubUrlBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await ImportSingleUrlAsync();
        }
    }

    private async void ImportUrlButton_Click(object sender, RoutedEventArgs e)
    {
        await ImportSingleUrlAsync();
    }

    private async Task ImportSingleUrlAsync()
    {
        var url = GitHubUrlBox.Text.Trim();
        if (string.IsNullOrEmpty(url))
            return;

        await RunBusyAsync("Importando conversación de GitHub…", async () =>
        {
            int targetId;
            if (IsServerMode)
            {
                targetId = await _server.ImportThreadAsync(url, _settings);
                _cards = await _server.GetCardsAsync(_settings);
            }
            else
            {
                var token = DpapiHelper.Unprotect(_settings.GitHubTokenProtected);
                var source = await _gitHub.ImportThreadAsync(url, token);
                var card = JournalStore.UpsertGitHubThread(_cards, source);
                targetId = card.Id;
                SaveLocalJournalQuietly();
            }
            GitHubUrlBox.Text = "";
            RefreshCardList(targetId);
            SetStatus("Conversación importada correctamente.");
        });
    }

    private async void ImportRepoButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new RepoImportWindow { Owner = this };
        if (dialog.ShowDialog() != true)
            return;

        await RunBusyAsync($"Consultando {dialog.RepoSpec}…", async () =>
        {
            var token = DpapiHelper.Unprotect(_settings.GitHubTokenProtected);
            var urls = await _gitHub.ListRepoThreadUrlsAsync(
                dialog.RepoSpec, dialog.ThreadState, dialog.LabelFilter, dialog.Limit, token);

            if (urls.Count == 0)
            {
                SetStatus($"No se encontraron hilos en {dialog.RepoSpec} con ese filtro.");
                return;
            }

            int lastId = 0;
            for (int i = 0; i < urls.Count; i++)
            {
                SetStatus($"Importando {i + 1}/{urls.Count}: {urls[i]}");
                if (IsServerMode)
                {
                    lastId = await _server.ImportThreadAsync(urls[i], _settings);
                }
                else
                {
                    var source = await _gitHub.ImportThreadAsync(urls[i], token);
                    lastId = JournalStore.UpsertGitHubThread(_cards, source).Id;
                }
            }

            if (IsServerMode)
                _cards = await _server.GetCardsAsync(_settings);
            else
                SaveLocalJournalQuietly();

            RefreshCardList(lastId > 0 ? lastId : null);
            SetStatus($"Importados/actualizados {urls.Count} hilos de {dialog.RepoSpec}.");
        });
    }

    private async void RefreshThreadButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedCard == null || !_selectedCard.Source.IsGitHub)
            return;

        var id = _selectedCard.Id;
        var url = _selectedCard.Source.Url;
        await RunBusyAsync("Actualizando hilo desde GitHub…", async () =>
        {
            if (IsServerMode)
            {
                await _server.RefreshThreadAsync(id, _settings);
                _cards = await _server.GetCardsAsync(_settings);
            }
            else
            {
                var token = DpapiHelper.Unprotect(_settings.GitHubTokenProtected);
                var updated = await _gitHub.ImportThreadAsync(url, token);
                JournalStore.UpsertGitHubThread(_cards, updated);
                SaveLocalJournalQuietly();
            }
            RefreshCardList(id);
            SetStatus("Hilo actualizado desde GitHub.");
        });
    }

    private void OpenInBrowserButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedCard?.Source.IsGitHub == true)
            OpenExternalUrl(_selectedCard.Source.Url);
    }

    private void CopyAiPromptButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedCard == null || !_selectedCard.Source.IsGitHub)
            return;
        try
        {
            var prompt = AiConsultationService.BuildCopyPastePrompt(_selectedCard.Source);
            Clipboard.SetText(prompt);
            SetStatus("Consulta copiada al portapapeles. Pégala en cualquier sesión de IA y luego usa «Importar respuesta IA…».");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Copiar consulta IA", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ImportAiResponseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedCard == null || !_selectedCard.Source.IsGitHub)
            return;
        var dialog = new TextPasteWindow(_selectedCard.Source) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Proposal != null)
            ApplyProposalToForm(dialog.Proposal, "Respuesta de IA validada y aplicada al formulario. Revisa y guarda.");
    }

    private async void DirectAiButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedCard == null || !_selectedCard.Source.IsGitHub)
            return;

        bool needsGpuConfirm = !string.IsNullOrWhiteSpace(_settings.ToretoUrl);
        if (IsServerMode)
        {
            try
            {
                var cfg = await _server.GetConfigAsync(_settings);
                needsGpuConfirm = cfg.ConfirmModelLoad;
            }
            catch
            {
                needsGpuConfirm = true;
            }
        }

        if (needsGpuConfirm)
        {
            var answer = MessageBox.Show(
                this,
                "Comprueba en el panel que la torre está libre y tiene RAM y VRAM disponibles.\n\n" +
                "¿Autorizas usar la GPU para esta ficha, incluso si hay que cargar el modelo?",
                "Confirmar uso de GPU (Toreto)",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes)
                return;
        }

        var card = _selectedCard;
        await RunBusyAsync("Solicitando propuesta a la IA…", async () =>
        {
            var proposal = IsServerMode
                ? await _server.ProposeCardAsync(card.Id, _settings)
                : await _ai.RequestDirectProposalAsync(card.Source, _settings);
            ApplyProposalToForm(proposal, "Propuesta recibida. Revisa sus citas y guarda o publica.");
        });
    }

    private void ApplyProposalToForm(AiProposal proposal, string statusMessage)
    {
        TitleBox.Text = proposal.Title;
        ReasonBox.Text = proposal.Reason;
        CardStatusCombo.SelectedIndex = proposal.Status == "confirmada" ? 0 : 1;
        _editingEvidence = new List<string>(proposal.Evidence);
        RenderEvidencePanel();
        SyncMessageCheckboxes();
        SetStatus(statusMessage);
    }

    private void OpenJournalButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Abrir diario de decisiones (.json)",
            Filter = "Diario JSON (*.json)|*.json|Todos los archivos (*.*)|*.*",
        };
        if (dialog.ShowDialog(this) != true)
            return;
        OpenLocalJournalFile(dialog.FileName);
    }

    private void OpenLocalJournalFile(string path)
    {
        try
        {
            var loaded = JournalStore.LoadFromFile(path);
            _settings.StorageMode = "LocalFile";
            _currentFilePath = Path.GetFullPath(path);
            _cards = loaded;
            _settingsStore.RecordRecent(_settings, _currentFilePath);
            UpdateModeBadge();
            RefreshCardList(_cards.FirstOrDefault()?.Id);
            SetStatus($"Diario abierto: {_currentFilePath} ({_cards.Count} fichas).");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Abrir diario", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RecentButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        if (_settings.RecentJournals.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "(Sin diarios recientes)", IsEnabled = false });
        }
        else
        {
            foreach (var entry in _settings.RecentJournals)
            {
                var item = new MenuItem
                {
                    Header = $"{Path.GetFileName(entry.Path)} — {entry.Path}",
                    IsEnabled = File.Exists(entry.Path),
                };
                var filePath = entry.Path;
                item.Click += (_, _) => OpenLocalJournalFile(filePath);
                menu.Items.Add(item);
            }
        }
        menu.Items.Add(new Separator());
        var openFolder = new MenuItem { Header = "Abrir carpeta de datos" };
        openFolder.Click += (_, _) =>
        {
            var folder = !string.IsNullOrWhiteSpace(_currentFilePath)
                ? Path.GetDirectoryName(_currentFilePath)
                : Path.GetDirectoryName(_settingsStore.SettingsPath);
            if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder))
                Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        };
        menu.Items.Add(openFolder);
        menu.PlacementTarget = RecentButton;
        menu.IsOpen = true;
    }

    private void SaveAsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Guardar copia del diario (.json)",
            Filter = "Diario JSON (*.json)|*.json",
            FileName = "diario-decisiones.json",
        };
        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            JournalStore.SaveToFile(dialog.FileName, _cards);
            if (!IsServerMode)
            {
                _currentFilePath = Path.GetFullPath(dialog.FileName);
                _settingsStore.RecordRecent(_settings, _currentFilePath);
                UpdateModeBadge();
            }
            SetStatus($"Diario guardado en {dialog.FileName}.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Guardar diario", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void ImportBackupButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Importar y fusionar copia JSON",
            Filter = "Diario JSON (*.json)|*.json|Todos los archivos (*.*)|*.*",
        };
        if (dialog.ShowDialog(this) != true)
            return;

        await RunBusyAsync("Importando copia JSON…", async () =>
        {
            var incoming = JournalStore.LoadFromFile(dialog.FileName);
            int count;
            if (IsServerMode)
            {
                count = await _server.ImportBackupAsync(incoming, _settings);
                _cards = await _server.GetCardsAsync(_settings);
            }
            else
            {
                count = JournalStore.MergeCards(_cards, incoming);
                SaveLocalJournalQuietly();
            }
            RefreshCardList();
            SetStatus($"Se importaron/fusionaron {count} fichas desde {Path.GetFileName(dialog.FileName)}.");
        });
    }

    private void ExportAdrButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedCard == null)
            return;
        var dialog = new SaveFileDialog
        {
            Title = "Exportar ficha como ADR (Markdown)",
            Filter = "Markdown (*.md)|*.md",
            FileName = JournalStore.BuildAdrFileName(_selectedCard),
        };
        if (dialog.ShowDialog(this) != true)
            return;

        File.WriteAllText(dialog.FileName, JournalStore.BuildAdrMarkdown(_selectedCard), Encoding.UTF8);
        SetStatus($"ADR exportado: {dialog.FileName}");
    }

    private void ExportAllAdrButton_Click(object sender, RoutedEventArgs e)
    {
        var published = _cards.Where(c => c.Published).ToList();
        if (published.Count == 0)
        {
            MessageBox.Show(this, "No hay fichas publicadas para exportar.", "Exportar ADRs", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dialog = new OpenFolderDialog
        {
            Title = "Elige la carpeta donde guardar los archivos ADR (.md)",
        };
        if (dialog.ShowDialog(this) != true)
            return;

        foreach (var card in published)
        {
            var target = Path.Combine(dialog.FolderName, JournalStore.BuildAdrFileName(card));
            File.WriteAllText(target, JournalStore.BuildAdrMarkdown(card), Encoding.UTF8);
        }
        SetStatus($"Exportados {published.Count} archivos ADR (.md) en {dialog.FolderName}.");
    }

    private async void LoadDemoButton_Click(object sender, RoutedEventArgs e)
    {
        await RunBusyAsync("Cargando conversaciones de demo…", async () =>
        {
            if (IsServerMode)
            {
                await _server.LoadDemoAsync(_settings);
                _cards = await _server.GetCardsAsync(_settings);
            }
            else
            {
                JournalStore.LoadDemoCards(_cards);
                SaveLocalJournalQuietly();
            }
            RefreshCardList(_cards.FirstOrDefault()?.Id);
            SetStatus("Conversaciones de demo cargadas.");
        });
    }

    private async void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SettingsWindow(_settings, _server, _settingsStore.SettingsPath) { Owner = this };
        if (dialog.ShowDialog() != true)
            return;

        _settingsStore.Save(_settings);
        await InitializeDataSourceAsync();
    }

    private async Task RunBusyAsync(string statusMessage, Func<Task> action)
    {
        SetBusy(true, statusMessage);
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            SetStatus("Error: " + ex.Message);
            MessageBox.Show(this, ex.Message, "Diario de decisiones", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy, string? message = null)
    {
        BusyProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ImportUrlButton.IsEnabled = !busy;
        ImportRepoButton.IsEnabled = !busy;
        SaveDraftButton.IsEnabled = !busy;
        PublishButton.IsEnabled = !busy;
        UnpublishButton.IsEnabled = !busy;
        DirectAiButton.IsEnabled = !busy;
        RefreshThreadButton.IsEnabled = !busy;
        if (message != null)
            StatusText.Text = message;
    }

    private void SetStatus(string message)
    {
        StatusText.Text = message;
    }

    private static string NormalizeForSearch(string value)
    {
        var decomposed = value.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }

    private static void OpenExternalUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch { }
    }
}
