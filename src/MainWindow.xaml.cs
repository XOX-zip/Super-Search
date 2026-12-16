using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;

namespace SuperSearch;

public partial class MainWindow : Window
{
    enum StatusKind { Info, Warn, Success, Danger }

    readonly Config _cfg;
    readonly HistoryStore _library;
    readonly SearchEngine _engine;
    readonly ObservableCollection<ResultRow> _rows = new();
    readonly ObservableCollection<SideItem> _sideItems = new();

    CancellationTokenSource? _cts;
    DispatcherTimer? _toastTimer;
    ResultRow? _selected;
    string _lastQuery = "";
    string? _detailSummary;
    bool _busy;
    bool _ready;
    bool _sideFavorites;
    bool _hadAi;
    int _sort;

    internal MainWindow(Config cfg, HistoryStore library)
    {
        _cfg = cfg;
        _library = library;

        InitializeComponent();

        ThemeManager.Attach(this);
        _engine = new SearchEngine(cfg);
        _hadAi = cfg.HasAi;

        var work = SystemParameters.WorkArea;
        double width = cfg.WindowWidth > 900 ? cfg.WindowWidth : 1180;
        double height = cfg.WindowHeight > 560 ? cfg.WindowHeight : 760;
        Width = Math.Min(width, work.Width - 40);
        Height = Math.Min(height, work.Height - 40);

        ResultsList.ItemsSource = _rows;
        SideList.ItemsSource = _sideItems;

        LimitBox.Text = cfg.DefaultLimit.ToString();
        DedupeToggle.IsChecked = cfg.Dedupe;
        JunkToggle.IsChecked = cfg.FilterJunk;
        AiToggle.IsChecked = cfg.HasAi;

        _ready = true;

        RefreshSide();
        UpdateThemeUi();
        UpdateAiState();
        UpdateEnginePill();
        SetStatus("就绪 · 输入关键词开始", StatusKind.Info);

        if (Config.LastWarning is { } warning) SetStatus(warning, StatusKind.Warn);

        Loaded += async (_, _) =>
        {
            QueryBox.Focus();
            await ProbeEngineAsync();
        };
    }

    async Task ProbeEngineAsync()
    {
        if (!_cfg.UsePythonEngine) return;

        EnginePillText.Text = "引擎检测中";
        EngineDot.Fill = (Brush)FindResource("WarnBrush");

        await _engine.Python.ProbeAsync();
        UpdateEnginePill();
    }

