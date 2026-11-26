using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using DiarioDeDecisiones.Models;

namespace DiarioDeDecisiones.Services;

public sealed class ServerSyncClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly HttpClient _http;

    public ServerSyncClient()
    {
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(260) };
    }

    public async Task<bool> CheckHealthAsync(string baseUrl, CancellationToken ct = default)
    {
        var url = NormalizeBaseUrl(baseUrl) + "/health";
        using var res = await _http.GetAsync(url, ct);
        if (!res.IsSuccessStatusCode)
            return false;
        var text = await res.Content.ReadAsStringAsync(ct);
        return text.Contains("\"ok\"", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<List<DecisionCard>> GetCardsAsync(AppSettings settings, CancellationToken ct = default)
    {
        var raw = await SendAsync(HttpMethod.Get, "/api/cards", null, settings, ct);
        return JsonSerializer.Deserialize<List<DecisionCard>>(raw, JsonOptions) ?? new List<DecisionCard>();
    }

    public async Task<int> LoadDemoAsync(AppSettings settings, CancellationToken ct = default)
    {
        var raw = await SendAsync(HttpMethod.Post, "/api/cards", null, settings, ct);
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.TryGetProperty("loaded", out var n) ? n.GetInt32() : 0;
    }

    public async Task<int> ImportThreadAsync(string githubUrl, AppSettings settings, CancellationToken ct = default)
    {
        var raw = await SendAsync(HttpMethod.Post, "/api/import", new { url = githubUrl }, settings, ct);
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.GetProperty("id").GetInt32();
    }

    public async Task RefreshThreadAsync(int cardId, AppSettings settings, CancellationToken ct = default)
    {
        await SendAsync(HttpMethod.Post, "/api/refresh", new { id = cardId }, settings, ct);
    }

    public async Task<int> CreateManualCardAsync(string title, string repo, AppSettings settings, CancellationToken ct = default)
    {
        var raw = await SendAsync(HttpMethod.Post, "/api/cards/new", new { title, repo, status = "pendiente" }, settings, ct);
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.GetProperty("id").GetInt32();
    }

    public async Task SaveCardAsync(DecisionCard card, AppSettings settings, CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object?>
        {
            ["id"] = card.Id,
            ["title"] = card.Title,
            ["reason"] = card.Reason,
            ["status"] = card.Status,
            ["published"] = card.Published,
            ["tags"] = card.Tags,
            ["superseded_by"] = card.Status == "obsoleta" ? card.SupersededBy : null,
            ["evidence"] = card.Evidence,
        };
        if (card.Source.IsManual)
            payload["repo"] = card.Source.Repo;
        await SendAsync(HttpMethod.Put, "/api/cards", payload, settings, ct);
    }

    public async Task DeleteCardAsync(int cardId, AppSettings settings, CancellationToken ct = default)
    {
        await SendAsync(HttpMethod.Delete, "/api/cards", new { id = cardId }, settings, ct);
    }

    public async Task<AiProposal> ProposeCardAsync(int cardId, AppSettings settings, CancellationToken ct = default)
    {
        var raw = await SendAsync(HttpMethod.Post, "/api/propose", new { id = cardId, allow_model_load = true }, settings, ct);
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        var evidence = new List<string>();
        if (root.TryGetProperty("evidence", out var ev) && ev.ValueKind == JsonValueKind.Array)
        {
            foreach (var u in ev.EnumerateArray())
            {
                if (u.ValueKind == JsonValueKind.String)
                    evidence.Add(u.GetString() ?? "");
            }
        }
        return new AiProposal
        {
            Title = root.GetProperty("title").GetString() ?? "",
            Reason = root.GetProperty("reason").GetString() ?? "",
            Status = root.GetProperty("status").GetString() ?? "pendiente",
            Evidence = evidence,
        };
    }

    public async Task<(string Provider, bool ConfirmModelLoad)> GetConfigAsync(AppSettings settings, CancellationToken ct = default)
    {
        var raw = await SendAsync(HttpMethod.Get, "/api/config", null, settings, ct);
        using var doc = JsonDocument.Parse(raw);
        var provider = doc.RootElement.TryGetProperty("ai_provider", out var p) ? p.GetString() ?? "none" : "none";
        var confirm = !doc.RootElement.TryGetProperty("confirm_model_load", out var c) || c.GetBoolean();
        return (provider, confirm);
    }

    public async Task<int> ImportBackupAsync(IEnumerable<DecisionCard> cards, AppSettings settings, CancellationToken ct = default)
    {
        var payload = new JournalDocument { Version = 1, Cards = cards.ToList() };
        var raw = await SendAsync(HttpMethod.Post, "/api/import-backup", payload, settings, ct);
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.TryGetProperty("imported", out var n) ? n.GetInt32() : 0;
    }

    private async Task<string> SendAsync(HttpMethod method, string path, object? payload, AppSettings settings, CancellationToken ct)
    {
        var baseUrl = NormalizeBaseUrl(settings.ServerUrl);
        using var req = new HttpRequestMessage(method, baseUrl + path);
        var password = DpapiHelper.Unprotect(settings.ServerPasswordProtected);
        if (!string.IsNullOrEmpty(password))
        {
            var user = string.IsNullOrWhiteSpace(settings.ServerUser) ? "admin" : settings.ServerUser.Trim();
            var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}"));
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", token);
        }
        if (payload != null)
        {
            var json = JsonSerializer.Serialize(payload);
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var res = await _http.SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
        {
            string? errMsg = null;
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("error", out var e))
                    errMsg = e.GetString();
            }
            catch { }
            throw new InvalidOperationException(errMsg ?? $"El servidor respondió con HTTP {(int)res.StatusCode}.");
        }
        return body;
    }

    private static string NormalizeBaseUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("Configura una URL válida para el servidor en Ajustes (ej. https://mi-servidor:8000).");
        }
        return url.Trim().TrimEnd('/');
    }
}
