using System.ComponentModel;
using FancyShare.Views;
using Wpf.Ui.Controls;

namespace FancyShare;

public partial class MainWindow : FluentWindow
{
    public MainWindow()
    {
        InitializeComponent();
        ShowZones();
    }

    public void ShowZones() => Host.Navigate(new ZonesPage());
    public void ShowSettings() => Host.Navigate(new SettingsPage());

    protected override void OnClosing(CancelEventArgs e)
    {
        // Closing hides to tray; the share window and hotkeys stay alive.
        if (!App.IsExiting)
        {
            e.Cancel = true;
            Hide();
            ((App)System.Windows.Application.Current).OnMainHidden();
        }
        base.OnClosing(e);
    }
}
