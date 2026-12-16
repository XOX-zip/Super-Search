using System.IO;
using System.Net;
using System.Net.Http;

namespace SuperSearch;

public sealed record FetchBatch(
    List<SearchResult> Results,
    int Pages,
    string? DebugPath,
    string? Error);

sealed record PageResult(List<SearchResult> Results, string? Html, string? Error);

public sealed class BingFetcher
{
    const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 Edg/131.0.0.0";

    static readonly HttpClient Http = CreateHttp();
    static readonly string[] Hosts = { "https://www.bing.com", "https://cn.bing.com" };

    static HttpClient CreateHttp()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = 12,
            ConnectTimeout = TimeSpan.FromSeconds(8),
            EnableMultipleHttp2Connections = true
        };

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(16),
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };

        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        client.DefaultRequestHeaders.Accept.ParseAdd(
            "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9,en;q=0.8");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Cache-Control", "no-cache");
        return client;
    }

    public async Task<FetchBatch> FetchAsync(string query, int pages, CancellationToken ct)
    {
        pages = Math.Clamp(pages, 1, 4);

        var tasks = new Task<PageResult>[pages];
        for (int i = 0; i < pages; i++)
            tasks[i] = FetchPageAsync(query, i, ct);

        var done = await Task.WhenAll(tasks).ConfigureAwait(false);

        if (pages > 1)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in done[0].Results) seen.Add(item.Url);

            for (int i = 1; i < done.Length; i++)
            {
                int duplicates = 0;
                foreach (var item in done[i].Results)
                    if (seen.Contains(item.Url)) duplicates++;

                bool mirrored = done[i].Results.Count > 0 &&
                                duplicates * 2 >= done[i].Results.Count;

                if (done[i].Results.Count == 0 || mirrored)
                {
                    await Task.Delay(240, ct).ConfigureAwait(false);
                    var retry = await FetchPageAsync(query, i, ct).ConfigureAwait(false);
                    if (retry.Results.Count > 0) done[i] = retry;
                }

                foreach (var item in done[i].Results) seen.Add(item.Url);
            }
        }

        var results = new List<SearchResult>(pages * 12);
        string? error = null;
        string? html = null;

        foreach (var page in done)
        {
            results.AddRange(page.Results);
            error ??= page.Error;
            html ??= page.Html;
        }

        string? debug = null;
        if (results.Count == 0)
        {
            if (html is not null) debug = SaveDebug(html);
            error ??= "没有解析到结果条目";
        }

        return new FetchBatch(results, pages, debug, error);
    }

    async Task<PageResult> FetchPageAsync(string query, int page, CancellationToken ct)
    {
        string? error = null;

        foreach (var host in Hosts)
        {
            try
            {
                var url = $"{host}/search?q={Uri.EscapeDataString(query)}" +
                          $"&first={1 + page * 10}&count=10&mkt=zh-CN&setlang=zh-Hans&form=QBRE";

                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Referrer = new Uri(host + "/");

                using var response = await Http
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    error = $"Bing 返回 HTTP {(int)response.StatusCode}";
                    continue;
                }

                var html = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var parsed = Parse(html, page);

                if (parsed.Count > 0) return new PageResult(parsed, null, null);

                error = "页面里没有搜索结果块";
                if (host == Hosts[^1]) return new PageResult(parsed, html, error);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
        }

        return new PageResult(new List<SearchResult>(), null, error);
    }

    static List<SearchResult> Parse(string html, int page)
    {
        var results = new List<SearchResult>(12);
        ReadOnlySpan<char> span = html.AsSpan();
        int cursor = 0;

        while (cursor < span.Length)
        {
            int rel = span[cursor..].IndexOf("class=\"b_algo", StringComparison.Ordinal);
            if (rel < 0) break;

            int classStart = cursor + rel;
            int blockStart = FindBlockStart(span, classStart);
            if (blockStart < 0)
            {
                cursor = classStart + 12;
                continue;
            }

            int blockEnd = FindBlockEnd(span, blockStart);
            var block = span[blockStart..blockEnd];
            cursor = Math.Max(blockEnd, classStart + 1);

            var classValue = SliceAttribute(block);
            if (classValue.Contains("b_ad", StringComparison.Ordinal)) continue;
            if (classValue.Contains("b_algoBigWiki", StringComparison.Ordinal)) continue;

            var item = ParseBlock(block, page);
            if (item is not null) results.Add(item);
        }

        return results;
    }

    static SearchResult? ParseBlock(ReadOnlySpan<char> block, int page)
    {
        int h2 = block.IndexOf("<h2".AsSpan(), StringComparison.Ordinal);
        if (h2 < 0) return null;

        var head = block[h2..];
        int h2End = head.IndexOf("</h2>".AsSpan(), StringComparison.Ordinal);
        if (h2End > 0) head = head[..h2End];

        int anchor = head.IndexOf("<a".AsSpan(), StringComparison.Ordinal);
        if (anchor < 0) return null;

        var anchorSpan = head[anchor..];
        int hrefIndex = anchorSpan.IndexOf("href=\"".AsSpan(), StringComparison.Ordinal);
        if (hrefIndex < 0) return null;

        int valueStart = hrefIndex + 6;
        int valueEnd = anchorSpan[valueStart..].IndexOf('"');
        if (valueEnd < 0) return null;

        string href = WebUtility.HtmlDecode(anchorSpan.Slice(valueStart, valueEnd).ToString());
        if (href.Length == 0) return null;

        int textStart = valueStart + valueEnd;
        int tagEnd = anchorSpan[textStart..].IndexOf('>');
        if (tagEnd < 0) return null;
        textStart += tagEnd + 1;

        int closeAnchor = anchorSpan[textStart..].IndexOf("</a>".AsSpan(), StringComparison.Ordinal);
        var titleSpan = closeAnchor > 0 ? anchorSpan.Slice(textStart, closeAnchor) : anchorSpan[textStart..];

        string title = HtmlText.Inner(titleSpan);
        if (title.Length == 0) return null;

        href = Normalize(href);
        if (href.Length == 0) return null;
        if (href.Contains("bing.com/search?", StringComparison.OrdinalIgnoreCase)) return null;
        if (href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)) return null;

        string snippet = HtmlText.TrimTail(ExtractSnippet(block, h2));

        return new SearchResult(title, href, snippet) { Page = page + 1 };
    }

    static string ExtractSnippet(ReadOnlySpan<char> block, int h2)
    {
        var tail = block[h2..];

        int p = tail.IndexOf("<p".AsSpan(), StringComparison.Ordinal);
        if (p >= 0)
        {
            var area = tail[p..];
            int gt = area.IndexOf('>');
            int end = area.IndexOf("</p>".AsSpan(), StringComparison.Ordinal);
            if (gt > 0 && end > gt)
            {
                var text = HtmlText.Inner(area[(gt + 1)..end]);
                if (text.Length > 0) return text;
            }
        }

        int caption = tail.IndexOf("b_caption".AsSpan(), StringComparison.Ordinal);
        if (caption >= 0)
        {
            var area = tail[caption..];
            int gt = area.IndexOf('>');
            int end = area.IndexOf("</div>".AsSpan(), StringComparison.Ordinal);
            if (gt > 0 && end > gt)
            {
                var text = HtmlText.Inner(area[(gt + 1)..end]);
                if (text.Length > 0) return text;
            }
        }

        var fallback = HtmlText.Inner(tail);
        return fallback.Length > 240 ? fallback[..240] : fallback;
    }

    static ReadOnlySpan<char> SliceAttribute(ReadOnlySpan<char> block)
    {
        int start = block.IndexOf("class=\"".AsSpan(), StringComparison.Ordinal);
        if (start < 0) return ReadOnlySpan<char>.Empty;

        start += 7;
        int end = block[start..].IndexOf('"');
        if (end < 0) return ReadOnlySpan<char>.Empty;

        return block.Slice(start, end);
    }

    static int FindBlockStart(ReadOnlySpan<char> span, int before)
    {
        int limit = before;

        while (limit > 0)
        {
            int at = span[..limit].LastIndexOf("<li".AsSpan(), StringComparison.Ordinal);
            if (at < 0) return -1;

            char next = at + 3 < span.Length ? span[at + 3] : '>';
            if (next == '>' || next == ' ' || next == '\t' || next == '\r' || next == '\n')
                return at;

            limit = at;
        }

        return -1;
    }

    static int FindBlockEnd(ReadOnlySpan<char> span, int start)
    {
        int depth = 0;
        int cursor = start + 3;

        while (cursor < span.Length)
        {
            int openRel = span[cursor..].IndexOf("<li".AsSpan(), StringComparison.Ordinal);
            int closeRel = span[cursor..].IndexOf("</li>".AsSpan(), StringComparison.Ordinal);

            if (closeRel < 0) return span.Length;

            if (openRel >= 0 && openRel < closeRel)
            {
                int at = cursor + openRel;
                char next = at + 3 < span.Length ? span[at + 3] : '>';

                if (next == '>' || next == ' ' || next == '\t' || next == '\r' || next == '\n')
                {
                    depth++;
                    cursor = at + 3;
                    continue;
                }

                cursor = at + 3;
                continue;
            }

            int closeAt = cursor + closeRel;
            if (depth == 0) return Math.Min(span.Length, closeAt + 5);

            depth--;
            cursor = closeAt + 5;
        }

        return span.Length;
    }

    static string Normalize(string href)
    {
        if (href.StartsWith('/')) href = "https://www.bing.com" + href;

        href = UnwrapRedirect(href);
        if (href.Length == 0) return "";

        if (!Uri.TryCreate(href, UriKind.Absolute, out var uri)) return "";
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return "";

        var builder = new UriBuilder(uri) { Fragment = "" };
        if (builder.Query.Length > 1)
        {
            var kept = new List<string>();
            foreach (var pair in builder.Query[1..].Split('&'))
            {
                if (pair.Length == 0) continue;

                var key = pair.Split('=')[0].ToLowerInvariant();
                if (key.StartsWith("utm_") || key is "fbclid" or "gclid" or "spm" or "ref_src") continue;
                kept.Add(pair);
            }
            builder.Query = string.Join('&', kept);
        }

        var value = builder.Uri.GetComponents(
            UriComponents.HttpRequestUrl, UriFormat.UriEscaped);
        return value;
    }

    static string UnwrapRedirect(string href)
    {
        if (!href.Contains("bing.com/ck/a", StringComparison.OrdinalIgnoreCase)) return href;

        int index = href.IndexOf("u=a1", StringComparison.OrdinalIgnoreCase);
        if (index < 0) return "";

        int start = index + 4;
        int end = href.IndexOf('&', start);
        var encoded = end > 0 ? href[start..end] : href[start..];
        if (encoded.Length == 0) return "";

        try
        {
            encoded = encoded.Replace('-', '+').Replace('_', '/');
            int pad = encoded.Length % 4;
            if (pad != 0) encoded += new string('=', 4 - pad);

            var bytes = Convert.FromBase64String(encoded);
            return System.Text.Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            return "";
        }
    }

    static string? SaveDebug(string html)
    {
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "ss_bing_debug.html");
            File.WriteAllText(path, html);
            return path;
        }
        catch
        {
            return null;
        }
    }
}
