using System.Windows;
using System.Windows.Input;
using FancyShare.Models;

namespace FancyShare.Views;

/// <summary>Click, then press a key combination. Backspace/Delete clears. Esc cancels.</summary>
public class HotkeyBox : Wpf.Ui.Controls.TextBox
{
    public static readonly DependencyProperty HotkeyProperty = DependencyProperty.Register(
        nameof(Hotkey), typeof(HotkeyBinding), typeof(HotkeyBox),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (d, _) => ((HotkeyBox)d).Refresh()));

    public HotkeyBinding? Hotkey
    {
        get => (HotkeyBinding?)GetValue(HotkeyProperty);
        set => SetValue(HotkeyProperty, value);
    }

    /// <summary>Raised after the user commits a new combination.</summary>
    public event EventHandler? HotkeyChanged;

    public HotkeyBox()
    {
        IsReadOnly = true;
        IsReadOnlyCaretVisible = false;
        Cursor = Cursors.Hand;
        MinWidth = 170;
        ClearButtonEnabled = false;
        PlaceholderText = "Press a shortcut";
        // Subclass would otherwise miss WPF-UI's implicit TextBox style.
        SetResourceReference(StyleProperty, typeof(Wpf.Ui.Controls.TextBox));
        Refresh();
    }

    void Refresh() => Text = IsKeyboardFocused ? "Press a shortcut…" : Hotkey?.ToString() ?? "None";

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        // Global hotkeys would swallow the keystroke before we see it.
        App.Manager.SuspendHotkeys();
        Refresh();
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        App.Manager.RegisterHotkeys();
        Refresh();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;

        switch (key)
        {
            case Key.Escape:
                Keyboard.ClearFocus();
                return;
            case Key.Back or Key.Delete when mods == ModifierKeys.None:
                Commit(new HotkeyBinding());
                return;
            case Key.Tab when mods == ModifierKeys.None:
                e.Handled = false;
                return;
            case Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin:
                Text = HotkeyBinding.Of(mods, Key.None).ToString().Replace(" + None", " + …");
                return;
        }

        bool isFunctionKey = key is >= Key.F1 and <= Key.F24;
        if (mods == ModifierKeys.None && !isFunctionKey) return; // plain letters would hijack typing everywhere
        Commit(HotkeyBinding.Of(mods, key));
    }

    void Commit(HotkeyBinding binding)
    {
        Hotkey = binding;
        HotkeyChanged?.Invoke(this, EventArgs.Empty);
        Keyboard.ClearFocus();
        Refresh();
    }
}
