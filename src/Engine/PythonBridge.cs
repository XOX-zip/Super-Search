using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SuperSearch;

public sealed record PyRank(int[] Order, double[] Scores);
public sealed record PyFilter(int[] Order);
public sealed record PySummary(string Text);

public sealed class PythonBridge : IDisposable
{
    const int DefaultTimeout = 20000;

    readonly Config _cfg;
    readonly SemaphoreSlim _gate = new(1, 1);

    Process? _process;
    StreamWriter? _input;
    StreamReader? _output;
    int _sequence;
    bool _broken;
    DateTime _retryAfter = DateTime.MinValue;

    public PythonBridge(Config cfg) => _cfg = cfg;

    public string? LastError { get; private set; }

    public string? Version { get; private set; }

    public bool Enabled => _cfg.UsePythonEngine;

    public bool Available =>
        _cfg.UsePythonEngine && _process is { HasExited: false } && !_broken;

    public async Task<bool> ProbeAsync(CancellationToken ct = default)
    {
        if (!_cfg.UsePythonEngine) return false;

        var response = await CallAsync("ping", new { }, 12000, ct).ConfigureAwait(false);
        if (response is null) return false;

        try
        {
            if (response.Value.TryGetProperty("version", out var version))
                Version = version.GetString();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<PyRank?> RankAsync(
        string query, IReadOnlyList<SearchResult> docs, int top, CancellationToken ct)
    {
        if (!_cfg.UsePythonEngine || docs.Count == 0) return null;

        var payload = new
        {
            query,
            top,
            docs = docs.Select((d, i) => new { i, t = d.Title, u = d.Url, s = d.Snippet })
        };

        var response = await CallAsync("rank", payload, DefaultTimeout, ct).ConfigureAwait(false);
        if (response is null) return null;

        try
        {
            if (!response.Value.TryGetProperty("order", out var orderNode)) return null;
            if (!response.Value.TryGetProperty("scores", out var scoreNode)) return null;

            var order = new List<int>(orderNode.GetArrayLength());
            foreach (var item in orderNode.EnumerateArray()) order.Add(item.GetInt32());

            var scores = new List<double>(scoreNode.GetArrayLength());
            foreach (var item in scoreNode.EnumerateArray()) scores.Add(item.GetDouble());

            if (order.Count != scores.Count || order.Count == 0) return null;
            return new PyRank(order.ToArray(), scores.ToArray());
        }
        catch
        {
            return null;
        }
    }

    public async Task<PyFilter?> FilterAsync(
        string query, IReadOnlyList<SearchResult> docs, Config cfg, CancellationToken ct)
    {
        if (!_cfg.UsePythonEngine || docs.Count == 0) return null;

        var payload = new
        {
            query,
            endpoint = cfg.AiEndpoint,
            key = cfg.AiKey,
            model = cfg.AiModel,
            docs = docs.Select((d, i) => new { i, t = d.Title, u = d.Url, s = d.Snippet })
        };

        var response = await CallAsync("filter", payload, 45000, ct).ConfigureAwait(false);
        if (response is null) return null;

        try
        {
            if (!response.Value.TryGetProperty("order", out var orderNode)) return null;

            var order = new List<int>(orderNode.GetArrayLength());
            foreach (var item in orderNode.EnumerateArray()) order.Add(item.GetInt32());
            return order.Count == 0 ? null : new PyFilter(order.ToArray());
        }
        catch
        {
            return null;
        }
    }

    public async Task<PySummary?> SummarizeAsync(
        string query, IReadOnlyList<SearchResult> docs, CancellationToken ct)
    {
        if (!_cfg.UsePythonEngine || docs.Count == 0) return null;

        var payload = new
        {
            query,
            docs = docs.Select((d, i) => new { i, t = d.Title, u = d.Url, s = d.Snippet })
        };

        var response = await CallAsync("summarize", payload, 15000, ct).ConfigureAwait(false);
        if (response is null) return null;

        try
        {
            if (!response.Value.TryGetProperty("summary", out var node)) return null;

            var text = node.GetString();
            return string.IsNullOrWhiteSpace(text) ? null : new PySummary(text);
        }
        catch
        {
            return null;
        }
    }

    async Task<JsonElement?> CallAsync(
        string command, object payload, int timeoutMs, CancellationToken ct)
    {
        if (!_cfg.UsePythonEngine) return null;
        if (_broken && DateTime.UtcNow < _retryAfter) return null;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!await EnsureStartedAsync(ct).ConfigureAwait(false)) return null;

            var node = JsonSerializer.SerializeToNode(payload) as JsonObject ?? new JsonObject();
            node["id"] = ++_sequence;
            node["cmd"] = command;

            try
            {
                await _input!.WriteLineAsync(node.ToJsonString()).ConfigureAwait(false);
                await _input!.FlushAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Fail("写入引擎失败: " + ex.Message);
                return null;
            }

            for (int attempt = 0; attempt < 4; attempt++)
            {
                string? line;
                try
                {
                    var read = _output!.ReadLineAsync(ct).AsTask();
                    line = await read.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), ct)
                        .ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    Fail("引擎响应超时");
                    return null;
                }

                if (line is null)
                {
                    Fail("引擎进程已退出");
                    return null;
                }

                if (line.Length == 0 || line[0] != '{') continue;

                JsonDocument document;
                try
                {
                    document = JsonDocument.Parse(line);
                }
                catch
                {
                    continue;
                }

                using (document)
                {
                    var root = document.RootElement;
                    if (root.TryGetProperty("ok", out var ok) && !ok.GetBoolean())
                    {
                        LastError = root.TryGetProperty("error", out var err) ? err.GetString() : "未知错误";
                        return null;
                    }
                    return root.Clone();
                }
            }

