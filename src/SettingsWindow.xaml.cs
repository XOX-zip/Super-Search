using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace SuperSearch;

public partial class SettingsWindow : Window
{
    readonly Config _cfg;
    readonly bool _firstRun;
    readonly AppTheme _originalTheme;

    bool _ready;

    public bool Saved { get; private set; }

    internal SettingsWindow(Config cfg, bool firstRun)
    {
        _cfg = cfg;
        _firstRun = firstRun;
        _originalTheme = cfg.ThemeMode;

        InitializeComponent();
        ThemeManager.Attach(this);

        MaxHeight = SystemParameters.WorkArea.Height - 40;
        TitleText.Text = firstRun ? "首次设置" : "设置";

        EpBox.Text = cfg.AiEndpoint ?? "";
        KeyBox.Password = cfg.AiKey ?? "";
        ModelBox.Text = cfg.AiModel ?? "";
        LimitBox.Text = cfg.DefaultLimit.ToString();
        PagesBox.Text = cfg.MaxPages.ToString();
        CacheBox.Text = cfg.CacheSeconds.ToString();
        PyToggle.IsChecked = cfg.UsePythonEngine;
        PyPathBox.Text = cfg.PythonPath ?? "";
        DedupeToggle.IsChecked = cfg.Dedupe;
        JunkToggle.IsChecked = cfg.FilterJunk;
        ConfigPathText.Text = "配置文件：" + Config.FilePath;

        FirstRunBanner.Visibility = firstRun ? Visibility.Visible : Visibility.Collapsed;
        SkipButton.Visibility = firstRun ? Visibility.Visible : Visibility.Collapsed;
        SaveButton.Content = firstRun ? "开始使用" : "保存";

        SetThemeRadios(cfg.ThemeMode);
        UpdatePythonControls();
        _ready = true;

        SetStatus("", false);

        Loaded += async (_, _) =>
        {
            SettingsScroll.ScrollToTop();
            if (cfg.UsePythonEngine) await ProbePythonAsync();
        };
    }

    void SetThemeRadios(AppTheme theme)
    {
        switch (theme)
        {
            case AppTheme.Dark:
                DarkTab.IsChecked = true;
                break;
            case AppTheme.Light:
                LightTab.IsChecked = true;
                break;
            default:
                SystemTab.IsChecked = true;
                break;
        }
    }

    void Theme_Checked(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;

        _cfg.ThemeMode = DarkTab.IsChecked == true
            ? AppTheme.Dark
            : LightTab.IsChecked == true ? AppTheme.Light : AppTheme.System;

        ThemeManager.Apply(_cfg.ThemeMode);
    }