    async void SearchButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            _cts?.Cancel();
            return;
        }

        var query = QueryBox.Text.Trim();
        if (query.Length == 0)
        {
            SetStatus("先输入搜索词。", StatusKind.Warn);
            QueryBox.Focus();
            return;
        }

        await RunSearchAsync(query);
    }

    async Task RunSearchAsync(string query)
    {
        if (!int.TryParse(LimitBox.Text.Trim(), out var limit)) limit = _cfg.DefaultLimit;
        limit = Math.Clamp(limit, 1, 50);
        LimitBox.Text = limit.ToString();

        var site = SiteBox.Text.Trim();
        var options = new SearchOptions
        {
            Limit = limit,
            NoAi = AiToggle.IsChecked != true,
            Site = site.Length > 0 ? site : null,
            FilterJunk = JunkToggle.IsChecked == true,
            Dedupe = DedupeToggle.IsChecked == true
        };

        var fullQuery = site.Length > 0 ? query + " site:" + site : query;
        _lastQuery = query;

        var cts = new CancellationTokenSource();
        _cts = cts;
        SetBusy(true);

        _rows.Clear();
        ClearDetail();
        SetCount(null);
        FinishSummary();
        ShowEmpty("正在搜索…", "并行抓取 + 本地排序，通常在几百毫秒内返回。");
        SetStatus(options.NoAi || !_cfg.HasAi
            ? "检索中 · 多线程抓取 + 本地排序"
            : "检索中 · 抓取后交给 AI 精筛", StatusKind.Info);
        PerfText.Text = "";

        try
        {
            var outcome = await _engine.SearchAsync(fullQuery, options, cts.Token);
            Fill(outcome);
            if (outcome.Results.Count > 0)
            {
                _library.AddQuery(query);
                RefreshSide();
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            SetStatus("已取消。", StatusKind.Warn);
            ShowEmpty("已取消", "换个关键词再试试。");
        }
        catch (Exception ex)
        {
            var message = ex is TaskCanceledException
                ? "请求超时（16 秒），网络可能不通。"
                : "抓取失败：" + ex.Message;
            SetStatus(message, StatusKind.Danger);
            ShowEmpty("抓取失败", message);
        }
        finally
        {
            _cts = null;
            cts.Dispose();
            SetBusy(false);
            UpdateEnginePill();
        }
    }

    void Fill(SearchOutcome outcome)
    {
        _rows.Clear();
        ClearDetail();

        if (outcome.Results.Count == 0)
        {
            SetCount(null);
            var description = outcome.Notice ?? "换个说法再试。";
            if (outcome.DebugPath is { } path) description += "\n原始响应已保存到 " + path;
            ShowEmpty("没有找到结果", description);
            SetStatus(outcome.Notice ?? "没有结果。", StatusKind.Warn);
            PerfText.Text = FormatPerf(outcome.Stats);
            return;
        }

        int index = 1;
        foreach (var item in outcome.Results) _rows.Add(new ResultRow(item, index++));

        HideEmpty();
        SetCount(outcome.Results.Count);
        ApplySort();
        ResultsList.SelectedIndex = 0;

        var engine = outcome.Stats.CacheHit
            ? "缓存命中"
            : outcome.Stats.RankEngine == "python" ? "Python 引擎" : "C# 引擎";
        var mode = outcome.AiUsed ? "AI 精筛" : "本地排序";

        if (outcome.Notice is { } notice)
            SetStatus(notice, outcome.AiFailed ? StatusKind.Warn : StatusKind.Info);
        else if (outcome.Stats.CacheHit)
            SetStatus($"完成 · 缓存命中 · {outcome.Results.Count} 条", StatusKind.Success);
        else
            SetStatus($"完成 · {mode} · {engine} · {outcome.Results.Count} 条", StatusKind.Success);

        PerfText.Text = FormatPerf(outcome.Stats);

        ResultsList.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(180)));
    }

    void SetCount(int? count)
    {
        if (count is null or 0)
        {
            CountText.Text = "";
            CountChip.Visibility = Visibility.Collapsed;
            return;
        }

        CountText.Text = count + " 条";
        CountChip.Visibility = Visibility.Visible;
    }

    static string FormatPerf(EngineStats stats)
    {
        var builder = new StringBuilder(96);
        if (stats.CacheHit) builder.Append("缓存 · ");
        builder.Append("抓取 ").Append(stats.FetchMs.ToString("F0")).Append(" ms");
        builder.Append(" · 排序 ").Append(stats.RankMs.ToString("F0")).Append(" ms");
        if (stats.AiMs > 0) builder.Append(" · AI ").Append(stats.AiMs.ToString("F0")).Append(" ms");
        builder.Append(" · 共 ").Append(stats.TotalMs.ToString("F0")).Append(" ms");
        return builder.ToString();
    }

    void ResultsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ResultsList.SelectedItem is not ResultRow row)
        {
            ClearDetail();
            return;
        }

        _selected = row;
        _detailSummary = null;
        DetailEmpty.Visibility = Visibility.Collapsed;
        DetailBody.Visibility = Visibility.Visible;
        DetailTitle.Text = row.Title;
        DetailHost.Text = row.Host;
        DetailUrl.Text = row.Url;
        DetailSnippet.Text = row.Snippet;
        DetailScore.Text = $"评分 {row.Result.Score:F1} · {row.PageText}";
        DetailSummaryPanel.Visibility = Visibility.Collapsed;
        DetailSummaryText.Text = "";
        UpdateFavButton();
    }

    void ResultsList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => OpenSelected();

    void DetailOpen_Click(object sender, RoutedEventArgs e) => OpenSelected();

    void OpenSelected()
    {
        if (_selected is null) return;
        OpenUrl(_selected.Url);
    }

    void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetStatus("打开链接失败：" + ex.Message, StatusKind.Danger);
        }
    }

    void DetailCopy_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        TryCopy(_selected.Url, "链接已复制到剪贴板。");
    }

    void CopyAll_Click(object sender, RoutedEventArgs e)
    {
        if (_rows.Count == 0)
        {
            Toast("还没有结果可以复制");
            return;
        }

        var builder = new StringBuilder(2048);
        foreach (var row in _rows)
            builder.AppendLine(row.Title).AppendLine(row.Url).AppendLine();

        TryCopy(builder.ToString(), "已复制全部结果。");
    }

    void TryCopy(string text, string message)
    {
        try
        {
            Clipboard.SetText(text);
            SetStatus(message, StatusKind.Success);
            Toast("已复制");
        }
        catch (Exception ex)
        {
            SetStatus("复制失败：" + ex.Message, StatusKind.Danger);
        }
    }

    void DetailFav_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;

        bool added = _library.ToggleFavorite(_selected.Result, _detailSummary);
        RefreshSide();
        UpdateFavButton();
        SetStatus(added ? "已加入收藏。" : "已取消收藏。", StatusKind.Success);
        Toast(added ? "已加入收藏" : "已取消收藏");
    }

    void UpdateFavButton()
    {
        if (_selected is null)
        {
            FavButton.IsEnabled = false;
            FavButton.Content = "收藏";
            return;
        }

        FavButton.IsEnabled = true;
        FavButton.Content = _library.IsFavorite(_selected.Url) ? "取消收藏" : "收藏";
    }

    async void DetailSummary_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            Toast("等当前搜索结束再试");
            return;
        }

        if (_rows.Count == 0)
        {
            Toast("还没有结果可以总结");
            return;
        }

        SummaryButton.IsEnabled = false;
        SetStatus("正在生成摘要…", StatusKind.Info);

        try
        {
            var docs = _rows.Take(8).Select(row => row.Result).ToList();
            var outcome = await _engine.SummarizeAsync(_lastQuery, docs, CancellationToken.None);

            if (outcome.Text is null)
            {
                SetStatus("摘要不可用：需要内置 Python 引擎，或配置好的 AI 接口。", StatusKind.Warn);
                Toast("摘要不可用");
                return;
            }

            _detailSummary = outcome.Text;
            DetailSummaryPanel.Visibility = Visibility.Visible;
            DetailSummaryText.Text = outcome.Text;
            SetStatus(outcome.Source == "python" ? "摘要完成 · Python 引擎" : "摘要完成 · AI",
                StatusKind.Success);
            Toast("摘要已生成");
        }
        catch (Exception ex)
        {
            SetStatus("摘要失败：" + ex.Message, StatusKind.Danger);
        }
        finally
        {
            SummaryButton.IsEnabled = true;
        }
    }

    void FinishSummary()
    {
        _detailSummary = null;
        DetailSummaryPanel.Visibility = Visibility.Collapsed;
        DetailSummaryText.Text = "";
    }

    void ClearDetail()
    {
        _selected = null;
        DetailBody.Visibility = Visibility.Collapsed;
        DetailEmpty.Visibility = Visibility.Visible;
        UpdateFavButton();
    }

    void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_rows.Count == 0)
        {
            Toast("还没有结果可以导出");
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "导出搜索结果",
            FileName = "ss-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".md",
            Filter = "Markdown (*.md)|*.md|JSON (*.json)|*.json|CSV (*.csv)|*.csv"
        };

        if (dialog.ShowDialog(this) != true) return;

        try
        {
            var path = dialog.FileName;
            var content = path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? BuildJson()
                : path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) ? BuildCsv()
                : BuildMarkdown();

            File.WriteAllText(path, content, new UTF8Encoding(true));
            SetStatus("已导出到 " + path, StatusKind.Success);
            Toast("导出完成");
        }
        catch (Exception ex)
        {
            SetStatus("导出失败：" + ex.Message, StatusKind.Danger);
        }
    }

    string BuildMarkdown()
    {
        var builder = new StringBuilder(4096);
        builder.Append("# ").AppendLine(_lastQuery);
        builder.AppendLine();
        builder.Append("> 导出时间 ").AppendLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
        builder.AppendLine();

        foreach (var row in _rows)
        {
            builder.Append("## ").AppendLine(row.Title);
            builder.AppendLine();
            builder.Append("- 链接：").AppendLine(row.Url);
            builder.Append("- 来源：").Append(row.Host)
                   .Append(" · 评分 ").AppendLine(row.Result.Score.ToString("F1"));
            builder.AppendLine();
            if (row.Result.Snippet.Length > 0)
            {
                builder.AppendLine(row.Result.Snippet);
                builder.AppendLine();
            }
        }

        return builder.ToString();
    }

    string BuildJson()
    {
        var payload = new
        {
            query = _lastQuery,
            exportedAt = DateTime.Now,
            results = _rows.Select(row => new
            {
                title = row.Title,
                url = row.Url,
                host = row.Host,
                snippet = row.Result.Snippet,
                score = Math.Round(row.Result.Score, 2),
                page = row.Result.Page,
                ai = row.Result.FromAi
            })
        };

        return System.Text.Json.JsonSerializer.Serialize(payload, Json.Indented);
    }

    string BuildCsv()
    {
        var builder = new StringBuilder(4096);
        builder.AppendLine("rank,title,url,host,score,page,ai,snippet");

        foreach (var row in _rows)
        {
            builder.Append(row.Rank).Append(',')
                   .Append(Escape(row.Title)).Append(',')
                   .Append(Escape(row.Url)).Append(',')
                   .Append(Escape(row.Host)).Append(',')
                   .Append(row.Result.Score.ToString("F2")).Append(',')
                   .Append(row.Result.Page).Append(',')
                   .Append(row.Result.FromAi ? "1" : "0").Append(',')
                   .AppendLine(Escape(row.Result.Snippet));
        }

        return builder.ToString();
    }

    static string Escape(string value)
    {
        if (value.Length == 0) return "";
        var escaped = value.Replace("\"", "\"\"");
        return "\"" + escaped.Replace("\r", " ").Replace("\n", " ") + "\"";
    }

    void Sort_Click(object sender, RoutedEventArgs e)
    {
        _sort = (_sort + 1) % 3;
        ApplySort();
        Toast("排序：" + SortButton.Content);
    }

    void ApplySort()
    {
        if (_rows.Count == 0) return;

        var selectedUrl = _selected?.Url;
        var items = _rows.ToList();

        IEnumerable<ResultRow> sorted = _sort switch
        {
            1 => items.OrderBy(row => row.Title, StringComparer.CurrentCulture),
            2 => items.OrderBy(row => row.Host, StringComparer.OrdinalIgnoreCase)
                      .ThenBy(row => row.Title, StringComparer.CurrentCulture),
            _ => items.OrderByDescending(row => row.Result.Score)
        };

        _rows.Clear();
        int rank = 1;
        foreach (var row in sorted.ToList())
        {
            row.Rank = rank++;
            _rows.Add(row);
        }

        SortButton.Content = _sort switch { 1 => "标题", 2 => "域名", _ => "相关度" };

        if (selectedUrl is null) return;

        var match = _rows.FirstOrDefault(row => row.Url == selectedUrl);
        if (match is not null) ResultsList.SelectedItem = match;
    }

    void RefreshSide()
    {
        if (!_ready) return;

        _sideItems.Clear();

        if (_sideFavorites)
        {
            foreach (var item in _library.Favorites)
            {
                _sideItems.Add(new SideItem
                {
                    Title = item.Title,
                    Subtitle = item.Host + " · " + item.When,
                    IsFavorite = true,
                    Payload = item
                });
            }

            SideEmpty.Text = "还没有收藏。选中结果后点「收藏」。";
        }
        else
        {
            foreach (var item in _library.History)
            {
                _sideItems.Add(new SideItem
                {
                    Title = item.Query,
                    Subtitle = item.When,
                    Payload = item
                });
            }

            SideEmpty.Text = "还没有搜索记录。";
        }

        SideEmpty.Visibility = _sideItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void SideTab_Checked(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;

        _sideFavorites = FavTab.IsChecked == true;
        RefreshSide();
    }

    void SideRow_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement element || element.Tag is not SideItem item) return;

        e.Handled = true;

        if (item.IsFavorite && item.Payload is FavoriteEntry favorite)
        {
            OpenUrl(favorite.Url);
            SetStatus("已在浏览器中打开收藏。", StatusKind.Info);
            return;
        }

        if (item.Payload is HistoryEntry entry)
        {
            QueryBox.Text = entry.Query;
            if (!_busy) _ = RunSearchAsync(entry.Query);
        }
    }

    void SideRemove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.Tag is not SideItem item) return;

        switch (item.Payload)
        {
            case HistoryEntry history:
                _library.Remove(history);
                break;
            case FavoriteEntry favorite:
                _library.Remove(favorite);
                break;
            default:
                return;
        }

        RefreshSide();
        UpdateFavButton();
        Toast("已移除");
    }

    void SideClear_Click(object sender, RoutedEventArgs e)
    {
        if (_sideFavorites) _library.ClearFavorites();
        else _library.ClearHistory();

        RefreshSide();
        UpdateFavButton();
        Toast(_sideFavorites ? "收藏已清空" : "历史已清空");
    }

    void QueryBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;

        e.Handled = true;
        SearchButton_Click(SearchButton, new RoutedEventArgs());
    }

    void QueryBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        ClearQueryButton.Visibility = QueryBox.Text.Length > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    void ClearQuery_Click(object sender, RoutedEventArgs e)
    {
        QueryBox.Text = "";
        QueryBox.Focus();
    }

    void Theme_Click(object sender, RoutedEventArgs e) => CycleTheme();

    void CycleTheme()
    {
        _cfg.ThemeMode = ThemeManager.Next(_cfg.ThemeMode);
        ThemeManager.Apply(_cfg.ThemeMode);
        _cfg.Save();

        UpdateThemeUi();
        SetStatus("主题：" + ThemeManager.Label(_cfg.ThemeMode), StatusKind.Info);
    }

    void UpdateThemeUi()
    {
        ThemeIcon.Text = ThemeManager.IsDark ? "\uE706" : "\uE708";
        ThemeButton.ToolTip = "当前主题：" + ThemeManager.Label(_cfg.ThemeMode) + "（Ctrl+T 切换）";
    }

    void Settings_Click(object sender, RoutedEventArgs e) => OpenSettings();

    void EnginePill_Click(object sender, MouseButtonEventArgs e)
    {
        var python = _engine.Python;

        if (!_cfg.UsePythonEngine)
        {
            Toast("Python 引擎已在设置里关闭");
            return;
        }

        if (python.Available)
        {
            Toast("Python " + (python.Version ?? "") + " · 本地 BM25 / 摘要 / AI 筛选");
            return;
        }

        Toast(python.LastError is { Length: > 0 } error
            ? "Python 不可用：" + error
            : "未检测到 Python，已回退到 C# 引擎");
    }

    void OpenSettings()
    {
        var dialog = new SettingsWindow(_cfg, firstRun: false) { Owner = this };
        dialog.ShowDialog();

        if (!dialog.Saved) return;

        if (_cfg.HasAi && !_hadAi) AiToggle.IsChecked = true;
        _hadAi = _cfg.HasAi;

        _engine.ResetAiState();
        _engine.ClearCache();

        LimitBox.Text = _cfg.DefaultLimit.ToString();
        DedupeToggle.IsChecked = _cfg.Dedupe;
        JunkToggle.IsChecked = _cfg.FilterJunk;

        UpdateThemeUi();
        UpdateAiState();
        UpdateEnginePill();
        SetStatus("设置已保存。", StatusKind.Success);
    }

    void UpdateAiState()
    {
        AiToggle.IsEnabled = _cfg.HasAi;
        AiToggle.ToolTip = _cfg.HasAi
            ? "关闭后本次搜索只用本地排序"
            : "未接入 AI，点右上角设置配置";

        if (!_cfg.HasAi) AiToggle.IsChecked = false;
    }

    void UpdateEnginePill()
    {
        var python = _engine.Python;

        if (!_cfg.UsePythonEngine)
        {
            EnginePillText.Text = "C# 引擎";
            EngineDot.Fill = (Brush)FindResource("FaintBrush");
            EnginePill.ToolTip = "Python 引擎已关闭，使用内置 C# 排序";
            return;
        }

        if (python.Available)
        {
            EnginePillText.Text = "Python " + (python.Version ?? "");
            EngineDot.Fill = (Brush)FindResource("SuccessBrush");
            EnginePill.ToolTip = "Python AI 引擎就绪";
            return;
        }

        EnginePillText.Text = "C# 引擎";
        EngineDot.Fill = (Brush)FindResource("WarnBrush");
        EnginePill.ToolTip = python.LastError is { Length: > 0 } error
            ? "Python 引擎不可用：" + error
            : "未检测到 Python 运行时";
    }

    void SetBusy(bool busy)
    {
        _busy = busy;
        SearchLabel.Text = busy ? "取消" : "搜索";
        BusyBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        BusyBar.IsIndeterminate = busy;
    }

    void SetStatus(string text, StatusKind kind)
    {
        StatusText.Text = text;
        StatusText.Foreground = kind switch
        {
            StatusKind.Warn => (Brush)FindResource("WarnBrush"),
            StatusKind.Danger => (Brush)FindResource("DangerBrush"),
            StatusKind.Success => (Brush)FindResource("SuccessBrush"),
            _ => (Brush)FindResource("MutedBrush")
        };
        StatusDot.Fill = kind switch
        {
            StatusKind.Warn => (Brush)FindResource("WarnBrush"),
            StatusKind.Danger => (Brush)FindResource("DangerBrush"),
            StatusKind.Success => (Brush)FindResource("SuccessBrush"),
            _ => (Brush)FindResource("FaintBrush")
        };
    }

    void ShowEmpty(string title, string description)
    {
        EmptyTitle.Text = title;
        EmptyDesc.Text = description;
        EmptyPanel.Visibility = Visibility.Visible;
        ResultsList.Visibility = Visibility.Collapsed;
    }

    void HideEmpty()
    {
        EmptyPanel.Visibility = Visibility.Collapsed;
        ResultsList.Visibility = Visibility.Visible;
    }

    void Toast(string text)
    {
        ToastText.Text = text;
        ToastBorder.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(150)));

        if (_toastTimer is null)
        {
            _toastTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromSeconds(2.4)
            };
            _toastTimer.Tick += (_, _) =>
            {
                _toastTimer!.Stop();
                ToastBorder.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(260)));
            };
        }

        _toastTimer.Stop();
        _toastTimer.Start();
    }

    void Window_StateChanged(object sender, EventArgs e)
    {
        var maximized = WindowState == WindowState.Maximized;
        MaxIcon.Text = maximized ? "\uE923" : "\uE922";
        RootBorder.Margin = maximized ? new Thickness(6) : new Thickness(0);
    }

    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _busy)
        {
            _cts?.Cancel();
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.F:
                case Key.L:
                    QueryBox.Focus();
                    QueryBox.SelectAll();
                    e.Handled = true;
                    break;
                case Key.T:
                    CycleTheme();
                    e.Handled = true;
                    break;
                case Key.D:
                    DetailFav_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                    break;
                case Key.E:
                    Export_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                    break;
            }
            return;
        }

        if (e.Key == Key.F5 && !_busy)
        {
            var query = QueryBox.Text.Trim();
            if (query.Length > 0) _ = RunSearchAsync(query);
            e.Handled = true;
        }
    }

    void Min_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    void Max_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    void Close_Click(object sender, RoutedEventArgs e) => Close();

    void Window_Closing(object? sender, CancelEventArgs e)
    {
        _cts?.Cancel();

        if (WindowState == WindowState.Normal)
        {
            _cfg.WindowWidth = ActualWidth;
            _cfg.WindowHeight = ActualHeight;
        }

        _cfg.Dedupe = DedupeToggle.IsChecked == true;
        _cfg.FilterJunk = JunkToggle.IsChecked == true;
        _cfg.Save();

        _engine.Dispose();
    }

    void Window_Closed(object? sender, EventArgs e) => Application.Current.Shutdown();
}