            Fail("引擎返回了无法识别的数据");
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Fail(ex.Message);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    async Task<bool> EnsureStartedAsync(CancellationToken ct)
    {
        if (_process is { HasExited: false }) return true;

        Kill();
        _broken = false;

        var script = FindScript();
        if (script is null)
        {
            Fail("找不到 python/ss_engine.py");
            return false;
        }

        foreach (var (file, prefix) in Candidates())
        {
            Process? process = null;
            try
            {
                var start = new ProcessStartInfo(file)
                {
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = new UTF8Encoding(false),
                    StandardErrorEncoding = new UTF8Encoding(false),
                    StandardInputEncoding = new UTF8Encoding(false),
                    WorkingDirectory = Path.GetDirectoryName(script)!
                };

                foreach (var arg in prefix) start.ArgumentList.Add(arg);
                start.ArgumentList.Add("-X");
                start.ArgumentList.Add("utf8");
                start.ArgumentList.Add(script);
                start.ArgumentList.Add("--serve");
                start.Environment["PYTHONUTF8"] = "1";
                start.Environment["PYTHONIOENCODING"] = "utf-8";

                process = Process.Start(start);
                if (process is null) continue;

                process.ErrorDataReceived += (_, _) => { };
                process.BeginErrorReadLine();

                var reader = process.StandardOutput;
                string? hello;
                try
                {
                    hello = await reader.ReadLineAsync(ct).AsTask()
                        .WaitAsync(TimeSpan.FromSeconds(12), ct).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    process.Kill(true);
                    process.Dispose();
                    LastError = "Python 引擎启动超时";
                    continue;
                }

                if (hello is null || !hello.Contains("\"ready\"", StringComparison.Ordinal))
                {
                    process.Kill(true);
                    process.Dispose();
                    LastError = "Python 引擎未返回握手信息";
                    continue;
                }

                _process = process;
                _output = reader;
                _input = process.StandardInput;
                _input.AutoFlush = false;

                try
                {
                    using var handshake = JsonDocument.Parse(hello);
                    if (handshake.RootElement.TryGetProperty("version", out var version))
                        Version = version.GetString();
                }
                catch
                {
                }

                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                try
                {
                    process?.Kill(true);
                    process?.Dispose();
                }
                catch
                {
                }
            }
        }

        Fail(LastError ?? "未找到可用的 Python 运行时");
        return false;
    }

    void Fail(string message)
    {
        LastError = message;
        _broken = true;
        _retryAfter = DateTime.UtcNow.AddSeconds(30);
        Kill();
    }

    void Kill()
    {
        try
        {
            if (_process is { HasExited: false }) _process.Kill(true);
        }
        catch
        {
        }

        _process?.Dispose();
        _process = null;
        _input = null;
        _output = null;
    }

    static string? FindScript()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "python", "ss_engine.py"),
            Path.Combine(Environment.CurrentDirectory, "python", "ss_engine.py"),
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "python", "ss_engine.py")
        };

        foreach (var path in candidates)
            if (File.Exists(path)) return Path.GetFullPath(path);

        return null;
    }

    static IEnumerable<(string File, string[] Prefix)> Candidates()
    {
        yield return ("python", Array.Empty<string>());
        yield return ("python3", Array.Empty<string>());
        yield return ("py", new[] { "-3" });

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var root = Path.Combine(local, "Programs", "Python");
        if (Directory.Exists(root))
        {
            string[] dirs;
            try
            {
                dirs = Directory.GetDirectories(root);
            }
            catch
            {
                dirs = Array.Empty<string>();
            }

            foreach (var dir in dirs)
            {
                var exe = Path.Combine(dir, "python.exe");
                if (File.Exists(exe)) yield return (exe, Array.Empty<string>());
            }
        }
    }

    public void Dispose()
    {
        Kill();
        _gate.Dispose();
    }
}
