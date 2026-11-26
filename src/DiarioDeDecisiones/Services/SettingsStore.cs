using System.IO;
using System.Text;
using System.Text.Json;
using DiarioDeDecisiones.Models;

namespace DiarioDeDecisiones.Services;

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public string SettingsPath { get; }
    public string DefaultJournalPath { get; }

    public SettingsStore()
    {
        var baseDir = AppContext.BaseDirectory;
        var portableCandidate = Path.Combine(baseDir, "diario.settings.json");
        var localAppData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Diario de decisiones");

        if (IsDirectoryWritable(baseDir))
        {
            SettingsPath = portableCandidate;
            DefaultJournalPath = Path.Combine(baseDir, "diario-decisiones.json");
        }
        else
        {
            Directory.CreateDirectory(localAppData);
            SettingsPath = Path.Combine(localAppData, "diario.settings.json");
            DefaultJournalPath = Path.Combine(localAppData, "diario-decisiones.json");
        }
    }

    public AppSettings Load()
    {
        AppSettings settings;
        try
        {
            if (File.Exists(SettingsPath))
            {
                var raw = File.ReadAllText(SettingsPath, Encoding.UTF8);
                settings = JsonSerializer.Deserialize<AppSettings>(raw, JsonOptions) ?? new AppSettings();
            }
            else
            {
                settings = new AppSettings();
            }
        }
        catch
        {
            settings = new AppSettings();
        }

        ApplyEnvDefaults(settings);
        return settings;
    }

    public void Save(AppSettings settings)
    {
        var dir = Path.GetDirectoryName(SettingsPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        var temp = SettingsPath + ".tmp";
        File.WriteAllText(temp, json, Encoding.UTF8);
        File.Move(temp, SettingsPath, overwrite: true);
    }

    public void RecordRecent(AppSettings settings, string filePath)
    {
        var full = Path.GetFullPath(filePath);
        settings.LastJournalPath = full;
        settings.RecentJournals.RemoveAll(e => string.Equals(e.Path, full, StringComparison.OrdinalIgnoreCase));
        settings.RecentJournals.Insert(0, new RecentJournalEntry
        {
            Path = full,
            LastOpenedUtc = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
        });
        if (settings.RecentJournals.Count > 10)
            settings.RecentJournals.RemoveRange(10, settings.RecentJournals.Count - 10);
        Save(settings);
    }

    private static void ApplyEnvDefaults(AppSettings settings)
    {
        var dotEnv = LoadDotEnv(Path.Combine(AppContext.BaseDirectory, ".env"));
        string GetEnv(string key)
        {
            var process = Environment.GetEnvironmentVariable(key);
            if (!string.IsNullOrWhiteSpace(process))
                return process.Trim();
            return dotEnv.TryGetValue(key, out var val) ? val.Trim() : "";
        }

        if (string.IsNullOrWhiteSpace(settings.ServerUrl))
        {
            var envServer = GetEnv("DIARIO_SERVER_URL");
            if (!string.IsNullOrWhiteSpace(envServer))
            {
                settings.ServerUrl = envServer;
                settings.StorageMode = "RemoteServer";
            }
        }
        if (string.IsNullOrWhiteSpace(settings.GitHubTokenProtected))
        {
            var gh = GetEnv("GITHUB_TOKEN");
            if (!string.IsNullOrWhiteSpace(gh))
                settings.GitHubTokenProtected = DpapiHelper.Protect(gh);
        }
        if (string.IsNullOrWhiteSpace(settings.ToretoUrl))
        {
            var tu = GetEnv("DIARIO_TORETO_URL");
            if (!string.IsNullOrWhiteSpace(tu))
                settings.ToretoUrl = tu;
        }
        if (string.IsNullOrWhiteSpace(settings.ToretoTokenProtected))
        {
            var tt = GetEnv("DIARIO_TORETO_TOKEN");
            if (string.IsNullOrWhiteSpace(tt))
                tt = DpapiHelper.TryReadLegacyToretoDpapiToken();
            if (!string.IsNullOrWhiteSpace(tt))
                settings.ToretoTokenProtected = DpapiHelper.Protect(tt);
        }
        if (string.IsNullOrWhiteSpace(settings.OpenAiApiKeyProtected))
        {
            var key = GetEnv("OPENAI_API_KEY");
            if (!string.IsNullOrWhiteSpace(key))
                settings.OpenAiApiKeyProtected = DpapiHelper.Protect(key);
        }
        var model = GetEnv("DIARIO_AI_MODEL");
        if (!string.IsNullOrWhiteSpace(model) && settings.OpenAiModel == "gpt-4.1-mini")
            settings.OpenAiModel = model;
        var baseUrl = GetEnv("OPENAI_BASE_URL");
        if (!string.IsNullOrWhiteSpace(baseUrl) && settings.OpenAiBaseUrl == "https://api.openai.com/v1")
            settings.OpenAiBaseUrl = baseUrl;
    }

    private static Dictionary<string, string> LoadDotEnv(string path)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path))
            return values;
        try
        {
            foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#'))
                    continue;
                var sep = line.IndexOf('=');
                if (sep <= 0)
                    continue;
                var key = line[..sep].Trim();
                var val = line[(sep + 1)..].Trim();
                if (val.Length >= 2 && val[0] == val[^1] && (val[0] == '"' || val[0] == '\''))
                    val = val[1..^1];
                if (key.Length > 0)
                    values[key] = val;
            }
        }
        catch { }
        return values;
    }

    private static bool IsDirectoryWritable(string dir)
    {
        try
        {
            var probe = Path.Combine(dir, ".diario_write_test_" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
