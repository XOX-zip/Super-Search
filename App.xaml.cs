using System.Windows;

namespace SuperSearch;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var cfg = Config.Load();
        ThemeManager.Apply(cfg.ThemeMode);

        foreach (var arg in e.Args)
        {
            if (arg is not ("--cli" or "-cli")) continue;

            Cli.Run(cfg, e.Args);
            return;
        }

        if (!cfg.Configured)
        {
            var setup = new SettingsWindow(cfg, firstRun: true);
            setup.ShowDialog();

            if (!setup.Saved)
            {
                cfg.Configured = true;
                cfg.Save();
            }
        }

        var library = HistoryStore.Load();
        var window = new MainWindow(cfg, library);
        MainWindow = window;
        window.Show();
    }
}
