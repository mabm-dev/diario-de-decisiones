using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DiarioDeDecisiones.Models;

namespace DiarioDeDecisiones.Services;

public static class JournalStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    public static List<DecisionCard> LoadFromFile(string path)
    {
        var raw = File.ReadAllText(path, Encoding.UTF8);
        return ParseJournalJson(raw);
    }

    public static List<DecisionCard> ParseJournalJson(string rawJson)
    {
        using var doc = JsonDocument.Parse(rawJson);
        List<DecisionCard>? cards;
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            cards = JsonSerializer.Deserialize<List<DecisionCard>>(rawJson, JsonOptions);
        }
        else if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                 doc.RootElement.TryGetProperty("cards", out _))
        {
            var journal = JsonSerializer.Deserialize<JournalDocument>(rawJson, JsonOptions);
            cards = journal?.Cards;
        }
        else
        {
            throw new InvalidDataException("El archivo JSON no tiene el formato esperado del diario.");
        }

        var result = cards ?? new List<DecisionCard>();
        NormalizeCards(result);
        return result;
    }

    public static void SaveToFile(string path, IEnumerable<DecisionCard> cards)
    {
        var list = cards.OrderBy(c => c.Id).ToList();
        NormalizeCards(list);
        var doc = new JournalDocument
        {
            Version = 1,
            ExportedAt = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            Cards = list,
        };
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(doc, JsonOptions), Encoding.UTF8);
        File.Move(temp, path, overwrite: true);
    }

    public static int LoadDemoCards(List<DecisionCard> cards)
    {
        var now = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
        var demos = new[]
        {
            new DecisionCard
            {
                Id = 1,
                Title = "Guardar fechas en UTC",
                Status = "confirmada",
                UpdatedAt = now,
                Source = new ThreadSource
                {
                    Tipo = "pull_request",
                    Numero = 1,
                    Repo = "demo",
                    Title = "Guardar fechas en UTC",
                    Mensajes = new List<ThreadMessage>
                    {
                        new() { Author = "Demo", Text = "Propongo normalizar las fechas a UTC para comparar registros de distintas zonas horarias." },
                        new() { Author = "Demo", Text = "Aprobado. Guardaremos las fechas en UTC y las convertiremos al mostrarlas." },
                    },
                },
            },
            new DecisionCard
            {
                Id = 2,
                Title = "Conservar el campo codigo_antiguo",
                Status = "confirmada",
                UpdatedAt = now,
                Source = new ThreadSource
                {
                    Tipo = "issue",
                    Numero = 2,
                    Repo = "demo",
                    Title = "Conservar el campo codigo_antiguo",
                    Mensajes = new List<ThreadMessage>
                    {
                        new() { Author = "Demo", Text = "La importación de archivos históricos sigue leyendo codigo_antiguo." },
                        new() { Author = "Demo", Text = "Acordamos conservar el campo mientras siga activa esa importación." },
                    },
                },
            },
            new DecisionCard
            {
                Id = 3,
                Title = "Evaluar búsqueda de texto completo",
                Status = "pendiente",
                UpdatedAt = now,
                Source = new ThreadSource
                {
                    Tipo = "issue",
                    Numero = 3,
                    Repo = "demo",
                    Title = "Evaluar búsqueda de texto completo",
                    Mensajes = new List<ThreadMessage>
                    {
                        new() { Author = "Demo", Text = "Podríamos activar la búsqueda de texto completo para los títulos." },
                        new() { Author = "Demo", Text = "Antes de decidir, midamos la relevancia con consultas reales." },
                    },
                },
            },
        };

        var added = 0;
        foreach (var demo in demos)
        {
            if (cards.All(c => c.Id != demo.Id))
            {
                cards.Add(demo);
                added++;
            }
        }
        return added;
    }

    public static DecisionCard UpsertGitHubThread(List<DecisionCard> cards, ThreadSource source)
    {
        var now = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
        var identity = source.Url.Trim().ToLowerInvariant();
        var existing = cards.FirstOrDefault(c =>
            c.Source.IsGitHub &&
            string.Equals(c.Source.Url.Trim(), identity, StringComparison.OrdinalIgnoreCase));

        if (existing != null)
        {
            existing.Source = source;
            existing.UpdatedAt = now;
            var validUrls = source.Mensajes.Select(m => m.Url).Where(u => !string.IsNullOrEmpty(u)).ToHashSet();
            existing.Evidence = existing.Evidence.Where(validUrls.Contains).Distinct().ToList();
            return existing;
        }

        var nextId = Math.Max(3, cards.Select(c => c.Id).DefaultIfEmpty(0).Max()) + 1;
        var title = source.DisplayTitle.Trim();
        if (title.Length > 200)
            title = title[..200];

        var card = new DecisionCard
        {
            Id = nextId,
            Title = string.IsNullOrEmpty(title) ? $"{source.Repo} #{source.Numero}" : title,
            Reason = "",
            Status = "pendiente",
            Published = false,
            UpdatedAt = now,
            Source = source,
            Evidence = new List<string>(),
        };
        cards.Add(card);
        return card;
    }

    public static DecisionCard CreateManualCard(List<DecisionCard> cards, string title = "Nueva decisión", string repo = "manual")
    {
        var now = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
        var nextId = Math.Max(3, cards.Select(c => c.Id).DefaultIfEmpty(0).Max()) + 1;
        var safeTitle = string.IsNullOrWhiteSpace(title) ? "Nueva decisión" : title.Trim();
        if (safeTitle.Length > 200)
            safeTitle = safeTitle[..200];
        var safeRepo = string.IsNullOrWhiteSpace(repo) ? "manual" : repo.Trim();

        var card = new DecisionCard
        {
            Id = nextId,
            Title = safeTitle,
            Reason = "",
            Status = "pendiente",
            Published = false,
            UpdatedAt = now,
            Tags = new List<string>(),
            Evidence = new List<string>(),
            Source = new ThreadSource
            {
                Tipo = "manual",
                Numero = nextId,
                Uid = Guid.NewGuid().ToString("D"),
                Repo = safeRepo,
                Title = safeTitle,
                Mensajes = new List<ThreadMessage>(),
            },
        };
        cards.Add(card);
        return card;
    }

    private static string NormalizeStatus(string? status) =>
        status is "confirmada" or "pendiente" or "obsoleta" ? status : "pendiente";

    private static bool IsNewerOrEqual(string? incoming, string? existing)
    {
        if (string.IsNullOrWhiteSpace(existing))
            return true;
        if (string.IsNullOrWhiteSpace(incoming))
            return false;
        return string.CompareOrdinal(incoming, existing) >= 0;
    }

    public static int MergeCards(List<DecisionCard> target, IEnumerable<DecisionCard> incoming)
    {
        var count = 0;
        var idMap = new Dictionary<int, int>();
        var pendingSuperseded = new List<(DecisionCard Card, int RawRef)>();

        foreach (var item in incoming)
        {
            if (string.IsNullOrWhiteSpace(item.Title))
                continue;
            var incomingId = item.Id;
            var incomingSuperseded = item.SupersededBy;
            var incomingUpdated = string.IsNullOrWhiteSpace(item.UpdatedAt)
                ? DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")
                : item.UpdatedAt;

            DecisionCard resolvedCard;
            var applySuperseded = false;

            if (item.Source.IsGitHub)
            {
                var existing = target.FirstOrDefault(c =>
                    c.Source.IsGitHub &&
                    string.Equals(c.Source.Url.Trim(), item.Source.Url.Trim(), StringComparison.OrdinalIgnoreCase));

                if (existing != null)
                {
                    resolvedCard = existing;
                    if (item.Source.Mensajes.Count >= existing.Source.Mensajes.Count)
                        existing.Source = item.Source;
                    if (IsNewerOrEqual(incomingUpdated, existing.UpdatedAt))
                    {
                        existing.Title = item.Title.Trim();
                        existing.Reason = item.Reason.Trim();
                        existing.Status = NormalizeStatus(item.Status);
                        existing.Published = item.Published;
                        var validUrls = existing.Source.Mensajes.Select(m => m.Url).Where(u => !string.IsNullOrEmpty(u)).ToHashSet();
                        existing.Evidence = item.Evidence.Where(validUrls.Contains).Distinct().ToList();
                        existing.Tags = ParseTags(string.Join(",", item.Tags ?? new List<string>()));
                        existing.SupersededBy = null;
                        existing.UpdatedAt = incomingUpdated;
                        applySuperseded = existing.Status == "obsoleta" && incomingSuperseded.HasValue;
                    }
                }
                else
                {
                    var card = UpsertGitHubThread(target, item.Source);
                    resolvedCard = card;
                    card.Title = item.Title.Trim();
                    card.Reason = item.Reason.Trim();
                    card.Status = NormalizeStatus(item.Status);
                    card.Published = item.Published;
                    var validUrls = item.Source.Mensajes.Select(m => m.Url).Where(u => !string.IsNullOrEmpty(u)).ToHashSet();
                    card.Evidence = item.Evidence.Where(validUrls.Contains).Distinct().ToList();
                    card.Tags = ParseTags(string.Join(",", item.Tags ?? new List<string>()));
                    card.SupersededBy = null;
                    card.UpdatedAt = incomingUpdated;
                    applySuperseded = card.Status == "obsoleta" && incomingSuperseded.HasValue;
                }
            }
            else
            {
                var isManual = item.Source.IsManual;
                if (isManual && string.IsNullOrWhiteSpace(item.Source.Uid))
                    item.Source.Uid = Guid.NewGuid().ToString("D");

                DecisionCard? existing = isManual
                    ? target.FirstOrDefault(c => c.Source.IsManual &&
                        string.Equals(c.Source.Uid, item.Source.Uid, StringComparison.OrdinalIgnoreCase))
                    : target.FirstOrDefault(c => !c.Source.IsGitHub && !c.Source.IsManual && c.Id == item.Id);

                if (existing != null)
                {
                    resolvedCard = existing;
                    if (IsNewerOrEqual(incomingUpdated, existing.UpdatedAt))
                    {
                        existing.Title = item.Title.Trim();
                        existing.Reason = item.Reason.Trim();
                        existing.Status = NormalizeStatus(item.Status);
                        existing.Published = item.Published;
                        existing.Tags = ParseTags(string.Join(",", item.Tags ?? new List<string>()));
                        existing.SupersededBy = null;
                        if (isManual)
                        {
                            existing.Evidence = item.Evidence.Where(IsValidHttpUrl).Distinct().ToList();
                            existing.Source.Repo = string.IsNullOrWhiteSpace(item.Source.Repo) ? "manual" : item.Source.Repo.Trim();
                            existing.Source.Title = existing.Title;
                        }
                        else
                        {
                            existing.Source = item.Source;
                        }
                        existing.UpdatedAt = incomingUpdated;
                        applySuperseded = existing.Status == "obsoleta" && incomingSuperseded.HasValue;
                    }
                }
                else
                {
                    if (isManual || item.Id <= 0 || target.Any(c => c.Id == item.Id))
                        item.Id = Math.Max(3, target.Select(c => c.Id).DefaultIfEmpty(0).Max()) + 1;
                    if (isManual)
                    {
                        item.Source.Numero = item.Id;
                        item.Evidence = item.Evidence.Where(IsValidHttpUrl).Distinct().ToList();
                    }
                    item.Status = NormalizeStatus(item.Status);
                    item.Tags = ParseTags(string.Join(",", item.Tags ?? new List<string>()));
                    item.SupersededBy = null;
                    item.UpdatedAt = incomingUpdated;
                    target.Add(item);
                    resolvedCard = item;
                    applySuperseded = item.Status == "obsoleta" && incomingSuperseded.HasValue;
                }
            }

            if (incomingId > 0)
                idMap[incomingId] = resolvedCard.Id;
            if (applySuperseded && incomingSuperseded.HasValue)
                pendingSuperseded.Add((resolvedCard, incomingSuperseded.Value));
            count++;
        }

        var existingIds = target.Select(c => c.Id).ToHashSet();
        foreach (var (card, rawRef) in pendingSuperseded)
        {
            var mapped = idMap.TryGetValue(rawRef, out var m) ? m : rawRef;
            if (mapped != card.Id && existingIds.Contains(mapped))
                card.SupersededBy = mapped;
        }
        return count;
    }

    public static string BuildAdrFileName(DecisionCard card)
    {
        var normalized = card.Title.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();
        foreach (var ch in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                sb.Append(char.ToLowerInvariant(ch));
        }
        var slug = Regex.Replace(sb.ToString(), "[^a-z0-9]+", "-").Trim('-');
        if (slug.Length > 50)
            slug = slug[..50].TrimEnd('-');
        if (string.IsNullOrEmpty(slug))
            slug = "decision";
        return $"{card.Id:D4}-{slug}.md";
    }

    public static List<string> ParseTags(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return new List<string>();
        return raw.Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim().TrimStart('#').ToLowerInvariant())
            .Where(t => t.Length > 0 && t.Length <= 40)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(10)
            .ToList();
    }

    public static bool IsValidHttpUrl(string? url)
    {
        return !string.IsNullOrWhiteSpace(url) &&
               Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
               !string.IsNullOrEmpty(uri.Host);
    }

    public static string BuildAdrMarkdown(DecisionCard card, IEnumerable<DecisionCard>? allCards = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {card.Id}. {card.Title}");
        sb.AppendLine();
        sb.AppendLine($"- **Estado**: {card.Status}");
        if (card.SupersededBy.HasValue)
        {
            var replacement = allCards?.FirstOrDefault(c => c.Id == card.SupersededBy.Value);
            var label = replacement != null ? $"#{replacement.Id} ({replacement.Title})" : $"#{card.SupersededBy.Value}";
            sb.AppendLine($"- **Sustituida por**: {label}");
        }
        if (!string.IsNullOrWhiteSpace(card.Source.Repo))
            sb.AppendLine($"- **Repositorio**: {card.Source.Repo}");
        if (card.Tags.Count > 0)
            sb.AppendLine($"- **Etiquetas**: {string.Join(", ", card.Tags)}");
        if (!string.IsNullOrWhiteSpace(card.Source.Url))
            sb.AppendLine($"- **Hilo original**: {card.Source.Url}");
        if (!string.IsNullOrWhiteSpace(card.UpdatedAt))
            sb.AppendLine($"- **Actualizada**: {card.UpdatedAt}");
        sb.AppendLine();
        sb.AppendLine("## Motivo");
        sb.AppendLine();
        sb.AppendLine(string.IsNullOrWhiteSpace(card.Reason)
            ? "_Sin motivo explícito registrado en la conversación._"
            : card.Reason.Trim());
        sb.AppendLine();
        sb.AppendLine("## Evidencia");
        sb.AppendLine();
        if (card.Evidence.Count == 0)
        {
            sb.AppendLine("_Sin citas registradas._");
        }
        else
        {
            foreach (var url in card.Evidence)
                sb.AppendLine($"- {url}");
        }
        return sb.ToString();
    }

    private static void NormalizeCards(List<DecisionCard> cards)
    {
        foreach (var card in cards)
        {
            card.Title = card.Title?.Trim() ?? "";
            card.Reason = card.Reason?.Trim() ?? "";
            card.Status = NormalizeStatus(card.Status);
            card.Evidence ??= new List<string>();
            card.Tags = ParseTags(string.Join(",", card.Tags ?? new List<string>()));
            card.Source ??= new ThreadSource();
            card.Source.Mensajes ??= new List<ThreadMessage>();
            if (string.IsNullOrWhiteSpace(card.Source.Repo) && Uri.TryCreate(card.Source.Url, UriKind.Absolute, out var uri))
            {
                var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                    card.Source.Repo = $"{parts[0]}/{parts[1]}";
            }
            if (card.Source.IsGitHub)
            {
                var validUrls = card.Source.Mensajes.Select(m => m.Url).Where(u => !string.IsNullOrEmpty(u)).ToHashSet();
                card.Evidence = card.Evidence.Where(validUrls.Contains).Distinct().ToList();
            }
            else if (card.Source.IsManual)
            {
                if (string.IsNullOrWhiteSpace(card.Source.Uid))
                    card.Source.Uid = Guid.NewGuid().ToString("D");
                card.Evidence = card.Evidence.Where(IsValidHttpUrl).Distinct().ToList();
            }
            if (card.Status != "obsoleta" || card.SupersededBy == card.Id)
                card.SupersededBy = null;
        }
    }
}
