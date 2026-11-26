using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using DiarioDeDecisiones.Models;

namespace DiarioDeDecisiones.Services;

public sealed class GitHubImportService
{
    private static readonly Regex ThreadPathRegex = new(
        @"^/([A-Za-z0-9-]+)/([A-Za-z0-9_.-]+)/(issues|pull)/([1-9][0-9]{0,9})/?$",
        RegexOptions.Compiled);

    private static readonly Regex RepoSpecRegex = new(
        @"^([A-Za-z0-9-]+)/([A-Za-z0-9_.-]+)$",
        RegexOptions.Compiled);

    private readonly HttpClient _http;

    public GitHubImportService()
    {
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    }

    public async Task<ThreadSource> ImportThreadAsync(string url, string? githubToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var parsed))
            throw new ArgumentException("Introduce un enlace HTTPS válido de GitHub.");

        var match = ThreadPathRegex.Match(parsed.AbsolutePath);
        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(parsed.Host, "github.com", StringComparison.OrdinalIgnoreCase) ||
            !match.Success)
        {
            throw new ArgumentException("Introduce el enlace HTTPS a un issue o pull request de GitHub.");
        }

        var owner = match.Groups[1].Value;
        var repo = match.Groups[2].Value;
        var kind = match.Groups[3].Value;
        var number = int.Parse(match.Groups[4].Value);
        if (repo is "." or "..")
            throw new ArgumentException("El nombre del repositorio no es válido.");

        var api = $"https://api.github.com/repos/{owner}/{repo}";
        using var issueDoc = await GetJsonAsync($"{api}/issues/{number}", githubToken, ct);
        var issue = issueDoc.RootElement;
        var isPull = issue.TryGetProperty("pull_request", out _);
        if (isPull != (kind == "pull"))
            throw new ArgumentException("El enlace no corresponde al tipo de conversación indicado (issue vs. pull request).");

        var originalUrl = GetString(issue, "html_url");
        var messages = new List<ThreadMessage>();

        foreach (var comment in await GetPagesAsync($"{api}/issues/{number}/comments", githubToken, ct))
            messages.Add(BuildMessage(comment, ""));

        if (isPull)
        {
            foreach (var review in await GetPagesAsync($"{api}/pulls/{number}/reviews", githubToken, ct))
            {
                var state = GetString(review, "state");
                var body = GetString(review, "body").Trim();
                if (state == "PENDING" || (state == "COMMENTED" && body.Length == 0))
                    continue;
                messages.Add(BuildMessage(review, state));
            }

            foreach (var diffComment in await GetPagesAsync($"{api}/pulls/{number}/comments", githubToken, ct))
            {
                var body = GetString(diffComment, "body").Trim();
                if (body.Length == 0)
                    continue;
                var filePath = GetString(diffComment, "path");
                int? line = null;
                if (diffComment.TryGetProperty("line", out var lineEl) && lineEl.ValueKind == JsonValueKind.Number && lineEl.TryGetInt32(out var l1))
                    line = l1;
                else if (diffComment.TryGetProperty("original_line", out var origEl) && origEl.ValueKind == JsonValueKind.Number && origEl.TryGetInt32(out var l2))
                    line = l2;
                var eventLabel = !string.IsNullOrEmpty(filePath) && line.HasValue
                    ? $"DIFF ({filePath}:{line.Value})"
                    : !string.IsNullOrEmpty(filePath) ? $"DIFF ({filePath})" : "DIFF";
                messages.Add(BuildMessage(diffComment, eventLabel));
            }

            using var pullDoc = await GetJsonAsync($"{api}/pulls/{number}", githubToken, ct);
            var pull = pullDoc.RootElement;
            var mergedAt = GetString(pull, "merged_at");
            if (!string.IsNullOrEmpty(mergedAt))
            {
                var mergedBy = pull.TryGetProperty("merged_by", out var mb) && mb.ValueKind == JsonValueKind.Object
                    ? GetString(mb, "login")
                    : "";
                messages.Add(new ThreadMessage
                {
                    Author = mergedBy,
                    Text = "GitHub registra que se fusionó el PR.",
                    Url = originalUrl,
                    Event = "MERGED",
                    Date = mergedAt,
                });
            }
        }

        messages.Sort((a, b) => string.CompareOrdinal(a.Date, b.Date));
        var allMessages = new List<ThreadMessage> { BuildMessage(issue, "") };
        allMessages.AddRange(messages);

        return new ThreadSource
        {
            Tipo = isPull ? "pull_request" : "issue",
            Numero = number,
            Repo = $"{owner}/{repo}",
            Title = GetString(issue, "title"),
            Url = originalUrl,
            State = GetString(issue, "state"),
            StateReason = GetString(issue, "state_reason"),
            Mensajes = allMessages,
        };
    }

    public async Task<List<string>> ListRepoThreadUrlsAsync(
        string repoSpec,
        string state,
        string? label,
        int limit,
        string? githubToken,
        CancellationToken ct = default)
    {
        var cleaned = repoSpec.Trim();
        if (cleaned.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
            cleaned = cleaned["https://github.com/".Length..].Trim('/');
        var match = RepoSpecRegex.Match(cleaned);
        if (!match.Success)
            throw new ArgumentException("Usa el formato propietario/repositorio (por ejemplo: cli/cli).");

        var owner = match.Groups[1].Value;
        var repo = match.Groups[2].Value;
        if (repo is "." or "..")
            throw new ArgumentException("El nombre del repositorio no es válido.");

        var perPage = Math.Clamp(limit, 1, 30);
        var safeState = state is "open" or "closed" or "all" ? state : "all";
        var query = $"https://api.github.com/repos/{owner}/{repo}/issues?state={safeState}&per_page={perPage}&sort=updated&direction=desc";
        if (!string.IsNullOrWhiteSpace(label))
            query += "&labels=" + Uri.EscapeDataString(label.Trim());

        using var doc = await GetJsonAsync(query, githubToken, ct);
        var urls = new List<string>();
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var url = GetString(item, "html_url");
                if (!string.IsNullOrEmpty(url))
                    urls.Add(url);
            }
        }
        return urls;
    }

    private async Task<List<JsonElement>> GetPagesAsync(string baseUrl, string? githubToken, CancellationToken ct)
    {
        var results = new List<JsonElement>();
        for (int page = 1; page <= 5; page++)
        {
            using var doc = await GetJsonAsync($"{baseUrl}?per_page=100&page={page}", githubToken, ct);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                break;
            int count = 0;
            foreach (var element in doc.RootElement.EnumerateArray())
            {
                results.Add(element.Clone());
                count++;
            }
            if (count < 100)
                return results;
        }
        using var extraDoc = await GetJsonAsync($"{baseUrl}?per_page=100&page=6", githubToken, ct);
        if (extraDoc.RootElement.ValueKind == JsonValueKind.Array && extraDoc.RootElement.GetArrayLength() > 0)
            throw new InvalidOperationException("El hilo supera el límite de 500 elementos por sección.");
        return results;
    }

    private async Task<JsonDocument> GetJsonAsync(string url, string? githubToken, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        req.Headers.UserAgent.ParseAdd("Diario-de-decisiones/0.3");
        if (!string.IsNullOrWhiteSpace(githubToken))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", githubToken.Trim());

        using var res = await _http.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode)
        {
            var code = (int)res.StatusCode;
            if (res.StatusCode == HttpStatusCode.Unauthorized)
                throw new InvalidOperationException("GITHUB_TOKEN no es válido o ha caducado (HTTP 401).");
            if (res.StatusCode == HttpStatusCode.NotFound)
                throw new InvalidOperationException("No se encontró el hilo o repositorio en GitHub. Comprueba la URL o configura GITHUB_TOKEN si es privado.");
            if (res.StatusCode == HttpStatusCode.TooManyRequests ||
                (res.StatusCode == HttpStatusCode.Forbidden &&
                 res.Headers.TryGetValues("X-RateLimit-Remaining", out var rem) &&
                 rem.FirstOrDefault() == "0"))
            {
                throw new InvalidOperationException($"GitHub rechazó la solicitud por límite de tasa (HTTP {code}). Configura GITHUB_TOKEN en Ajustes o inténtalo más tarde.");
            }
            throw new InvalidOperationException($"GitHub respondió con HTTP {code}.");
        }

        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }

    private static ThreadMessage BuildMessage(JsonElement item, string ev)
    {
        var author = item.TryGetProperty("user", out var u) && u.ValueKind == JsonValueKind.Object
            ? GetString(u, "login")
            : "";
        var date = GetString(item, "submitted_at");
        if (string.IsNullOrEmpty(date))
            date = GetString(item, "created_at");
        return new ThreadMessage
        {
            Author = author,
            Text = GetString(item, "body"),
            Url = GetString(item, "html_url"),
            Event = ev,
            Date = date,
        };
    }

    private static string GetString(JsonElement obj, string prop)
    {
        return obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? ""
            : "";
    }
}
