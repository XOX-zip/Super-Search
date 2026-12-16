namespace SuperSearch;

public sealed class SearchResult
{
    public SearchResult(string title, string url, string snippet)
    {
        Title = title;
        Url = url;
        Snippet = snippet;
        Host = ParseHost(url);
    }

    public string Title { get; }
    public string Url { get; }
    public string Snippet { get; }
    public string Host { get; set; }
    public double Score { get; set; }
    public int Page { get; set; }
    public bool FromAi { get; set; }

    static string ParseHost(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri)) return uri.Host;
        return "";
    }
}
