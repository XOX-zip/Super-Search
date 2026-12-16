using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SuperSearch;

public enum AppTheme
{
    Dark,
    Light,
    System
}

public class Config
{
    public bool Configured { get; set; }
    public string? AiEndpoint { get; set; }
    public string? AiKey { get; set; }
    public string? AiModel { get; set; }
    public int DefaultLimit { get; set; } = 10;
    public string Theme { get; set; } = nameof(AppTheme.System);
    public bool UsePythonEngine { get; set; } = true;
    public string? PythonPath { get; set; }
    public int MaxPages { get; set; } = 1;
    public int CacheSeconds { get; set; } = 180;
    public bool FilterJunk { get; set; } = true;
    public bool Dedupe { get; set; } = true;
    public double WindowWidth { get; set; }
    public double WindowHeight { get; set; }

    [JsonIgnore]
    public bool HasAi => !string.IsNullOrWhiteSpace(AiEndpoint) && !string.IsNullOrWhiteSpace(AiKey);

    [JsonIgnore]
    public AppTheme ThemeMode
    {
        get => Enum.TryParse<AppTheme>(Theme, true, out var value) ? value : AppTheme.System;
        set => Theme = value.ToString();
    }

    [JsonIgnore]
    public static string? LastWarning { get; private set; }

    internal static IEnumerable<string> CandidateDirs()
    {
        yield return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SS");
        yield return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SS");
        yield return Path.Combine(AppContext.BaseDirectory, "SS");
        yield return Path.Combine(Path.GetTempPath(), "SS");
    }

    internal static string Dir => CandidateDirs().First();

    internal static string FilePath => Path.Combine(Dir, "config.json");

    internal static string LibraryPath => Path.Combine(Dir, "library.json");

    public static Config Load()
    {
        LastWarning = null;
        foreach (var dir in CandidateDirs())
        {
            var path = Path.Combine(dir, "config.json");
            try
            {
                if (!File.Exists(path)) continue;

                var loaded = JsonSerializer.Deserialize<Config>(File.ReadAllText(path), Json.Options);
                if (loaded is not null) return loaded.Normalized();
            }
            catch (Exception ex)
            {
                LastWarning = "配置读取失败 (" + path + "): " + ex.Message;
            }
        }
        return new Config().Normalized();
    }

    public Config Normalized()
    {
        DefaultLimit = Math.Clamp(DefaultLimit, 1, 50);
        MaxPages = Math.Clamp(MaxPages, 1, 4);
        CacheSeconds = Math.Clamp(CacheSeconds, 0, 3600);
        if (!Enum.TryParse<AppTheme>(Theme, true, out _)) Theme = nameof(AppTheme.System);
        return this;
    }

    public bool Save()
    {
        var json = JsonSerializer.Serialize(this, Json.Indented);

        foreach (var dir in CandidateDirs())
        {
            try
            {
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "config.json"), json);
                return true;
            }
            catch
            {
            }
        }
        return false;
    }
}

internal static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static readonly JsonSerializerOptions Indented = new(Options) { WriteIndented = true };
}
