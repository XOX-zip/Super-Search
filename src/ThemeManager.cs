using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace SuperSearch;

public static class ThemeManager
{
    const int DwmwaUseImmersiveDarkMode = 20;
    const int DwmwaWindowCornerPreference = 33;
    const int DwmcpRound = 2;

    static int _colorIndex = -1;

    public static AppTheme Current { get; private set; } = AppTheme.Dark;

    public static bool IsDark => Current == AppTheme.Dark
        || (Current == AppTheme.System && !SystemPrefersLight());

    public static event Action? ThemeChanged;

    public static void Apply(AppTheme theme)
    {
        Current = theme;
        SwapDictionary(IsDark ? "Themes/Dark.xaml" : "Themes/Light.xaml");

        if (Application.Current is { } app)
        {
            foreach (Window window in app.Windows)
                ApplyToWindow(window);
        }

        ThemeChanged?.Invoke();
    }

    public static AppTheme Next(AppTheme theme) => theme switch
    {
        AppTheme.Dark => AppTheme.Light,
        AppTheme.Light => AppTheme.System,
        _ => AppTheme.Dark
    };

    public static string Label(AppTheme theme) => theme switch
    {
        AppTheme.Dark => "深色",
        AppTheme.Light => "浅色",
        _ => "跟随系统"
    };

    public static void ApplyToWindow(Window window)
    {
        try
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero) return;

            int dark = IsDark ? 1 : 0;
            DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));

            int round = DwmcpRound;
            DwmSetWindowAttribute(handle, DwmwaWindowCornerPreference, ref round, sizeof(int));
        }
        catch
        {
        }
    }

    public static void Attach(Window window)
    {
        window.SourceInitialized += (_, _) => ApplyToWindow(window);
    }

    static void SwapDictionary(string source)
    {
        var app = Application.Current;
        if (app is null) return;

        var dicts = app.Resources.MergedDictionaries;
        var uri = new Uri(source, UriKind.Relative);
        var next = new ResourceDictionary { Source = uri };

        if (_colorIndex >= 0 && _colorIndex < dicts.Count)
        {
            dicts[_colorIndex] = next;
            return;
        }

        for (int i = 0; i < dicts.Count; i++)
        {
            var src = dicts[i].Source?.OriginalString;
            if (src is null) continue;
            if (src.Contains("Dark.xaml") || src.Contains("Light.xaml"))
            {
                _colorIndex = i;
                dicts[i] = next;
                return;
            }
        }

        dicts.Insert(0, next);
        _colorIndex = 0;
    }

    static bool SystemPrefersLight()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int value) return value > 0;
        }
        catch
        {
        }
        return false;
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
}
