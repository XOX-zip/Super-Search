using System.Runtime.InteropServices;
using System.Text;
using System.Windows;

namespace SuperSearch;

static class Cli
{
    const int AttachParentProcess = -1;

    public static void Run(Config cfg, string[] args)
    {
        Prepare();

        var engine = new SearchEngine(cfg);
        try
        {
            var (query, options, json) = Parse(args, cfg);

            if (query.Length > 0)
            {
                Task.Run(() => SearchAsync(engine, query, options, json)).GetAwaiter().GetResult();
                return;
            }

            Task.Run(() => ReplAsync(engine, cfg)).GetAwaiter().GetResult();
        }
        finally
        {
            engine.Dispose();
            Application.Current.Shutdown();
        }
    }

    static void Prepare()
    {
        try
        {
            if (!Console.IsOutputRedirected)
            {
                if (!AttachConsole(AttachParentProcess)) AllocConsole();
            }
        }
        catch
        {
        }

        try
        {
            Console.OutputEncoding = Encoding.UTF8;
            Console.InputEncoding = Encoding.UTF8;
            Console.Title = "SS - Super Search";
        }
        catch
        {
        }
    }

    static async Task ReplAsync(SearchEngine engine, Config cfg)
    {
        Console.WriteLine();
        Console.WriteLine("SS - Super Search  ·  CLI 模式");
        Console.WriteLine("直接输入关键词回车；参数 -n 数量 / -site 域名 / -noai / -json");
        Console.WriteLine("命令 /config /exit");
        Console.WriteLine(cfg.HasAi ? "AI: " + cfg.AiModel : "AI: 未配置（本地排序）");
        Console.WriteLine("Python: " + (cfg.UsePythonEngine ? "启用" : "关闭"));
        Console.WriteLine();

        while (true)
        {
            Console.Write("SS> ");
            var line = Console.ReadLine();
            if (line is null) break;

            line = line.Trim();
            if (line.Length == 0) continue;
            if (line is "/exit" or "exit" or "quit") break;

            if (line is "/config")
            {
                PrintConfig(cfg);
                continue;
            }

            var (query, options, json) = Parse(Split(line).ToArray(), cfg);
            if (query.Length == 0)
            {
                Console.WriteLine("没看到搜索词。");
                continue;
            }

            await SearchAsync(engine, query, options, json);
            Console.WriteLine();
        }
    }

    static async Task SearchAsync(SearchEngine engine, string query, SearchOptions options, bool json)
    {
        try
        {
            var outcome = await engine.SearchAsync(query, options, CancellationToken.None);

            if (outcome.Results.Count == 0)
            {
                Console.WriteLine(outcome.Notice ?? "没有结果。");
                if (outcome.DebugPath is { } path) Console.WriteLine("原始响应: " + path);
                return;
            }

            if (json)
            {
                var payload = outcome.Results.Select(item => new
                {
                    title = item.Title,
                    url = item.Url,
                    snippet = item.Snippet,
                    host = item.Host,
                    score = Math.Round(item.Score, 2),
                    page = item.Page,
                    ai = item.FromAi
                });

                Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(payload, Json.Indented));
            }
            else
            {
                int index = 1;
                foreach (var item in outcome.Results)
                {
                    Console.WriteLine();
                    Console.WriteLine($"{index++}. {item.Title}");
                    Console.WriteLine("   " + item.Url);
                    if (item.Snippet.Length > 0)
                        Console.WriteLine("   " + HtmlText.Truncate(item.Snippet, 220));
                    Console.WriteLine($"   [评分 {item.Score:F1} · 第 {item.Page} 页{(item.FromAi ? " · AI" : "")}]");
                }
            }

            var stats = outcome.Stats;
            Console.WriteLine();
            Console.WriteLine(stats.CacheHit
                ? $"缓存命中 · 共 {stats.TotalMs:F0} ms"
                : $"抓取 {stats.FetchMs:F0} ms · 排序 {stats.RankMs:F0} ms · AI {stats.AiMs:F0} ms · 共 {stats.TotalMs:F0} ms · {stats.RankEngine}");

            if (outcome.Notice is { } notice) Console.WriteLine(notice);
        }
        catch (Exception ex)
        {
            Console.WriteLine("出错: " + ex.Message);
        }
    }

    static void PrintConfig(Config cfg)
    {
        Console.WriteLine("  配置文件    " + Config.FilePath);
        Console.WriteLine("  主题        " + cfg.ThemeMode);
        Console.WriteLine("  默认条数    " + cfg.DefaultLimit);
        Console.WriteLine("  抓取页数    " + cfg.MaxPages);
        Console.WriteLine("  缓存        " + cfg.CacheSeconds + " 秒");
        Console.WriteLine("  Python      " + (cfg.UsePythonEngine ? "启用" : "关闭"));
        Console.WriteLine("  AI          " + (cfg.HasAi ? $"{cfg.AiModel} @ {cfg.AiEndpoint}" : "未配置"));
    }

    static (string Query, SearchOptions Options, bool Json) Parse(string[] args, Config cfg)
    {
        var options = new SearchOptions
        {
            Limit = cfg.DefaultLimit,
            FilterJunk = cfg.FilterJunk,
            Dedupe = cfg.Dedupe
        };

        var words = new List<string>();
        bool json = false;
        string? site = null;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "-n":
                    if (i + 1 < args.Length && int.TryParse(args[i + 1], out var limit))
                    {
                        options.Limit = Math.Clamp(limit, 1, 50);
                        i++;
                    }
                    break;
                case "-site":
                    if (i + 1 < args.Length) site = args[++i];
                    break;
                case "-noai":
                    options.NoAi = true;
                    break;
                case "-json":
                    json = true;
                    break;
                case "--cli":
                case "-cli":
                    break;
                default:
                    words.Add(args[i]);
                    break;
            }
        }

        options.Site = site;
        var query = string.Join(' ', words);
        if (site is { Length: > 0 }) query += " site:" + site;

        return (query, options, json);
    }

    static IEnumerable<string> Split(string line)
    {
        var buffer = new StringBuilder();
        bool quoted = false;

        foreach (char c in line)
        {
            if (c == '"')
            {
                quoted = !quoted;
                continue;
            }

            if (c == ' ' && !quoted)
            {
                if (buffer.Length > 0)
                {
                    yield return buffer.ToString();
                    buffer.Clear();
                }
                continue;
            }

            buffer.Append(c);
        }

        if (buffer.Length > 0) yield return buffer.ToString();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AttachConsole(int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AllocConsole();
}
