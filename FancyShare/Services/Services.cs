using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Interop;
using Microsoft.Win32;
using FancyShare.Interop;
using FancyShare.Models;

namespace FancyShare.Services;

public static class SettingsService
{
    static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FancyShare");
    static readonly string FilePath = Path.Combine(Dir, "settings.json");
    static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static AppSettings Load()
    {
        MigrateFromOldName();
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Options) ?? new AppSettings();
        }
        catch
        {
            // Corrupt file: keep a copy and start fresh rather than crash on launch.
            try { File.Copy(FilePath, FilePath + ".bad", true); } catch { }
        }
        return new AppSettings { Version = AppSettings.CurrentVersion };
    }

    public static void Save(AppSettings settings)
    {
        Directory.CreateDirectory(Dir);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(settings, Options));
        File.Move(tmp, FilePath, true);
    }

    /// <summary>The app was called RegionShare before; carry its settings and autostart entry over once.</summary>
    static void MigrateFromOldName()
    {
        try
        {
            var oldFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RegionShare", "settings.json");
            if (!File.Exists(FilePath) && File.Exists(oldFile))
            {
                Directory.CreateDirectory(Dir);
                File.Copy(oldFile, FilePath);
            }
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key?.GetValue("RegionShare") != null)
            {
                key.DeleteValue("RegionShare", false);
                key.SetValue("FancyShare", $"\"{Environment.ProcessPath}\" --tray");
            }
        }
        catch { /* best effort */ }
    }

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool StartWithWindows
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue("FancyShare") != null;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue("FancyShare", $"\"{Environment.ProcessPath}\" --tray");
            else key.DeleteValue("FancyShare", false);
        }
    }
}

public sealed record MonitorInfo(IntPtr Handle, string DeviceName, RECT Bounds, RECT WorkArea, double Scale, bool IsPrimary, int Index)
{
    public string DisplayName => $"Display {Index}{(IsPrimary ? " (primary)" : "")}";
}

public static class MonitorService
{
    public static List<MonitorInfo> GetMonitors()
    {
        var list = new List<MonitorInfo>();
        NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr _, ref RECT _, IntPtr _) =>
        {
            var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (NativeMethods.GetMonitorInfo(h, ref info))
            {
                NativeMethods.GetDpiForMonitor(h, 0, out var dpi, out _);
                list.Add(new MonitorInfo(h, info.szDevice, info.rcMonitor, info.rcWork,
                    dpi == 0 ? 1.0 : dpi / 96.0, (info.dwFlags & 1) != 0, 0));
            }
            return true;
        }, IntPtr.Zero);

        // Stable ordering: left-to-right, top-to-bottom, so "Display N" matches what users expect.
        return list.OrderBy(m => m.Bounds.Left).ThenBy(m => m.Bounds.Top)
            .Select((m, i) => m with { Index = i + 1 }).ToList();
    }

    public static MonitorInfo? MonitorFor(RECT rect, List<MonitorInfo>? monitors = null)
    {
        monitors ??= GetMonitors();
        var h = NativeMethods.MonitorFromRect(ref rect, NativeMethods.MONITOR_DEFAULTTONEAREST);
        return monitors.FirstOrDefault(m => m.Handle == h) ?? monitors.FirstOrDefault();
    }
}

/// <summary>Global hotkeys via RegisterHotKey on a message-only HwndSource.</summary>
public sealed class HotkeyService : IDisposable
{
    readonly HwndSource _source;
    readonly Dictionary<int, Action> _actions = new();
    int _nextId = 1;

    public event Action? DisplaysChanged;

    public HotkeyService()
    {
        var p = new HwndSourceParameters("FancyShareHotkeys") { Width = 0, Height = 0, WindowStyle = 0 };
        _source = new HwndSource(p);
        _source.AddHook(WndProc);
    }

    /// <summary>Registers a hotkey. Returns false if another app already owns the combination.</summary>
    public bool Register(HotkeyBinding binding, Action action)
    {
        if (binding.IsEmpty) return true;
        var id = _nextId++;
        if (!NativeMethods.RegisterHotKey(_source.Handle, id, binding.Modifiers | NativeMethods.MOD_NOREPEAT, binding.VirtualKey))
            return false;
        _actions[id] = action;
        return true;
    }

    public void UnregisterAll()
    {
        foreach (var id in _actions.Keys) NativeMethods.UnregisterHotKey(_source.Handle, id);
        _actions.Clear();
        _nextId = 1;
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_HOTKEY && _actions.TryGetValue(wParam.ToInt32(), out var action))
        {
            handled = true;
            action();
        }
        else if (msg == NativeMethods.WM_DISPLAYCHANGE)
        {
            DisplaysChanged?.Invoke();
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        UnregisterAll();
        _source.Dispose();
    }
}
