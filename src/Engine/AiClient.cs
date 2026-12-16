using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace SuperSearch;

public static class AiClient
{
    static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        MaxConnectionsPerServer = 8
    })
    {
        Timeout = TimeSpan.FromSeconds(45)
    };

    public static async Task<bool> PingAsync(Config cfg, CancellationToken ct = default)
    {
        if (!cfg.HasAi) return false;

        try
        {
            using var request = Build(cfg, new object[]
            {
                new Dictionary<string, string> { ["role"] = "user", ["content"] = "ping" }
            }, 8, 0.0);

            using var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<List<SearchResult>?> FilterAsync(
        Config cfg, string query, List<SearchResult> pool, CancellationToken ct = default)
    {
        if (!cfg.HasAi || pool.Count == 0) return null;

        var prompt = new StringBuilder(4096);
        prompt.AppendLine("搜索词: " + query);
        prompt.AppendLine("下面是候选结果。挑出真正相关的，按相关度从高到低排序，最多 10 条。");
        prompt.AppendLine("只输出 JSON: {\"order\":[0,3,1]}，数字是下面方括号里的索引。无关的直接不要。");
        prompt.AppendLine();

        for (int i = 0; i < pool.Count; i++)
        {
            var item = pool[i];
            prompt.Append('[').Append(i).Append("] ").AppendLine(item.Title);
            prompt.Append("    ").AppendLine(item.Url);
            if (item.Snippet.Length > 0)
                prompt.Append("    ").AppendLine(HtmlText.Truncate(item.Snippet, 150));
        }

        try
        {
            using var request = Build(cfg, new object[]
            {
                new Dictionary<string, string>
                {
                    ["role"] = "system",
                    ["content"] = "你是搜索结果筛选器。只输出 JSON，不要解释。"
                },
                new Dictionary<string, string> { ["role"] = "user", ["content"] = prompt.ToString() }
            }, 700, 0.0);

            using var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;

            using var document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));

            var content = ReadContent(document.RootElement);
            if (content.Length == 0) return null;

            using var inner = JsonDocument.Parse(ExtractJson(content));
            if (!inner.RootElement.TryGetProperty("order", out var order)) return null;

            var picked = new List<SearchResult>();
            var seen = new HashSet<int>();

            foreach (var element in order.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Number) continue;

                int index = element.GetInt32();
                if (index < 0 || index >= pool.Count || !seen.Add(index)) continue;

                var result = pool[index];
                result.FromAi = true;
                picked.Add(result);
            }

            return picked.Count > 0 ? picked : null;
        }
        catch
        {
            return null;
        }
    }

    public static async Task<string?> SummarizeAsync(
        Config cfg, string query, IReadOnlyList<SearchResult> docs, CancellationToken ct = default)
    {
        if (!cfg.HasAi || docs.Count == 0) return null;

        var prompt = new StringBuilder(4096);
        prompt.AppendLine("搜索词: " + query);
        prompt.AppendLine("根据下面的网页标题与摘要，用中文写一段 3-5 句的要点总结，不要编造，不要用 Markdown。");
        prompt.AppendLine();

        for (int i = 0; i < docs.Count && i < 8; i++)
        {
            var item = docs[i];
            prompt.Append(i + 1).Append(". ").AppendLine(item.Title);
            if (item.Snippet.Length > 0) prompt.Append("   ").AppendLine(HtmlText.Truncate(item.Snippet, 200));
        }

        try
        {
            using var request = Build(cfg, new object[]
            {
                new Dictionary<string, string> { ["role"] = "user", ["content"] = prompt.ToString() }
            }, 500, 0.3);

            using var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;

            using var document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));

            var content = ReadContent(document.RootElement);
            return string.IsNullOrWhiteSpace(content) ? null : content.Trim();
        }
        catch
        {
            return null;
        }
    }

    static string ReadContent(JsonElement root)
    {
        try
        {
            if (!root.TryGetProperty("choices", out var choices)) return "";
            if (choices.GetArrayLength() == 0) return "";

            var message = choices[0].GetProperty("message");
            return message.GetProperty("content").GetString() ?? "";
        }
        catch
        {
            return "";
        }
    }

    static string ExtractJson(string text)
    {
        int start = text.IndexOf('{');
        int end = text.LastIndexOf('}');
        return start >= 0 && end > start ? text[start..(end + 1)] : text;
    }

    static HttpRequestMessage Build(Config cfg, object[] messages, int maxTokens, double temperature)
    {
        var url = cfg.AiEndpoint!.TrimEnd('/') + "/chat/completions";
        var json = JsonSerializer.Serialize(new
        {
            model = cfg.AiModel ?? "gpt-4o-mini",
            messages,
            max_tokens = maxTokens,
            temperature
        });

        var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfg.AiKey);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return request;
    }
}
