using System.Text;

namespace SuperSearch;

public sealed class QueryProfile
{
    public string Raw { get; init; } = "";
    public string Lower { get; init; } = "";
    public string[] Terms { get; init; } = Array.Empty<string>();
    public bool HasCjk { get; init; }

    public static QueryProfile Build(string query)
    {
        var lower = query.Trim().ToLowerInvariant();
        var terms = new List<string>(12);
        var current = new StringBuilder(16);
        bool hasCjk = false;

        void Flush()
        {
            if (current.Length == 0) return;
            var word = current.ToString();
            current.Clear();
            if (word.Length < 2) return;
            if (Ranker.IsStopWord(word)) return;
            terms.Add(word);
        }

        for (int i = 0; i < lower.Length; i++)
        {
            char c = lower[i];

            if (Ranker.IsCjk(c))
            {
                hasCjk = true;
                Flush();

                int start = i;
                while (i + 1 < lower.Length && Ranker.IsCjk(lower[i + 1])) i++;
                int length = i - start + 1;
                var run = lower.AsSpan(start, length);

                if (length <= 4) terms.Add(run.ToString());
                for (int j = 0; j + 1 < length; j++)
                {
                    var pair = run.Slice(j, 2).ToString();
                    if (!Ranker.IsStopWord(pair)) terms.Add(pair);
                }
                continue;
            }

            if (char.IsLetterOrDigit(c))
            {
                current.Append(c);
                continue;
            }

            Flush();
        }
        Flush();

        var unique = new List<string>(terms.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var term in terms)
            if (seen.Add(term)) unique.Add(term);

        if (unique.Count == 0 && lower.Length > 0) unique.Add(lower);

        return new QueryProfile
        {
            Raw = query,
            Lower = lower,
            Terms = unique.ToArray(),
            HasCjk = hasCjk
        };
    }
}

public static class Ranker
{
    static readonly HashSet<string> Stop = new(StringComparer.Ordinal)
    {
        "the", "a", "an", "and", "or", "of", "to", "in", "on", "for", "with", "is", "are",
        "was", "were", "be", "by", "at", "from", "as", "that", "this", "it", "its", "how",
        "what", "why", "when", "where", "which", "who", "www", "com", "http", "https",
        "的", "了", "和", "是", "在", "有", "就", "不", "也", "都", "而", "及", "与",
        "着", "或", "之", "为", "以", "于", "上", "下", "等", "我", "你", "他", "她",
        "它", "这", "那", "一个", "什么", "怎么", "如何", "为什么", "可以", "还是"
    };

    static readonly Dictionary<string, double> Authority = new(StringComparer.Ordinal)
    {
        ["github.com"] = 3.2,
        ["stackoverflow.com"] = 3.4,
        ["developer.mozilla.org"] = 3.2,
        ["learn.microsoft.com"] = 3.0,
        ["docs.microsoft.com"] = 2.8,
        ["wikipedia.org"] = 2.4,
        ["arxiv.org"] = 3.0,
        ["medium.com"] = 1.6,
        ["dev.to"] = 1.5,
        ["zhihu.com"] = 1.4,
        ["juejin.cn"] = 1.4,
        ["csdn.net"] = 0.6,
        ["cloud.tencent.com"] = 1.3,
        ["segmentfault.com"] = 1.2,
        ["infoq.cn"] = 1.3,
        ["oschina.net"] = 1.1,
        ["runoob.com"] = 1.0,
        ["python.org"] = 2.6,
        ["dotnet.microsoft.com"] = 2.8,
        ["nuget.org"] = 2.2,
        ["npmjs.com"] = 2.2,
        ["pypi.org"] = 2.2,
        ["openai.com"] = 2.4
    };

    static readonly string[] Junk =
    {
        "pinterest.", "quora.", "answers.", "wikihow.", "zhidao.baidu.",
        "wenwen.sogou.", "tieba.baidu.", "douban.com/group", "haosou.com",
        "so.com/link", "fanyi.baidu.com", "v2ex.com/t/", "jianshu.com/p/",
        "baijiahao.baidu.com", "toutiao.com", "bilibili.com/video"
    };

    static readonly string[] Trusted =
    {
        "github.com", "stackoverflow.com", "docs.", "developer.mozilla.org",
        "wikipedia.org", "learn.microsoft.com", "arxiv.org", "medium.com",
        "python.org", "dotnet.microsoft.com", "npmjs.com", "pypi.org"
    };

    public static bool IsCjk(char c) =>
        (c >= 0x4E00 && c <= 0x9FFF) || (c >= 0x3400 && c <= 0x4DBF) ||
        (c >= 0xF900 && c <= 0xFAFF);

