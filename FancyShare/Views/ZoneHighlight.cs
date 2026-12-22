using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using FancyShare.Interop;
using FancyShare.Models;

namespace FancyShare.Views;

public static class OverlayHelper
{
    /// <summary>Moves a WPF window onto an exact physical-pixel rectangle and hides it from screen capture.</summary>
    public static void PlaceAndExclude(Window window, RECT rect, bool clickThrough)
    {
        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        // FANCYSHARE_SHOW_OVERLAYS=1 keeps overlays visible to screenshots (debugging/docs).
        if (Environment.GetEnvironmentVariable("FANCYSHARE_SHOW_OVERLAYS") != "1")
            NativeMethods.SetWindowDisplayAffinity(hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
        if (clickThrough)
        {
            var ex = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
            NativeMethods.SetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE,
                ex | NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE);
        }
        NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, rect.Left, rect.Top, rect.Width, rect.Height,
            NativeMethods.SWP_NOACTIVATE);
    }
}

/// <summary>Brief on-screen outline of the zone that just became active. Never visible in the share.</summary>
public static class ZoneHighlight
{
    static Window? _current;

    public static void Flash(Zone zone)
    {
        _current?.Close();

        var accent = (Application.Current.TryFindResource("AccentFillColorDefault") as Color?) ?? Color.FromRgb(0, 120, 212);
        var label = new Border
        {
            Background = new SolidColorBrush(accent),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 6, 14, 6),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = $"{zone.Number}  ·  {zone.Name}",
                Foreground = Brushes.White,
                FontSize = 22,
                FontWeight = FontWeights.SemiBold,
            },
        };
        var frame = new Border
        {
            BorderBrush = new SolidColorBrush(accent),
            BorderThickness = new Thickness(4),
            Background = new SolidColorBrush(Color.FromArgb(40, accent.R, accent.G, accent.B)),
            Child = label,
        };

        var win = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            ShowActivated = false,
            Topmost = true,
            Content = frame,
            Left = -32000, Top = -32000, Width = 10, Height = 10,
        };
        OverlayHelper.PlaceAndExclude(win, zone.Rect, clickThrough: true);
        win.Show();
        OverlayHelper.PlaceAndExclude(win, zone.Rect, clickThrough: true);
        _current = win;

        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(350)) { BeginTime = TimeSpan.FromMilliseconds(650) };
        fade.Completed += (_, _) => { win.Close(); if (ReferenceEquals(_current, win)) _current = null; };
        win.BeginAnimation(UIElement.OpacityProperty, fade);
    }
}
