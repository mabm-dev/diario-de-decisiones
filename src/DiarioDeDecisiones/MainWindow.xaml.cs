using System.ComponentModel;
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
    private static readonly SolidColorBrush CitedBgBrush = new((Color)ColorConverter.ConvertFromString("#EAF5EE"));
    private static readonly SolidColorBrush CitedBorderBrush = new((Color)ColorConverter.ConvertFromString("#23523E"));

    private readonly SettingsStore _settingsStore = new();
    private readonly GitHubImportService _gitHub = new();
    private readonly AiConsultationService _ai = new();
    private readonly ServerSyncClient _server = new();

    private AppSettings _settings = new();
    private List<DecisionCard> _cards = new();
    private DecisionCard? _selectedCard;
    private List<string> _editingEvidence = new();
    private string _currentFilePath = "";
    private bool _suppressFilters = true;
    private bool _suppressDirty = true;
    private bool _revertingSelection;
    private bool _isDirty;
    private CancellationTokenSource? _activeCts;

    public MainWindow()
    {
        InitializeComponent();
        _suppressFilters = false;
        _suppressDirty = false;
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

    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _activeCts != null)
        {
            _activeCts.Cancel();
            e.Handled = true;
            return;
        }
        if ((Keyboard.Modifiers & ModifierKeys.Control) != ModifierKeys.Control)
            return;

        if (e.Key == Key.N)
        {
            e.Handled = true;
            NewCardButton_Click(sender, e);
        }
        else if (e.Key == Key.S && _selectedCard != null)
        {
            e.Handled = true;
            await SaveSelectedCardAsync(_selectedCard.Published, _selectedCard.Published ? "Cambios guardados." : "Borrador guardado.");
        }
        else if (e.Key == Key.F)
        {
            e.Handled = true;
            SearchBox.Focus();
            SearchBox.SelectAll();
        }
        else if (e.Key == Key.O)
        {
            e.Handled = true;
            OpenJournalButton_Click(sender, e);
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_isDirty || _selectedCard == null)
        {
            _activeCts?.Cancel();
            return;
        }

        var result = MessageBox.Show(
            this,
            "Tienes cambios sin guardar en la ficha actual.\n\n¿Quieres guardar antes de cerrar?",
            "Cambios sin guardar",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Warning);

        if (result == MessageBoxResult.Cancel)
        {
            e.Cancel = true;
            return;
        }
        if (result == MessageBoxResult.Yes)
        {
            if (!TryApplyFormToSelectedCard(out var error))
            {
                MessageBox.Show(this, error, "Validación", MessageBoxButton.OK, MessageBoxImage.Warning);
                e.Cancel = true;
                return;
            }
            if (!IsServerMode)
            {
                SaveLocalJournalQuietly();
                SetDirty(false);
            }
            else
            {
                try
                {
                    _server.SaveCardAsync(_selectedCard, _settings).GetAwaiter().GetResult();
                    SetDirty(false);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "No se pudo guardar en el servidor: " + ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                    e.Cancel = true;
                }
            }
        }
        _activeCts?.Cancel();
    }

    private async Task<bool> ConfirmUnsavedChangesAsync()
    {
        if (!_isDirty || _selectedCard == null)
            return true;

        var result = MessageBox.Show(
            this,
            "Tienes cambios sin guardar en la ficha actual.\n\n¿Quieres guardarlos antes de continuar?",
            "Cambios sin guardar",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question);

        if (result == MessageBoxResult.Cancel)
            return false;
        if (result == MessageBoxResult.Yes)
            return await SaveSelectedCardAsync(_selectedCard.Published, "Cambios guardados.");

        SetDirty(false);
        return true;
    }

    private void FormField_Changed(object sender, EventArgs e)
    {
        if (!_suppressDirty && _selectedCard != null)
            SetDirty(true);
    }

    private void SetDirty(bool dirty)
    {
        _isDirty = dirty;
        UpdateDetailHeading();
    }

    private void UpdateDetailHeading()
    {
        if (_selectedCard == null)
            return;
        var baseHeading = _selectedCard.Published
            ? $"Ficha publicada #{_selectedCard.Id}"
            : $"Borrador en revisión #{_selectedCard.Id}";
        DetailHeading.Text = _isDirty ? baseHeading + " • sin guardar" : baseHeading;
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
            Title = "Diario de decisiones · Servidor";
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
        await RunBusyAsync("Conectando con el servidor…", async ct =>
        {
            _cards = await _server.GetCardsAsync(_settings, ct);
            SetDirty(false);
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
        if (_suppressFilters || SearchBox == null || StageFilterCombo == null || StatusFilterCombo == null || RepoFilterCombo == null || CardsListBox == null)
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
                var tagsText = string.Join(" ", card.Tags);
                var haystack = NormalizeForSearch($"{card.Title} {card.Reason} {card.Status} {card.RepoLabel} {tagsText}");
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
        _revertingSelection = true;
        try
        {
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
                ShowCardDetails(filtered[0]);
            }
            else
            {
                _selectedCard = null;
                SetDirty(false);
                EmptyStatePanel.Visibility = Visibility.Visible;
                DetailScrollViewer.Visibility = Visibility.Collapsed;
            }
        }
        finally
        {
            _revertingSelection = false;
        }
    }

    private void FilterChanged(object sender, EventArgs e)
    {
        ApplyFilters();
    }

    private async void CardsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_revertingSelection)
            return;
        if (CardsListBox.SelectedItem is not DecisionCard nextCard)
            return;
        if (_selectedCard != null && ReferenceEquals(nextCard, _selectedCard))
            return;

        if (!await ConfirmUnsavedChangesAsync())
        {
            _revertingSelection = true;
            try { CardsListBox.SelectedItem = _selectedCard; }
            finally { _revertingSelection = false; }
            return;
        }

        ShowCardDetails(nextCard);
    }

    private void ShowCardDetails(DecisionCard card)
    {
        _suppressDirty = true;
        try
        {
            _selectedCard = card;
            _editingEvidence = new List<string>(card.Evidence);
            _isDirty = false;

            EmptyStatePanel.Visibility = Visibility.Collapsed;
            DetailScrollViewer.Visibility = Visibility.Visible;

            UpdateDetailHeading();
            DetailUpdatedText.Text = string.IsNullOrWhiteSpace(card.UpdatedAt)
                ? ""
                : $"Actualizada: {card.UpdatedAt.Replace('T', ' ').TrimEnd('Z')} UTC";

            TitleBox.Text = card.Title;
            ReasonBox.Text = card.Reason;
            CardStatusCombo.SelectedIndex = card.Status switch
            {
                "confirmada" => 0,
                "obsoleta" => 2,
                _ => 1,
            };
            TagsBox.Text = string.Join(", ", card.Tags);

            ManualRepoPanel.Visibility = card.Source.IsManual ? Visibility.Visible : Visibility.Collapsed;
            ManualRepoBox.Text = card.Source.IsManual ? card.RepoLabel : "";
            ManualLinkAddPanel.Visibility = card.Source.IsManual ? Visibility.Visible : Visibility.Collapsed;
            ManualLinkBox.Text = "";

            PopulateSupersededByCombo(card);
            UpdateSupersededPanelVisibility();

            SaveDraftButton.Visibility = card.Published ? Visibility.Collapsed : Visibility.Visible;
            PublishButton.Content = card.Published ? "Guardar cambios (Ctrl+S)" : "Publicar";
            UnpublishButton.Visibility = card.Published ? Visibility.Visible : Visibility.Collapsed;

            AiPanel.Visibility = card.Source.IsGitHub && !card.Published ? Visibility.Visible : Visibility.Collapsed;
            RefreshThreadButton.Visibility = card.Source.IsGitHub ? Visibility.Visible : Visibility.Collapsed;
            OpenInBrowserButton.Visibility = card.Source.IsGitHub ? Visibility.Visible : Visibility.Collapsed;

            var kindLabel = card.Source.Tipo switch
            {
                "pull_request" => "PR",
                "issue" => "Issue",
                "manual" => "Manual",
                _ => "Demo",
            };
            ThreadHeaderTitle.Text = $"{card.RepoLabel} · {kindLabel} #{card.Source.Numero} ({card.Source.Mensajes.Count} mensajes)";

            RenderEvidencePanel();
            RenderMessagesPanel(card);
        }
        finally
        {
            _suppressDirty = false;
        }
    }

    private void PopulateSupersededByCombo(DecisionCard current)
    {
        SupersededByCombo.Items.Clear();
        SupersededByCombo.Items.Add(new ComboBoxItem { Content = "(Ninguna)", Tag = null });
        int selectedIndex = 0;
        foreach (var candidate in _cards.Where(c => c.Id != current.Id).OrderByDescending(c => c.Id))
        {
            var idx = SupersededByCombo.Items.Add(new ComboBoxItem
            {
                Content = $"#{candidate.Id} · {candidate.Title}",
                Tag = candidate.Id,
            });
            if (current.SupersededBy == candidate.Id)
                selectedIndex = idx;
        }
        SupersededByCombo.SelectedIndex = selectedIndex;
    }

    private void UpdateSupersededPanelVisibility()
    {
        if (CardStatusCombo == null || SupersededByPanel == null)
            return;
        var selectedStatus = (CardStatusCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        SupersededByPanel.Visibility = selectedStatus == "obsoleta" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CardStatusCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateSupersededPanelVisibility();
        FormField_Changed(sender, e);
    }

    private async void JumpSupersededButton_Click(object sender, RoutedEventArgs e)
    {
        var targetId = (SupersededByCombo.SelectedItem as ComboBoxItem)?.Tag as int?;
        if (!targetId.HasValue)
            return;
        if (!await ConfirmUnsavedChangesAsync())
            return;
        var target = _cards.FirstOrDefault(c => c.Id == targetId.Value);
        if (target == null)
        {
            SetStatus($"No se encontró la ficha #{targetId.Value}.");
            return;
        }
        StageFilterCombo.SelectedIndex = 0;
        StatusFilterCombo.SelectedIndex = 0;
        RepoFilterCombo.SelectedIndex = 0;
        SearchBox.Text = "";
        ApplyFilters(target.Id);
    }

    private void AddManualLinkButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedCard?.Source.IsManual != true)
            return;
        var url = ManualLinkBox.Text.Trim();
        if (!JournalStore.IsValidHttpUrl(url))
        {
            MessageBox.Show(this, "Introduce una URL válida que empiece por http:// o https://.", "Añadir referencia", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        ManualLinkBox.Text = "";
        SetEvidenceUrl(url, true);
    }

    private void RenderEvidencePanel()
    {
        EvidenceLinksPanel.Children.Clear();
        NoEvidenceText.Text = _selectedCard?.Source.IsManual == true
            ? "Sin enlaces de referencia. Puedes añadir commits, documentos o conversaciones abajo."
            : "Sin citas seleccionadas. Marca «Citar» en los mensajes del hilo de abajo.";
        NoEvidenceText.Visibility = _editingEvidence.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        for (int i = 0; i < _editingEvidence.Count; i++)
        {
            var url = _editingEvidence[i];
            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };

            if (_selectedCard?.Source.IsGitHub == true || _selectedCard?.Source.IsManual == true)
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
        var defaultBorder = (Brush)FindResource("BorderBrushSoft");

        for (int i = 0; i < card.Source.Mensajes.Count; i++)
        {
            var msg = card.Source.Mensajes[i];
            var msgIndex = i + 1;
            var isCited = !string.IsNullOrEmpty(msg.Url) && _editingEvidence.Contains(msg.Url);

            var msgBorder = new Border
            {
                Tag = msg.Url,
                Background = isCited ? CitedBgBrush : Brushes.White,
                BorderBrush = isCited ? CitedBorderBrush : defaultBorder,
                BorderThickness = new Thickness(isCited ? 1.5 : 1),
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
                    IsChecked = isCited,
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
        if (!_suppressDirty)
            SetDirty(true);
        RenderEvidencePanel();
        SyncMessageCheckboxes();
    }

    private void SyncMessageCheckboxes()
    {
        var set = _editingEvidence.ToHashSet();
        var defaultBorder = (Brush)FindResource("BorderBrushSoft");
        var previousSuppress = _suppressDirty;
        _suppressDirty = true;
        try
        {
            foreach (var child in MessagesPanel.Children)
            {
                if (child is Border b)
                {
                    var msgUrl = b.Tag as string;
                    var cited = !string.IsNullOrEmpty(msgUrl) && set.Contains(msgUrl);
                    b.Background = cited ? CitedBgBrush : Brushes.White;
                    b.BorderBrush = cited ? CitedBorderBrush : defaultBorder;
                    b.BorderThickness = new Thickness(cited ? 1.5 : 1);

                    if (b.Child is StackPanel sp && sp.Children.Count > 0 && sp.Children[0] is DockPanel dp)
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
        }
        finally
        {
            _suppressDirty = previousSuppress;
        }
    }

    private bool TryApplyFormToSelectedCard(out string errorMessage, bool? publishedOverride = null)
    {
        errorMessage = "";
        if (_selectedCard == null)
        {
            errorMessage = "No hay ninguna ficha seleccionada.";
            return false;
        }

        var title = TitleBox.Text.Trim();
        var reason = ReasonBox.Text.Trim();
        var status = (CardStatusCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "pendiente";

        if (title.Length == 0 || title.Length > 200)
        {
            errorMessage = "La decisión debe tener entre 1 y 200 caracteres.";
            return false;
        }
        if (reason.Length > 4000)
        {
            errorMessage = "El motivo no puede superar los 4000 caracteres.";
            return false;
        }

        _selectedCard.Title = title;
        _selectedCard.Reason = reason;
        _selectedCard.Status = status;
        if (publishedOverride.HasValue)
            _selectedCard.Published = publishedOverride.Value;
        _selectedCard.Tags = JournalStore.ParseTags(TagsBox.Text);
        var supersededId = (SupersededByCombo.SelectedItem as ComboBoxItem)?.Tag as int?;
        _selectedCard.SupersededBy = status == "obsoleta" && supersededId != _selectedCard.Id ? supersededId : null;
        if (_selectedCard.Source.IsManual)
        {
            var manualRepo = ManualRepoBox.Text.Trim();
            _selectedCard.Source.Repo = string.IsNullOrEmpty(manualRepo) ? "manual" : manualRepo;
            _selectedCard.Source.Title = title;
        }
        _selectedCard.Evidence = new List<string>(_editingEvidence.Distinct());
        _selectedCard.UpdatedAt = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
        return true;
    }

    private async Task<bool> SaveSelectedCardAsync(bool published, string successMessage)
    {
        if (!TryApplyFormToSelectedCard(out var error, published))
        {
            MessageBox.Show(this, error, "Validación", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        var cardId = _selectedCard!.Id;
        var ok = false;
        await RunBusyAsync("Guardando ficha…", async ct =>
        {
            if (IsServerMode)
            {
                await _server.SaveCardAsync(_selectedCard, _settings, ct);
                _cards = await _server.GetCardsAsync(_settings, ct);
            }
            else
            {
                SaveLocalJournalQuietly();
            }
            SetDirty(false);
            RefreshCardList(cardId);
            SetStatus(successMessage);
            ok = true;
        });
        return ok;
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
        await RunBusyAsync("Eliminando ficha…", async ct =>
        {
            if (IsServerMode)
            {
                await _server.DeleteCardAsync(id, _settings, ct);
                _cards = await _server.GetCardsAsync(_settings, ct);
            }
            else
            {
                _cards.RemoveAll(c => c.Id == id);
                SaveLocalJournalQuietly();
            }
            _selectedCard = null;
            SetDirty(false);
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
        if (!await ConfirmUnsavedChangesAsync())
            return;

        await RunBusyAsync("Importando conversación de GitHub…", async ct =>
        {
            int targetId;
            if (IsServerMode)
            {
                targetId = await _server.ImportThreadAsync(url, _settings, ct);
                _cards = await _server.GetCardsAsync(_settings, ct);
            }
            else
            {
                var token = DpapiHelper.Unprotect(_settings.GitHubTokenProtected);
                var source = await _gitHub.ImportThreadAsync(url, token, ct);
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
        if (!await ConfirmUnsavedChangesAsync())
            return;
        var dialog = new RepoImportWindow { Owner = this };
        if (dialog.ShowDialog() != true)
            return;

        await RunBusyAsync($"Consultando {dialog.RepoSpec}…", async ct =>
        {
            var token = DpapiHelper.Unprotect(_settings.GitHubTokenProtected);
            var urls = await _gitHub.ListRepoThreadUrlsAsync(
                dialog.RepoSpec, dialog.ThreadState, dialog.LabelFilter, dialog.Limit, token, ct);

            if (urls.Count == 0)
            {
                SetStatus($"No se encontraron hilos en {dialog.RepoSpec} con ese filtro.");
                return;
            }

            BusyProgress.IsIndeterminate = false;
            BusyProgress.Minimum = 0;
            BusyProgress.Maximum = urls.Count;
            BusyProgress.Value = 0;

            int lastId = 0;
            int importedCount = 0;
            bool cancelled = false;
            for (int i = 0; i < urls.Count; i++)
            {
                if (ct.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }
                SetStatus($"Importando {i + 1}/{urls.Count}: {urls[i]}");
                try
                {
                    if (IsServerMode)
                    {
                        lastId = await _server.ImportThreadAsync(urls[i], _settings, ct);
                    }
                    else
                    {
                        var source = await _gitHub.ImportThreadAsync(urls[i], token, ct);
                        lastId = JournalStore.UpsertGitHubThread(_cards, source).Id;
                    }
                    importedCount++;
                    BusyProgress.Value = i + 1;
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                    break;
                }
            }

            if (importedCount > 0)
            {
                if (IsServerMode)
                    _cards = await _server.GetCardsAsync(_settings);
                else
                    SaveLocalJournalQuietly();
                RefreshCardList(lastId > 0 ? lastId : null);
            }

            SetStatus(cancelled
                ? $"Importación cancelada ({importedCount} de {urls.Count} hilos guardados)."
                : $"Importados/actualizados {importedCount} hilos de {dialog.RepoSpec}.");
        });
    }

    private async void RefreshThreadButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedCard == null || !_selectedCard.Source.IsGitHub)
            return;
        if (!await ConfirmUnsavedChangesAsync())
            return;

        var id = _selectedCard.Id;
        var url = _selectedCard.Source.Url;
        await RunBusyAsync("Actualizando hilo desde GitHub…", async ct =>
        {
            if (IsServerMode)
            {
                await _server.RefreshThreadAsync(id, _settings, ct);
                _cards = await _server.GetCardsAsync(_settings, ct);
            }
            else
            {
                var token = DpapiHelper.Unprotect(_settings.GitHubTokenProtected);
                var updated = await _gitHub.ImportThreadAsync(url, token, ct);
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
            ApplyProposalToForm(dialog.Proposal, "Respuesta de IA validada y aplicada al formulario. Revisa y guarda (Ctrl+S).");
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
        await RunBusyAsync("Solicitando propuesta a la IA…", async ct =>
        {
            var proposal = IsServerMode
                ? await _server.ProposeCardAsync(card.Id, _settings, ct)
                : await _ai.RequestDirectProposalAsync(card.Source, _settings, ct);
            ApplyProposalToForm(proposal, "Propuesta recibida. Revisa sus citas y guarda (Ctrl+S) o publica.");
        });
    }

    private void ApplyProposalToForm(AiProposal proposal, string statusMessage)
    {
        _suppressDirty = true;
        try
        {
            TitleBox.Text = proposal.Title;
            ReasonBox.Text = proposal.Reason;
            CardStatusCombo.SelectedIndex = proposal.Status == "confirmada" ? 0 : 1;
            _editingEvidence = new List<string>(proposal.Evidence);
            RenderEvidencePanel();
            SyncMessageCheckboxes();
        }
        finally
        {
            _suppressDirty = false;
        }
        SetDirty(true);
        SetStatus(statusMessage);
    }

    private async void OpenJournalButton_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmUnsavedChangesAsync())
            return;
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
            SetDirty(false);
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

    private void FileMenuButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();

        var openItem = new MenuItem { Header = "Abrir diario… (Ctrl+O)" };
        openItem.Click += OpenJournalButton_Click;
        menu.Items.Add(openItem);

        var recentSubmenu = new MenuItem { Header = "Diarios recientes" };
        if (_settings.RecentJournals.Count == 0)
        {
            recentSubmenu.Items.Add(new MenuItem { Header = "(Sin diarios recientes)", IsEnabled = false });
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
                item.Click += async (_, _) =>
                {
                    if (await ConfirmUnsavedChangesAsync())
                        OpenLocalJournalFile(filePath);
                };
                recentSubmenu.Items.Add(item);
            }
        }
        menu.Items.Add(recentSubmenu);

        var saveAsItem = new MenuItem { Header = "Guardar copia como…" };
        saveAsItem.Click += SaveAsButton_Click;
        menu.Items.Add(saveAsItem);

        menu.Items.Add(new Separator());

        var importJsonItem = new MenuItem { Header = "Importar y fusionar JSON…" };
        importJsonItem.Click += ImportBackupButton_Click;
        menu.Items.Add(importJsonItem);

        var exportAdrsItem = new MenuItem { Header = "Exportar todas las publicadas a ADR (.md)…" };
        exportAdrsItem.Click += ExportAllAdrButton_Click;
        menu.Items.Add(exportAdrsItem);

        var demoItem = new MenuItem { Header = "Cargar conversaciones de demo" };
        demoItem.Click += LoadDemoButton_Click;
        menu.Items.Add(demoItem);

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

        menu.PlacementTarget = FileMenuButton;
        menu.IsOpen = true;
    }

    private void CopyAdrButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedCard == null)
            return;
        var markdown = JournalStore.BuildAdrMarkdown(_selectedCard, _cards);
        Clipboard.SetText(markdown);
        SetStatus("ADR copiado al portapapeles en formato Markdown.");
    }

    private async void PullWatchedButton_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmUnsavedChangesAsync())
            return;

        var repos = (_settings.WatchedRepos ?? new List<string>())
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (repos.Count == 0)
        {
            repos = _cards
                .Where(c => c.Source.IsGitHub && !string.IsNullOrWhiteSpace(c.Source.Repo))
                .Select(c => c.Source.Repo)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        if (repos.Count == 0)
        {
            MessageBox.Show(
                this,
                "Configura tus repositorios seguidos en Ajustes… (o importa primero algún hilo de GitHub) para usar «Traer novedades».",
                "Traer novedades",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var perRepoLimit = Math.Clamp(_settings.WatchedReposLimit <= 0 ? 5 : _settings.WatchedReposLimit, 1, 20);
        await RunBusyAsync($"Buscando novedades en {repos.Count} repositorios…", async ct =>
        {
            var token = DpapiHelper.Unprotect(_settings.GitHubTokenProtected);
            var allUrls = new List<string>();
            foreach (var repo in repos)
            {
                ct.ThrowIfCancellationRequested();
                SetStatus($"Listando últimos {perRepoLimit} hilos de {repo}…");
                var urls = await _gitHub.ListRepoThreadUrlsAsync(repo, "all", null, perRepoLimit, token, ct);
                foreach (var url in urls)
                {
                    if (!allUrls.Contains(url, StringComparer.OrdinalIgnoreCase))
                        allUrls.Add(url);
                }
            }

            if (allUrls.Count == 0)
            {
                SetStatus("No se encontraron hilos nuevos en los repositorios seguidos.");
                return;
            }

            BusyProgress.IsIndeterminate = false;
            BusyProgress.Minimum = 0;
            BusyProgress.Maximum = allUrls.Count;
            BusyProgress.Value = 0;

            int lastId = 0;
            int importedCount = 0;
            bool cancelled = false;
            for (int i = 0; i < allUrls.Count; i++)
            {
                if (ct.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }
                SetStatus($"Actualizando {i + 1}/{allUrls.Count}: {allUrls[i]}");
                try
                {
                    if (IsServerMode)
                    {
                        lastId = await _server.ImportThreadAsync(allUrls[i], _settings, ct);
                    }
                    else
                    {
                        var source = await _gitHub.ImportThreadAsync(allUrls[i], token, ct);
                        lastId = JournalStore.UpsertGitHubThread(_cards, source).Id;
                    }
                    importedCount++;
                    BusyProgress.Value = i + 1;
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                    break;
                }
            }

            if (importedCount > 0)
            {
                if (IsServerMode)
                    _cards = await _server.GetCardsAsync(_settings);
                else
                    SaveLocalJournalQuietly();
                RefreshCardList(lastId > 0 ? lastId : _selectedCard?.Id);
            }

            SetStatus(cancelled
                ? $"Actualización detenida ({importedCount} de {allUrls.Count} hilos sincronizados)."
                : $"Novedades sincronizadas: {importedCount} hilos de {repos.Count} repositorios.");
        });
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
        if (!await ConfirmUnsavedChangesAsync())
            return;
        var dialog = new OpenFileDialog
        {
            Title = "Importar y fusionar copia JSON",
            Filter = "Diario JSON (*.json)|*.json|Todos los archivos (*.*)|*.*",
        };
        if (dialog.ShowDialog(this) != true)
            return;

        await RunBusyAsync("Importando copia JSON…", async ct =>
        {
            var incoming = JournalStore.LoadFromFile(dialog.FileName);
            int count;
            if (IsServerMode)
            {
                count = await _server.ImportBackupAsync(incoming, _settings, ct);
                _cards = await _server.GetCardsAsync(_settings, ct);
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

        File.WriteAllText(dialog.FileName, JournalStore.BuildAdrMarkdown(_selectedCard, _cards), Encoding.UTF8);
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
            File.WriteAllText(target, JournalStore.BuildAdrMarkdown(card, _cards), Encoding.UTF8);
        }
        SetStatus($"Exportados {published.Count} archivos ADR (.md) en {dialog.FolderName}.");
    }

    private async void NewCardButton_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmUnsavedChangesAsync())
            return;

        await RunBusyAsync("Creando nueva ficha manual…", async ct =>
        {
            int newId;
            if (IsServerMode)
            {
                newId = await _server.CreateManualCardAsync("Nueva decisión", "manual", _settings, ct);
                _cards = await _server.GetCardsAsync(_settings, ct);
            }
            else
            {
                var card = JournalStore.CreateManualCard(_cards, "Nueva decisión", "manual");
                newId = card.Id;
                SaveLocalJournalQuietly();
            }
            RefreshCardList(newId);
            TitleBox.Focus();
            TitleBox.SelectAll();
            SetStatus("Ficha manual creada. Edita el título y motivo y guarda con Ctrl+S.");
        });
    }

    private async void SyncServerButton_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmUnsavedChangesAsync())
            return;

        if (string.IsNullOrWhiteSpace(_settings.ServerUrl))
        {
            MessageBox.Show(
                this,
                "Configura primero la URL de tu servidor en Ajustes… para poder sincronizar.",
                "Sincronizar con servidor",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        if (IsServerMode)
        {
            await ReloadFromServerAsync();
            return;
        }

        await RunBusyAsync("Sincronizando diario local ↔ servidor…", async ct =>
        {
            if (_cards.Count > 0)
                await _server.ImportBackupAsync(_cards, _settings, ct);
            var remoteCards = await _server.GetCardsAsync(_settings, ct);
            JournalStore.MergeCards(_cards, remoteCards);
            SaveLocalJournalQuietly();
            RefreshCardList(_selectedCard?.Id);
            SetStatus($"Sincronización bidireccional completada ({_cards.Count} fichas actualizadas en local y servidor).");
        });
    }

    private async void LoadDemoButton_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmUnsavedChangesAsync())
            return;
        await RunBusyAsync("Cargando conversaciones de demo…", async ct =>
        {
            if (IsServerMode)
            {
                await _server.LoadDemoAsync(_settings, ct);
                _cards = await _server.GetCardsAsync(_settings, ct);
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
        if (!await ConfirmUnsavedChangesAsync())
            return;
        var dialog = new SettingsWindow(_settings, _server, _settingsStore.SettingsPath) { Owner = this };
        if (dialog.ShowDialog() != true)
            return;

        _settingsStore.Save(_settings);
        await InitializeDataSourceAsync();
    }

    private void CancelBusyButton_Click(object sender, RoutedEventArgs e)
    {
        _activeCts?.Cancel();
        CancelBusyButton.IsEnabled = false;
        SetStatus("Cancelando operación…");
    }

    private async Task RunBusyAsync(string statusMessage, Func<CancellationToken, Task> action)
    {
        using var cts = new CancellationTokenSource();
        _activeCts = cts;
        SetBusy(true, statusMessage);
        try
        {
            await action(cts.Token);
        }
        catch (OperationCanceledException)
        {
            SetStatus("Operación cancelada.");
        }
        catch (Exception ex)
        {
            SetStatus("Error: " + ex.Message);
            MessageBox.Show(this, ex.Message, "Diario de decisiones", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _activeCts = null;
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy, string? message = null)
    {
        BusyProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        BusyProgress.IsIndeterminate = true;
        CancelBusyButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        CancelBusyButton.IsEnabled = busy;
        NewCardButton.IsEnabled = !busy;
        SyncServerButton.IsEnabled = !busy;
        ImportUrlButton.IsEnabled = !busy;
        ImportRepoButton.IsEnabled = !busy;
        PullWatchedButton.IsEnabled = !busy;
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
