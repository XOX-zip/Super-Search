using System.Diagnostics;

namespace SuperSearch;

public sealed record EngineStats(
    int Pages,
    int Raw,
    int Kept,
    double FetchMs,
    double RankMs,
    double AiMs,
    double TotalMs,
    bool CacheHit,
    string RankEngine,
    string AiMode);

public sealed record SearchOutcome(
    List<SearchResult> Results,
    bool AiUsed,
    bool AiFailed,
    bool AiConfigured,
    string? Notice,
    string? DebugPath,
    EngineStats Stats);

public sealed record SummaryOutcome(string? Text, string Source);

public sealed class SearchEngine : IDisposable
{
    readonly Config _cfg;
    readonly BingFetcher _fetcher = new();
    readonly SearchCache _cache = new();
    readonly PythonBridge _python;

    bool _aiDown;

    public SearchEngine(Config cfg)
    {
        _cfg = cfg;
        _python = new PythonBridge(cfg);
    }

    public PythonBridge Python => _python;

    public bool AiDown => _aiDown;

    public void ResetAiState() => _aiDown = false;

    public void ClearCache() => _cache.Clear();

    public async Task<SearchOutcome> SearchAsync(
        string query, SearchOptions options, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        int pages = Math.Clamp(_cfg.MaxPages, 1, 4);
        string aiTag = _cfg.HasAi ? "ai:" + (_cfg.AiModel ?? "") : "none";
        string key = SearchCache.Key(query, options, pages, aiTag);

        if (options.UseCache && _cfg.CacheSeconds > 0 &&
            _cache.TryGet(key, _cfg.CacheSeconds, out var cached))
        {
            return new SearchOutcome(
                new List<SearchResult>(cached.Results),
                cached.AiUsed, cached.AiFailed, cached.AiConfigured, cached.Notice, cached.DebugPath,
                new EngineStats(pages, cached.Raw, cached.Results.Count, 0, 0, 0,
                    watch.Elapsed.TotalMilliseconds, true, cached.RankEngine,
                    cached.AiUsed ? "ai" : "local"));
        }

        var fetch = await _fetcher.FetchAsync(query, pages, ct).ConfigureAwait(false);
        double fetchMs = watch.Elapsed.TotalMilliseconds;

        if (fetch.Results.Count == 0)
        {
            var notice = fetch.Error is null ? "没找到结果，换个关键词试试。" : "抓取失败：" + fetch.Error;
            return new SearchOutcome(
                new List<SearchResult>(), false, _aiDown, _cfg.HasAi, notice, fetch.DebugPath,
                new EngineStats(pages, 0, 0, fetchMs, 0, 0, watch.Elapsed.TotalMilliseconds,
                    false, "none", "none"));
        }

        var merged = options.Dedupe ? Dedupe(fetch.Results) : fetch.Results;

        Ranker.Score(merged, query);
        string rankEngine = "dotnet";

        if (_python.Enabled && merged.Count > 0)
        {
            var rankTask = _python.RankAsync(query, merged, Math.Max(options.Limit * 3, 24), ct);
            try
            {
                var ranked = await rankTask
                    .WaitAsync(TimeSpan.FromMilliseconds(1200), ct).ConfigureAwait(false);

                if (ranked is not null && ApplyPythonScores(merged, ranked)) rankEngine = "python";
            }
            catch (TimeoutException)
            {
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            }
        }

        double rankMs = watch.Elapsed.TotalMilliseconds - fetchMs;

        var ordered = merged.ToArray();
        Array.Sort(ordered, (a, b) => b.Score.CompareTo(a.Score));

        var candidates = ordered.Where(item => !options.FilterJunk || !Ranker.IsJunk(item)).ToList();
        if (candidates.Count == 0) candidates = ordered.ToList();

        var shown = Ranker.Top(candidates, options.Limit);

        bool aiUsed = false;
        bool aiFailed = false;
        double aiMs = 0;
        string? aiNotice = null;

        if (_cfg.HasAi && !options.NoAi && !_aiDown && candidates.Count > 0)
        {
            var aiWatch = Stopwatch.StartNew();
            var pool = Ranker.Top(candidates, Math.Max(options.Limit * 3, 20));
            List<SearchResult>? picked = null;
            bool pythonPicked = false;

            if (_python.Enabled)
            {
                var filtered = await _python.FilterAsync(query, pool, _cfg, ct).ConfigureAwait(false);
                if (filtered is not null)
                {
                    picked = MapPicked(pool, filtered.Order);
                    pythonPicked = picked.Count > 0;
                }
            }

            if (!pythonPicked)
                picked = await AiClient.FilterAsync(_cfg, query, pool, ct).ConfigureAwait(false);

            aiMs = aiWatch.Elapsed.TotalMilliseconds;

            if (picked is { Count: > 0 })
            {
                aiUsed = true;
                shown = picked.Take(options.Limit).ToList();
            }
            else
            {
                _aiDown = true;
                aiFailed = true;
                aiNotice = "AI 没响应，本次与后续搜索改用本地排序；可在设置里重新配置。";
            }
        }
        else if (!_cfg.HasAi && !options.NoAi)
        {
            aiNotice = "未接入 AI，使用本地 BM25 排序（点右上角设置可接入）。";
        }

        if (shown.Count == 0) shown = Ranker.Top(ordered, options.Limit);

        double totalMs = watch.Elapsed.TotalMilliseconds;

        if (shown.Count > 0)
        {
            _cache.Set(key, new CacheEntry
            {
                Raw = fetch.Results.Count,
                Results = new List<SearchResult>(shown),
                AiUsed = aiUsed,
                AiFailed = aiFailed,
                AiConfigured = _cfg.HasAi,
                Notice = aiNotice,
                DebugPath = fetch.DebugPath,
                RankEngine = rankEngine
            });
        }

        return new SearchOutcome(
            shown, aiUsed, aiFailed, _cfg.HasAi, aiNotice, fetch.DebugPath,
            new EngineStats(pages, fetch.Results.Count, shown.Count, fetchMs, rankMs, aiMs,
                totalMs, false, rankEngine, aiUsed ? "ai" : "local"));
    }

