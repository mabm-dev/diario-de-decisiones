using System.Text.Json;
using System.Text.Json.Serialization;

namespace DiarioDeDecisiones.Models;

public sealed class JournalDocument
{
    [JsonPropertyName("version")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("exported_at")]
    public string ExportedAt { get; set; } = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");

    [JsonPropertyName("cards")]
    public List<DecisionCard> Cards { get; set; } = new();
}

public sealed class DecisionCard
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("reason")]
    public string Reason { get; set; } = "";

    [JsonPropertyName("status")]
    public string Status { get; set; } = "pendiente";

    [JsonPropertyName("published")]
    [JsonConverter(typeof(FlexibleBoolConverter))]
    public bool Published { get; set; }

    [JsonPropertyName("updated_at")]
    public string UpdatedAt { get; set; } = "";

    [JsonPropertyName("evidence")]
    public List<string> Evidence { get; set; } = new();

    [JsonPropertyName("tags")]
    public List<string> Tags { get; set; } = new();

    [JsonPropertyName("superseded_by")]
    public int? SupersededBy { get; set; }

    [JsonPropertyName("source")]
    public ThreadSource Source { get; set; } = new();

    [JsonIgnore]
    public string RepoLabel => string.IsNullOrWhiteSpace(Source.Repo) ? "demo" : Source.Repo;

    [JsonIgnore]
    public string Subtitle
    {
        get
        {
            var kind = Source.Tipo switch
            {
                "pull_request" => "PR",
                "issue" => "Issue",
                "manual" => "Manual",
                _ => "Demo",
            };
            var updated = UpdatedAt.Length >= 10 ? " · " + UpdatedAt[..10] : "";
            var tagHint = Tags.Count > 0 ? " · #" + string.Join(" #", Tags.Take(3)) : "";
            return $"{RepoLabel} · {kind} #{Source.Numero}{updated}{tagHint}";
        }
    }

    [JsonIgnore]
    public string StageLabel => Published ? "Publicada" : "Por revisar";
}

public sealed class ThreadSource
{
    [JsonPropertyName("tipo")]
    public string Tipo { get; set; } = "issue";

    [JsonPropertyName("numero")]
    public int Numero { get; set; }

    [JsonPropertyName("uid")]
    public string Uid { get; set; } = "";

    [JsonPropertyName("repo")]
    public string Repo { get; set; } = "";

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("titulo")]
    public string? LegacyTitle { get; set; }

    [JsonPropertyName("url")]
    public string Url { get; set; } = "";

    [JsonPropertyName("state")]
    public string State { get; set; } = "";

    [JsonPropertyName("state_reason")]
    public string StateReason { get; set; } = "";

    [JsonPropertyName("mensajes")]
    [JsonConverter(typeof(FlexibleMessageListConverter))]
    public List<ThreadMessage> Mensajes { get; set; } = new();

    [JsonIgnore]
    public bool IsGitHub => !string.IsNullOrWhiteSpace(Url);

    [JsonIgnore]
    public bool IsManual => !IsGitHub && (Tipo == "manual" || !string.IsNullOrWhiteSpace(Uid));

    [JsonIgnore]
    public string DisplayTitle => !string.IsNullOrWhiteSpace(Title) ? Title : (LegacyTitle ?? "");
}

public sealed class ThreadMessage
{
    [JsonPropertyName("author")]
    public string Author { get; set; } = "";

    [JsonPropertyName("text")]
    public string Text { get; set; } = "";

    [JsonPropertyName("url")]
    public string Url { get; set; } = "";

    [JsonPropertyName("event")]
    public string Event { get; set; } = "";

    [JsonPropertyName("date")]
    public string Date { get; set; } = "";

    [JsonIgnore]
    public string ShortDate => Date.Length >= 16 ? Date[..16].Replace('T', ' ') : Date;

    [JsonIgnore]
    public string HeaderText
    {
        get
        {
            var who = string.IsNullOrWhiteSpace(Author) ? "GitHub" : Author;
            var ev = string.IsNullOrWhiteSpace(Event) ? "" : $" · {Event}";
            var dt = string.IsNullOrWhiteSpace(ShortDate) ? "" : $" · {ShortDate}";
            return $"{who}{ev}{dt}";
        }
    }
}

public sealed class AiProposal
{
    public string Title { get; init; } = "";
    public string Reason { get; init; } = "";
    public string Status { get; init; } = "pendiente";
    public List<string> Evidence { get; init; } = new();
}

public sealed class RecentJournalEntry
{
    public string Path { get; set; } = "";
    public string LastOpenedUtc { get; set; } = "";
}

public sealed class AppSettings
{
    public string StorageMode { get; set; } = "LocalFile"; // "LocalFile" | "RemoteServer"
    public string LastJournalPath { get; set; } = "";
    public string ServerUrl { get; set; } = "";
    public string ServerUser { get; set; } = "admin";
    public string ServerPasswordProtected { get; set; } = "";
    public string GitHubTokenProtected { get; set; } = "";
    public string ToretoUrl { get; set; } = "";
    public string ToretoTokenProtected { get; set; } = "";
    public string OpenAiApiKeyProtected { get; set; } = "";
    public string OpenAiModel { get; set; } = "gpt-4.1-mini";
    public string OpenAiBaseUrl { get; set; } = "https://api.openai.com/v1";
    public List<string> WatchedRepos { get; set; } = new();
    public int WatchedReposLimit { get; set; } = 5;
    public List<RecentJournalEntry> RecentJournals { get; set; } = new();
}

public sealed class FlexibleBoolConverter : JsonConverter<bool>
{
    public override bool Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return reader.TokenType switch
        {
            JsonTokenType.True => true,
            JsonTokenType.False => false,
            JsonTokenType.Number => reader.TryGetInt64(out var n) && n != 0,
            _ => false,
        };
    }

    public override void Write(Utf8JsonWriter writer, bool value, JsonSerializerOptions options)
    {
        writer.WriteBooleanValue(value);
    }
}

public sealed class FlexibleMessageListConverter : JsonConverter<List<ThreadMessage>>
{
    public override List<ThreadMessage> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var list = new List<ThreadMessage>();
        if (reader.TokenType != JsonTokenType.StartArray)
            return list;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                list.Add(new ThreadMessage { Author = "Demo", Text = reader.GetString() ?? "" });
            }
            else if (reader.TokenType == JsonTokenType.StartObject)
            {
                using var doc = JsonDocument.ParseValue(ref reader);
                var root = doc.RootElement;
                list.Add(new ThreadMessage
                {
                    Author = root.TryGetProperty("author", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() ?? "" : "",
                    Text = root.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "",
                    Url = root.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() ?? "" : "",
                    Event = root.TryGetProperty("event", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : "",
                    Date = root.TryGetProperty("date", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() ?? "" : "",
                });
            }
            else
            {
                reader.Skip();
            }
        }
        return list;
    }

    public override void Write(Utf8JsonWriter writer, List<ThreadMessage> value, JsonSerializerOptions options)
    {
        JsonSerializer.Serialize(writer, value, options);
    }
}
