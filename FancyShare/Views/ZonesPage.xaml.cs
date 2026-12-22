using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using FancyShare.Models;
using FancyShare.Services;
using Wpf.Ui.Controls;

namespace FancyShare.Views;

public partial class ZonesPage : Page
{
    static ZoneManager Manager => App.Manager;

    public ZonesPage()
    {
        InitializeComponent();
        DataContext = Manager;
        Manager.PropertyChanged += OnManagerChanged;
        Manager.Zones.CollectionChanged += (_, _) => UpdateState();
        Unloaded += (_, _) => Manager.PropertyChanged -= OnManagerChanged;
        UpdateState();
    }

    void OnManagerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ZoneManager.IsPaused) or nameof(ZoneManager.ActiveZone)) UpdateState();
    }

    void UpdateState()
    {
        PauseButton.Content = Manager.IsPaused ? "Resume" : "Pause";
        PauseButton.Icon = new SymbolIcon(Manager.IsPaused ? SymbolRegular.Play24 : SymbolRegular.Pause24);
        PauseButton.ToolTip = $"{Manager.Settings.PauseHotkey}";
        EmptyText.Visibility = Manager.Zones.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    static Zone ZoneOf(object sender) => (Zone)((FrameworkElement)sender).DataContext;

    void Settings_Click(object sender, RoutedEventArgs e) => ((MainWindow)Window.GetWindow(this)).ShowSettings();
    void Pause_Click(object sender, RoutedEventArgs e) => Manager.TogglePause();
    void Edit_Click(object sender, RoutedEventArgs e) => ((App)Application.Current).OpenEditor();
    void Share_Click(object sender, RoutedEventArgs e) => Manager.Activate(ZoneOf(sender));
    void Up_Click(object sender, RoutedEventArgs e) => Manager.Move(ZoneOf(sender), -1);
    void Down_Click(object sender, RoutedEventArgs e) => Manager.Move(ZoneOf(sender), +1);

    async void Delete_Click(object sender, RoutedEventArgs e)
    {
        var zone = ZoneOf(sender);
        var box = new Wpf.Ui.Controls.MessageBox
        {
            Title = "Delete zone",
            Content = $"Delete zone {zone.Number} “{zone.Name}”?",
            PrimaryButtonText = "Delete",
            CloseButtonText = "Cancel",
        };
        if (await box.ShowDialogAsync() == Wpf.Ui.Controls.MessageBoxResult.Primary)
            Manager.Remove(zone);
    }

    void Name_LostFocus(object sender, RoutedEventArgs e)
    {
        var zone = ZoneOf(sender);
        if (string.IsNullOrWhiteSpace(zone.Name)) zone.Name = $"Zone {zone.Number}";
        // Refresh so the share window title picks up the new name.
        if (ReferenceEquals(zone, Manager.ActiveZone)) Manager.Refresh(); else Manager.Persist();
    }

    void Hotkey_Changed(object? sender, EventArgs e)
    {
        var box = (HotkeyBox)sender!;
        Manager.OnHotkeyEdited(box.Hotkey ?? new HotkeyBinding());
    }
}