    public static bool IsStopWord(string word) => Stop.Contains(word);

    public static void Score(List<SearchResult> list, string query)
    {
        if (list.Count == 0) return;

        var profile = QueryProfile.Build(query);

        if (list.Count >= 32)
            Parallel.For(0, list.Count, i => list[i].Score = ScoreOne(list[i], profile));
        else
            for (int i = 0; i < list.Count; i++) list[i].Score = ScoreOne(list[i], profile);
    }

    static double ScoreOne(SearchResult result, QueryProfile query)
    {
        var title = result.Title.ToLowerInvariant();
        var snippet = result.Snippet.ToLowerInvariant();
        var url = result.Url.ToLowerInvariant();
        var host = result.Host.ToLowerInvariant();

        double score = 0;
        int hits = 0;

        foreach (var term in query.Terms)
        {
            if (title.Contains(term, StringComparison.Ordinal))
            {
                score += 3.4;
                hits++;
                int at = title.IndexOf(term, StringComparison.Ordinal);
                if (at <= 12) score += 1.1;
            }
            else if (snippet.Contains(term, StringComparison.Ordinal))
            {
                score += 1.15;
                hits++;
            }
            else if (url.Contains(term, StringComparison.Ordinal))
            {
                score += 0.85;
                hits++;
            }
        }

        if (query.Terms.Length > 0)
            score += 5.2 * hits / query.Terms.Length;

        if (query.Lower.Length >= 2)
        {
            if (title.Contains(query.Lower, StringComparison.Ordinal)) score += 8.5;
            else if (snippet.Contains(query.Lower, StringComparison.Ordinal)) score += 3.6;
        }

        foreach (var pair in Authority)
        {
            if (!host.EndsWith(pair.Key, StringComparison.Ordinal)) continue;
            score += pair.Value;
            break;
        }

        if (host.EndsWith(".edu", StringComparison.Ordinal) ||
            host.EndsWith(".edu.cn", StringComparison.Ordinal) ||
            host.EndsWith(".gov", StringComparison.Ordinal) ||
            host.EndsWith(".gov.cn", StringComparison.Ordinal))
            score += 1.8;

        foreach (var trust in Trusted)
        {
            if (!url.Contains(trust, StringComparison.Ordinal)) continue;
            score += 1.4;
            break;
        }

        foreach (var junk in Junk)
        {
            if (!url.Contains(junk, StringComparison.Ordinal)) continue;
            score -= 7.5;
            break;
        }

        score += DepthFactor(url);
        score += FreshnessBonus(title, snippet);
        score += LanguageBonus(query.HasCjk, title, snippet);

        if (result.Snippet.Length < 45) score -= 1.4;
        else if (result.Snippet.Length > 90) score += 0.5;

        if (result.Title.Length > 95) score -= 0.7;
        if (result.Title.Length < 8) score -= 0.8;

        if (result.Page > 0) score += Math.Max(0, 3 - result.Page) * 0.35;

        return score;
    }

    static double DepthFactor(string url)
    {
        int slashes = 0;
        for (int i = 8; i < url.Length; i++)
            if (url[i] == '/') slashes++;

        if (slashes <= 1) return 0.6;
        if (slashes >= 6) return -0.9;
        return 0.2;
    }

    static double FreshnessBonus(string title, string snippet)
    {
        if (title.Contains("2026", StringComparison.Ordinal) ||
            snippet.Contains("2026", StringComparison.Ordinal))
            return 1.4;

        if (title.Contains("2025", StringComparison.Ordinal) ||
            snippet.Contains("2025", StringComparison.Ordinal))
            return 0.9;

        return 0;
    }

    static double LanguageBonus(bool queryHasCjk, string title, string snippet)
    {
        if (!queryHasCjk) return 0;

        for (int i = 0; i < title.Length; i++)
            if (IsCjk(title[i])) return 1.2;

        for (int i = 0; i < snippet.Length; i++)
            if (IsCjk(snippet[i])) return 0.6;

        return 0;
    }

    public static bool IsJunk(SearchResult result)
    {
        var url = result.Url.ToLowerInvariant();
        foreach (var junk in Junk)
            if (url.Contains(junk, StringComparison.Ordinal)) return true;
        return false;
    }

    public static List<SearchResult> Top(IReadOnlyList<SearchResult> list, int count)
    {
        if (list.Count == 0 || count <= 0) return new List<SearchResult>();

        var queue = new PriorityQueue<SearchResult, double>(list.Count);
        foreach (var item in list) queue.Enqueue(item, -item.Score);

        var result = new List<SearchResult>(Math.Min(count, list.Count));
        while (queue.Count > 0 && result.Count < count) result.Add(queue.Dequeue());
        return result;
    }
}
