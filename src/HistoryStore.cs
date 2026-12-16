using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SuperSearch;

public sealed class HistoryEntry
{
    public string Query { get; set; } = "";
    public DateTime At { get; set; }

    [JsonIgnore]
    public string When => Relative(At);

    public static string Relative(DateTime at)
    {
        var span = DateTime.Now - at;
        if (span.TotalSeconds < 60) return "刚刚";
        if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes} 分钟前";
        if (span.TotalHours < 24) return $"{(int)span.TotalHours} 小时前";
        if (span.TotalDays < 2) return "昨天";
        if (span.TotalDays < 7) return $"{(int)span.TotalDays} 天前";
        return at.ToString("MM-dd");
    }
}

public sealed class FavoriteEntry
{
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
    public string Snippet { get; set; } = "";
    public DateTime At { get; set; }

    [JsonIgnore]
    public string Host
    {
        get
        {
            try { return new Uri(Url).Host; }
            catch { return Url; }
        }
    }

    [JsonIgnore]
    public string When => HistoryEntry.Relative(At);
}

sealed class LibraryFile
{
    public List<HistoryEntry> History { get; set; } = new();
    public List<FavoriteEntry> Favorites { get; set; } = new();
}

public sealed class HistoryStore
{
    const int MaxHistory = 200;
    const int MaxFavorites = 500;

    public ObservableCollection<HistoryEntry> History { get; } = new();

    public ObservableCollection<FavoriteEntry> Favorites { get; } = new();

    public static HistoryStore Load()
    {
        var store = new HistoryStore();
        try
        {
            if (!File.Exists(Config.LibraryPath)) return store;

            var data = JsonSerializer.Deserialize<LibraryFile>(
                File.ReadAllText(Config.LibraryPath), Json.Options);
            if (data is null) return store;

            foreach (var item in data.History) store.History.Add(item);
            foreach (var item in data.Favorites) store.Favorites.Add(item);
        }
        catch
        {
        }
        return store;
    }

    public void AddQuery(string query)
    {
        query = query.Trim();
        if (query.Length == 0) return;

        for (int i = History.Count - 1; i >= 0; i--)
            if (string.Equals(History[i].Query, query, StringComparison.OrdinalIgnoreCase))
                History.RemoveAt(i);

        History.Insert(0, new HistoryEntry { Query = query, At = DateTime.Now });

        while (History.Count > MaxHistory) History.RemoveAt(History.Count - 1);
        Save();
    }

    public void Remove(HistoryEntry entry)
    {
        History.Remove(entry);
        Save();
    }

    public void ClearHistory()
    {
        History.Clear();
        Save();
    }

    public bool IsFavorite(string url)
    {
        foreach (var item in Favorites)
            if (string.Equals(item.Url, url, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public bool ToggleFavorite(SearchResult result, string? snippet)
    {
        for (int i = 0; i < Favorites.Count; i++)
        {
            if (!string.Equals(Favorites[i].Url, result.Url, StringComparison.OrdinalIgnoreCase)) continue;

            Favorites.RemoveAt(i);
            Save();
            return false;
        }

        Favorites.Insert(0, new FavoriteEntry
        {
            Title = result.Title,
            Url = result.Url,
            Snippet = snippet ?? result.Snippet,
            At = DateTime.Now
        });

        while (Favorites.Count > MaxFavorites) Favorites.RemoveAt(Favorites.Count - 1);
        Save();
        return true;
    }

    public void Remove(FavoriteEntry entry)
    {
        Favorites.Remove(entry);
        Save();
    }

    public void ClearFavorites()
    {
        Favorites.Clear();
        Save();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Config.Dir);
            var data = new LibraryFile
            {
                History = History.ToList(),
                Favorites = Favorites.ToList()
            };
            File.WriteAllText(Config.LibraryPath,
                JsonSerializer.Serialize(data, Json.Indented));
        }
        catch
        {
        }
    }
}