    public async Task<SummaryOutcome> SummarizeAsync(
        string query, IReadOnlyList<SearchResult> results, CancellationToken ct)
    {
        if (results.Count == 0) return new SummaryOutcome(null, "none");

        if (_python.Enabled)
        {
            var summary = await _python.SummarizeAsync(query, results, ct).ConfigureAwait(false);
            if (summary is not null) return new SummaryOutcome(summary.Text, "python");
        }

        if (_cfg.HasAi)
        {
            var text = await AiClient.SummarizeAsync(_cfg, query, results, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(text)) return new SummaryOutcome(text, "ai");
        }

        return new SummaryOutcome(null, "none");
    }

    static List<SearchResult> MapPicked(List<SearchResult> pool, int[] order)
    {
        var picked = new List<SearchResult>(order.Length);
        var seen = new HashSet<int>();

        foreach (int index in order)
        {
            if (index < 0 || index >= pool.Count || !seen.Add(index)) continue;

            var item = pool[index];
            item.FromAi = true;
            picked.Add(item);
        }

        return picked;
    }

    static bool ApplyPythonScores(List<SearchResult> docs, PyRank rank)
    {
        if (rank.Order.Length != rank.Scores.Length || rank.Order.Length == 0) return false;

        int applied = 0;
        for (int i = 0; i < rank.Order.Length; i++)
        {
            int index = rank.Order[i];
            if (index < 0 || index >= docs.Count) continue;

            docs[index].Score = rank.Scores[i];
            applied++;
        }

        return applied > 0;
    }

    static List<SearchResult> Dedupe(List<SearchResult> input)
    {
        var output = new List<SearchResult>(input.Count);
        var urls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var titles = new HashSet<string>(StringComparer.Ordinal);

        foreach (var item in input)
        {
            var canonical = CanonicalUrl(item.Url);
            if (!urls.Add(canonical)) continue;

            var titleKey = TitleKey(item.Title);
            if (titleKey.Length >= 14 && !titles.Add(titleKey)) continue;

            output.Add(item);
        }

        return output;
    }

    static string CanonicalUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return url.Trim().TrimEnd('/');

        var host = uri.Host.ToLowerInvariant();
        if (host.StartsWith("www.", StringComparison.Ordinal)) host = host[4..];

        var path = uri.AbsolutePath.TrimEnd('/');
        return host + path + uri.Query;
    }

    static string TitleKey(string title)
    {
        Span<char> buffer = stackalloc char[96];
        int length = 0;

        foreach (char c in title)
        {
            if (length >= buffer.Length) break;
            if (!char.IsLetterOrDigit(c)) continue;
            buffer[length++] = char.ToLowerInvariant(c);
        }

        return new string(buffer[..length]);
    }

    public void Dispose() => _python.Dispose();
}
