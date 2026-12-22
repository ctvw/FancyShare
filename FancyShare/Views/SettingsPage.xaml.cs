using System.IO;
using System.Windows;
using System.Windows.Controls;
using FancyShare.Models;
using FancyShare.Services;

namespace FancyShare.Views;

public partial class SettingsPage : Page
{
    static ZoneManager Manager => App.Manager;
    static AppSettings S => App.Manager.Settings;
    bool _loading;

    public SettingsPage()
    {
        InitializeComponent();
        Load();
        Manager.HotkeysChanged += LoadHotkeys;
        Unloaded += (_, _) => Manager.HotkeysChanged -= LoadHotkeys;
    }

    void Load()
    {
        _loading = true;
        ThemeBox.SelectedIndex = (int)S.Theme;
        ModeBox.SelectedIndex = (int)S.ShareMode;
        CursorToggle.IsChecked = S.CaptureCursor;
        HighlightToggle.IsChecked = S.HighlightOnSwitch;
        TaskbarToggle.IsChecked = S.HideFromTaskbar;
        StartupToggle.IsChecked = SettingsService.StartWithWindows;
        MinimizedToggle.IsChecked = S.StartMinimized;
        LoadHotkeys();
        UpdateModeHint();
        AboutText.Text = $"FancyShare {typeof(App).Assembly.GetName().Version?.ToString(3)} · settings in " +
                         Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FancyShare");
        _loading = false;
    }

    void LoadHotkeys()
    {
        NextBox.Hotkey = S.NextZoneHotkey;
        PrevBox.Hotkey = S.PrevZoneHotkey;
        PauseBox.Hotkey = S.PauseHotkey;
        EditorBox.Hotkey = S.EditorHotkey;
    }

    void UpdateModeHint() => ModeHint.Text = S.ShareMode switch
    {
        ShareWindowMode.OffScreen => "Parked outside your desktop. Invisible to you, still listed in Teams/Discord.",
        ShareWindowMode.Behind => "On screen behind all windows. Use if your app shows the off-screen window as black.",
        _ => "A normal window you can see and move — a live preview of what you share. Keep it outside the zone.",
    };

    void Back_Click(object sender, RoutedEventArgs e) => ((MainWindow)Window.GetWindow(this)).ShowZones();

    void Theme_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        S.Theme = (AppThemeMode)ThemeBox.SelectedIndex;
        ((App)Application.Current).ApplyTheme(S.Theme);
        Manager.Persist();
    }

    void Mode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        S.ShareMode = (ShareWindowMode)ModeBox.SelectedIndex;
        UpdateModeHint();
        Manager.Refresh();
    }

    void Cursor_Click(object sender, RoutedEventArgs e)
    {
        S.CaptureCursor = CursorToggle.IsChecked == true;
        Manager.Refresh();
    }

    void Taskbar_Click(object sender, RoutedEventArgs e)
    {
        S.HideFromTaskbar = TaskbarToggle.IsChecked == true;
        Manager.Refresh();
    }

    void Highlight_Click(object sender, RoutedEventArgs e)
    {
        S.HighlightOnSwitch = HighlightToggle.IsChecked == true;
        Manager.Persist();
    }

    void Startup_Click(object sender, RoutedEventArgs e)
    {
        try { SettingsService.StartWithWindows = StartupToggle.IsChecked == true; }
        catch (Exception ex) { Manager.Status = "Could not change startup setting: " + ex.Message; }
    }

    void Minimized_Click(object sender, RoutedEventArgs e)
    {
        S.StartMinimized = MinimizedToggle.IsChecked == true;
        Manager.Persist();
    }

    void Hotkey_Changed(object? sender, EventArgs e)
    {
        var box = (HotkeyBox)sender!;
        var binding = box.Hotkey ?? new HotkeyBinding();
        if (ReferenceEquals(box, NextBox)) S.NextZoneHotkey = binding;
        else if (ReferenceEquals(box, PrevBox)) S.PrevZoneHotkey = binding;
        else if (ReferenceEquals(box, PauseBox)) S.PauseHotkey = binding;
        else if (ReferenceEquals(box, EditorBox)) S.EditorHotkey = binding;
        Manager.OnHotkeyEdited(binding);
    }
}
