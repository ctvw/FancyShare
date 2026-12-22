using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using H.NotifyIcon;
using FancyShare.Models;
using FancyShare.Services;
using FancyShare.Views;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using MenuItem = System.Windows.Controls.MenuItem;

namespace FancyShare;

public partial class App : Application
{
    const string MutexName = "FancyShare.SingleInstance";
    const string ShowEventName = "FancyShare.ShowMainWindow";

    Mutex? _mutex;
    EventWaitHandle? _showEvent;
    TaskbarIcon? _tray;
    MainWindow? _main;
    bool _trayHintShown;

    public static ZoneManager Manager { get; private set; } = null!;
    public static bool IsExiting { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        _mutex = new Mutex(true, MutexName, out var isFirst);
        if (!isFirst)
        {
            // Already running: ask the other instance to show itself.
            try { EventWaitHandle.OpenExisting(ShowEventName).Set(); } catch { }
            Shutdown();
            return;
        }

        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            System.Windows.MessageBox.Show(args.Exception.Message, "FancyShare error", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
            args.Handled = true;
        };

        Manager = new ZoneManager();
        ApplyTheme(Manager.Settings.Theme);

        Manager.EditorRequested += OpenEditor;
        Manager.Start();

        CreateTray();

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        var listener = new Thread(() =>
        {
            while (_showEvent.WaitOne())
            {
                if (IsExiting) return;
                Dispatcher.BeginInvoke(ShowMain);
            }
        }) { IsBackground = true };
        listener.Start();

        bool startHidden = e.Args.Contains("--tray") || Manager.Settings.StartMinimized;
        if (!startHidden) ShowMain();
    }

    public void ShowMain()
    {
        if (_main == null)
        {
            _main = new MainWindow();
            _main.Closed += (_, _) => _main = null;
            ApplyTheme(Manager.Settings.Theme);
        }
        _main.Show();
        if (_main.WindowState == WindowState.Minimized) _main.WindowState = WindowState.Normal;
        _main.Activate();
        // Windows blocks focus-stealing from background triggers (tray, second instance); a topmost flip still raises it.
        _main.Topmost = true;
        _main.Topmost = false;
    }

    /// <summary>Called when the main window is closed by the user (it hides to tray instead).</summary>
    public void OnMainHidden()
    {
        if (_trayHintShown || _tray == null) return;
        _trayHintShown = true;
        try
        {
            _tray.ShowNotification("FancyShare is still running",
                "Zones stay shareable and hotkeys keep working. Right-click the tray icon to exit.");
        }
        catch { }
    }

    public void OpenEditor() => ZoneEditorSession.Open(Manager);

    public void ApplyTheme(AppThemeMode mode)
    {
        switch (mode)
        {
            case AppThemeMode.Light:
                if (_main != null) SystemThemeWatcher.UnWatch(_main);
                ApplicationThemeManager.Apply(ApplicationTheme.Light, WindowBackdropType.Mica);
                break;
            case AppThemeMode.Dark:
                if (_main != null) SystemThemeWatcher.UnWatch(_main);
                ApplicationThemeManager.Apply(ApplicationTheme.Dark, WindowBackdropType.Mica);
                break;
            default:
                ApplicationThemeManager.ApplySystemTheme();
                if (_main != null) SystemThemeWatcher.Watch(_main, WindowBackdropType.Mica);
                break;
        }
    }

    void CreateTray()
    {
        _tray = new TaskbarIcon
        {
            ToolTipText = "FancyShare",
            IconSource = new BitmapImage(new Uri("pack://application:,,,/Assets/app.ico")),
            ContextMenu = new ContextMenu(),
            NoLeftClickDelay = true,
        };
        _tray.ContextMenu.Opened += (_, _) => BuildTrayMenu(_tray.ContextMenu);
        BuildTrayMenu(_tray.ContextMenu);
        _tray.TrayLeftMouseUp += (_, _) => ShowMain();
        _tray.ForceCreate(false);
    }

    void BuildTrayMenu(ContextMenu menu)
    {
        menu.Items.Clear();
        MenuItem Item(string header, Action action, bool isChecked = false)
        {
            var item = new MenuItem { Header = header, IsCheckable = isChecked, IsChecked = isChecked };
            item.Click += (_, _) => action();
            return item;
        }

        foreach (var zone in Manager.Zones)
        {
            var z = zone;
            var item = Item($"{z.Number}. {z.Name}", () => Manager.Activate(z), ReferenceEquals(z, Manager.ActiveZone) && !Manager.IsPaused);
            item.InputGestureText = z.Hotkey.IsEmpty ? "" : z.Hotkey.ToString();
            menu.Items.Add(item);
        }
        if (Manager.Zones.Count > 0) menu.Items.Add(new Separator());
        menu.Items.Add(Item(Manager.IsPaused ? "Resume sharing" : "Pause sharing", Manager.TogglePause));
        menu.Items.Add(Item("Edit zones…", OpenEditor));
        menu.Items.Add(Item("Open FancyShare", ShowMain));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Exit", ExitApp));
    }

    public void ExitApp()
    {
        IsExiting = true;
        _main?.Close();
        _tray?.Dispose();
        Manager.Dispose();
        _showEvent?.Set();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
