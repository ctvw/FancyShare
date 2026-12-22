using System.Text.Json.Serialization;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using FancyShare.Interop;

namespace FancyShare.Models;

public enum ShareWindowMode
{
    /// <summary>Parked outside the visible desktop. Invisible to you, still listed by share pickers.</summary>
    OffScreen,
    /// <summary>On-screen but pushed to the bottom of the Z-order.</summary>
    Behind,
    /// <summary>Normal movable window that doubles as a live preview.</summary>
    Preview,
}

public enum AppThemeMode { System, Light, Dark }

public sealed class HotkeyBinding
{
    public uint Modifiers { get; set; }
    public uint VirtualKey { get; set; }

    public HotkeyBinding() { }
    public HotkeyBinding(uint modifiers, uint vk) { Modifiers = modifiers; VirtualKey = vk; }

    [JsonIgnore]
    public bool IsEmpty => VirtualKey == 0;

    public override string ToString()
    {
        if (IsEmpty) return "None";
        var parts = new List<string>();
        if ((Modifiers & NativeMethods.MOD_CONTROL) != 0) parts.Add("Ctrl");
        if ((Modifiers & NativeMethods.MOD_ALT) != 0) parts.Add("Alt");
        if ((Modifiers & NativeMethods.MOD_SHIFT) != 0) parts.Add("Shift");
        if ((Modifiers & NativeMethods.MOD_WIN) != 0) parts.Add("Win");
        parts.Add(KeyName(KeyInterop.KeyFromVirtualKey((int)VirtualKey)));
        return string.Join(" + ", parts);
    }

    static string KeyName(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
        >= Key.NumPad0 and <= Key.NumPad9 => "Num " + (key - Key.NumPad0),
        Key.Oem3 => "`",
        Key.OemMinus => "-",
        Key.OemPlus => "=",
        Key.OemComma => ",",
        Key.OemPeriod => ".",
        _ => key.ToString(),
    };

    public static HotkeyBinding Of(ModifierKeys mods, Key key)
    {
        uint m = 0;
        if (mods.HasFlag(ModifierKeys.Control)) m |= NativeMethods.MOD_CONTROL;
        if (mods.HasFlag(ModifierKeys.Alt)) m |= NativeMethods.MOD_ALT;
        if (mods.HasFlag(ModifierKeys.Shift)) m |= NativeMethods.MOD_SHIFT;
        if (mods.HasFlag(ModifierKeys.Windows)) m |= NativeMethods.MOD_WIN;
        return new HotkeyBinding(m, (uint)KeyInterop.VirtualKeyFromKey(key));
    }

    public HotkeyBinding Clone() => new(Modifiers, VirtualKey);
    public bool SameAs(HotkeyBinding? other) => other != null && !IsEmpty && other.Modifiers == Modifiers && other.VirtualKey == VirtualKey;
}

/// <summary>A shareable rectangle. Coordinates are physical pixels in virtual-screen space.</summary>
public partial class Zone : ObservableObject
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    [ObservableProperty] private string _name = "Zone";
    [ObservableProperty] private int _x;
    [ObservableProperty] private int _y;
    [ObservableProperty] private int _width = 1280;
    [ObservableProperty] private int _height = 720;
    [ObservableProperty] private HotkeyBinding _hotkey = new();

    /// <summary>1-based position in the zone list (display only).</summary>
    [ObservableProperty][property: JsonIgnore] private int _number;
    [ObservableProperty][property: JsonIgnore] private bool _isActive;
    [ObservableProperty][property: JsonIgnore] private string _monitorName = "";

    [JsonIgnore] public string SizeText => $"{Width} × {Height}";
    [JsonIgnore] public RECT Rect => new(X, Y, X + Width, Y + Height);

    partial void OnWidthChanged(int value) => OnPropertyChanged(nameof(SizeText));
    partial void OnHeightChanged(int value) => OnPropertyChanged(nameof(SizeText));

    public Zone CloneShallow() => new()
    {
        Id = Id, Name = Name, X = X, Y = Y, Width = Width, Height = Height, Hotkey = Hotkey.Clone(),
    };
}

public sealed class AppSettings
{
    public List<Zone> Zones { get; set; } = new();
    public string? ActiveZoneId { get; set; }
    public AppThemeMode Theme { get; set; } = AppThemeMode.System;
    public ShareWindowMode ShareMode { get; set; } = ShareWindowMode.OffScreen;
    public bool CaptureCursor { get; set; } = true;
    public bool HighlightOnSwitch { get; set; } = true;
    public bool HideFromTaskbar { get; set; } = true;
    public bool StartMinimized { get; set; }
    public int EditorSpacing { get; set; } = 8;

    public const int CurrentVersion = 2;

    /// <summary>Schema version of the saved file; 0/1 = pre-Ctrl+Alt+Shift defaults.</summary>
    public int Version { get; set; }

    /// <summary>Ctrl+Alt+Shift: Ctrl+Alt alone collides with AltGr on international layouts and with GPU driver shortcuts.</summary>
    public const uint DefaultModifiers = NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | NativeMethods.MOD_SHIFT;

    public HotkeyBinding NextZoneHotkey { get; set; } = new(DefaultModifiers, 0x27); // Right
    public HotkeyBinding PrevZoneHotkey { get; set; } = new(DefaultModifiers, 0x25); // Left
    public HotkeyBinding PauseHotkey { get; set; } = new(DefaultModifiers, 0x30);    // 0
    public HotkeyBinding EditorHotkey { get; set; } = new(DefaultModifiers, 0x5A);   // Z
}