    void PyToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        UpdatePythonControls();
    }

    void UpdatePythonControls()
    {
        bool enabled = PyToggle.IsChecked == true;
        PyPathBox.IsEnabled = enabled;
        PyTestButton.IsEnabled = enabled;

        if (!enabled)
        {
            PyStatusText.Visibility = Visibility.Collapsed;
            return;
        }

        if (_ready && PyStatusText.Visibility == Visibility.Collapsed)
        {
            PyStatusText.Visibility = Visibility.Visible;
            PyStatusText.Text = "已启用，保存后生效。";
            PyStatusText.Foreground = (Brush)FindResource("MutedBrush");
        }
    }

    async Task ProbePythonAsync()
    {
        PyStatusText.Visibility = Visibility.Visible;
        PyStatusText.Text = "正在检测 Python 引擎…";
        PyStatusText.Foreground = (Brush)FindResource("MutedBrush");
        PyTestButton.IsEnabled = false;

        try
        {
            var temp = new Config
            {
                UsePythonEngine = true,
                PythonPath = PyPathBox.Text.Trim()
            };

            using var bridge = new PythonBridge(temp);
            bool ok = await bridge.ProbeAsync();

            if (ok)
            {
                SetPythonStatus(true, "Python " + bridge.Version + " · 引擎就绪");
            }
            else
            {
                SetPythonStatus(false,
                    "未找到可用的 Python：" + (bridge.LastError ?? "未知原因") + "。关闭后将使用 C# 引擎。");
            }
        }
        finally
        {
            PyTestButton.IsEnabled = PyToggle.IsChecked == true;
        }
    }

    void SetPythonStatus(bool ok, string text)
    {
        PyStatusText.Visibility = Visibility.Visible;
        PyStatusText.Text = text;
        PyStatusText.Foreground = ok
            ? (Brush)FindResource("SuccessBrush")
            : (Brush)FindResource("WarnBrush");
    }

    async void TestPython_Click(object sender, RoutedEventArgs e) => await ProbePythonAsync();

    async void Test_Click(object sender, RoutedEventArgs e)
    {
        if (!TryBuildAi(out var temp, out var error, out var localOnly))
        {
            SetStatus(error, true);
            return;
        }

        if (localOnly)
        {
            SetStatus("没填 AI 信息，将只用本地算法。", false);
            return;
        }

        TestButton.IsEnabled = false;
        SetStatus("正在测试连通…", false);

        var ok = await AiClient.PingAsync(temp);

        TestButton.IsEnabled = true;
        SetStatus(ok
            ? "连通正常，可以用 AI 做相关性精筛。"
            : "连接失败，检查地址 / Key / 网络。保存后仍会自动退回本地算法。", !ok);
    }

    bool TryBuildAi(out Config temp, out string error, out bool localOnly)
    {
        temp = _cfg;
        error = "";
        localOnly = false;

        var endpoint = EpBox.Text.Trim();
        var key = KeyBox.Password;
        var model = ModelBox.Text.Trim();

        if (endpoint.Length == 0 && key.Length == 0 && model.Length == 0)
        {
            localOnly = true;
            return true;
        }

        if (key.Length == 0)
        {
            error = "填了 AI 信息，但 API Key 是空的。";
            return false;
        }

        if (endpoint.Length == 0)
        {
            error = "填了 AI 信息，但接口地址是空的。";
            return false;
        }

        temp = new Config
        {
            AiEndpoint = endpoint,
            AiKey = key,
            AiModel = model.Length == 0 ? "gpt-4o-mini" : model
        };
        return true;
    }

    void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!TryBuildAi(out var temp, out var error, out var localOnly))
        {
            SetStatus(error, true);
            return;
        }

        if (!int.TryParse(LimitBox.Text.Trim(), out var limit)) limit = _cfg.DefaultLimit;
        _cfg.DefaultLimit = Math.Clamp(limit, 1, 50);
        LimitBox.Text = _cfg.DefaultLimit.ToString();

        if (!int.TryParse(PagesBox.Text.Trim(), out var pages)) pages = _cfg.MaxPages;
        _cfg.MaxPages = Math.Clamp(pages, 1, 4);
        PagesBox.Text = _cfg.MaxPages.ToString();

        if (!int.TryParse(CacheBox.Text.Trim(), out var cache)) cache = _cfg.CacheSeconds;
        _cfg.CacheSeconds = Math.Clamp(cache, 0, 3600);
        CacheBox.Text = _cfg.CacheSeconds.ToString();

        _cfg.UsePythonEngine = PyToggle.IsChecked == true;
        var pythonPath = PyPathBox.Text.Trim();
        _cfg.PythonPath = pythonPath.Length == 0 ? null : pythonPath;
        _cfg.Dedupe = DedupeToggle.IsChecked == true;
        _cfg.FilterJunk = JunkToggle.IsChecked == true;

        if (localOnly)
        {
            _cfg.AiEndpoint = null;
            _cfg.AiKey = null;
            _cfg.AiModel = null;
        }
        else
        {
            _cfg.AiEndpoint = temp.AiEndpoint;
            _cfg.AiKey = temp.AiKey;
            _cfg.AiModel = temp.AiModel;
        }

        _cfg.Configured = true;
        Saved = true;

        if (!_cfg.Save()) ShowSaveWarning();
        Close();
    }

    void Skip_Click(object sender, RoutedEventArgs e)
    {
        _cfg.AiEndpoint = null;
        _cfg.AiKey = null;
        _cfg.AiModel = null;
        _cfg.Configured = true;
        Saved = true;

        if (!_cfg.Save()) ShowSaveWarning();
        Close();
    }

    void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (Saved) return;

        ThemeManager.Apply(_originalTheme);
        _cfg.ThemeMode = _originalTheme;

        if (!_firstRun) return;

        _cfg.Configured = true;
        _cfg.Save();
        Saved = true;
    }

    void ShowSaveWarning()
    {
        MessageBox.Show(this,
            "配置保存失败（权限问题）。本次会话照常能用，但下次要重配。\n\n" +
            "检查 " + Config.Dir + " 的权限，或把它删掉让程序重建。",
            "保存失败", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    void SetStatus(string text, bool warn)
    {
        StatusText.Text = text;
        StatusText.Foreground = warn
            ? (Brush)FindResource("WarnBrush")
            : (Brush)FindResource("MutedBrush");
        StatusText.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    void Close_Click(object sender, RoutedEventArgs e) => Close();
}
