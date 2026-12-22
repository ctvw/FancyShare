using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using FancyShare.Capture;
using FancyShare.Interop;
using FancyShare.Models;
using FancyShare.Views;

namespace FancyShare.Services;

/// <summary>Owns zones, settings, hotkeys and the share output. Single instance on the UI thread.</summary>
public partial class ZoneManager : ObservableObject, IDisposable
{
    readonly HotkeyService _hotkeys = new();
    ShareOutput? _output;

    public AppSettings Settings { get; }
    public ObservableCollection<Zone> Zones { get; } = new();

    [ObservableProperty] private Zone? _activeZone;
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private string _status = "";

    /// <summary>Raised with human-readable conflicts after hotkeys are (re)registered.</summary>
    public event Action<IReadOnlyList<string>>? HotkeyConflicts;
    public event Action? EditorRequested;
    /// <summary>Settings-level bindings may have been replaced; UI should re-read them.</summary>
    public event Action? HotkeysChanged;

    public ZoneManager()
    {
        Settings = SettingsService.Load();
        Migrate(Settings);
        if (Settings.Zones.Count == 0) Settings.Zones.AddRange(DefaultZones());
        foreach (var z in Settings.Zones) Zones.Add(z);
        Renumber();
        _hotkeys.DisplaysChanged += () =>
        {
            Renumber();
            if (ActiveZone != null && !IsPaused) Activate(ActiveZone, highlight: false);
        };
    }

    static IEnumerable<Zone> DefaultZones()
    {
        var primary = MonitorService.GetMonitors().FirstOrDefault(m => m.IsPrimary) ?? MonitorService.GetMonitors().First();
        var b = primary.Bounds;
        int half = b.Width / 2;
        yield return CenteredZone(b);
        yield return new Zone { Name = "Left half", X = b.Left, Y = b.Top, Width = half, Height = b.Height };
        yield return new Zone { Name = "Right half", X = b.Left + half, Y = b.Top, Width = b.Width - half, Height = b.Height };
    }

    /// <summary>Full-height 16:9 zone centered on the monitor (2560×1440 on a 1440p monitor).</summary>
    public static Zone CenteredZone(RECT monitorBounds)
    {
        var b = monitorBounds;
        int h = b.Height;
        int w = Math.Min(b.Width, (int)Math.Round(h * 16 / 9.0));
        if (w == b.Width) h = Math.Min(b.Height, (int)Math.Round(w * 9 / 16.0)); // portrait/narrow monitors
        return new Zone
        {
            Name = "Centered",
            X = b.Left + (b.Width - w) / 2,
            Y = b.Top + (b.Height - h) / 2,
            Width = w,
            Height = h,
        };
    }

    /// <summary>Upgrades settings saved by older builds.</summary>
    static void Migrate(AppSettings s)
    {
        if (s.Version < 2)
        {
            // v1 used Ctrl+Alt, which clashes with AltGr and GPU rotate shortcuts. Move to Ctrl+Alt+Shift.
            const uint oldMods = NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT;
            HotkeyBinding Up(HotkeyBinding b) => b.Modifiers == oldMods ? new HotkeyBinding(AppSettings.DefaultModifiers, b.VirtualKey) : b;
            foreach (var z in s.Zones) z.Hotkey = Up(z.Hotkey);
            s.NextZoneHotkey = Up(s.NextZoneHotkey);
            s.PrevZoneHotkey = Up(s.PrevZoneHotkey);
            s.PauseHotkey = Up(s.PauseHotkey);
            s.EditorHotkey = Up(s.EditorHotkey);

            // Untouched v1 default layout gets the new default (Centered first).
            if (s.Zones.Count == 2 && s.Zones[0].Name == "Left half" && s.Zones[1].Name == "Right half")
            {
                s.Zones.Clear();
                s.ActiveZoneId = null;
            }
            s.Version = AppSettings.CurrentVersion;
        }
    }

    public void Start()
    {
        _output = new ShareOutput();
        _output.Error += msg => Application.Current.Dispatcher.BeginInvoke(() => Status = msg);
        RegisterHotkeys();
        var initial = Zones.FirstOrDefault(z => z.Id == Settings.ActiveZoneId) ?? Zones.FirstOrDefault();
        if (initial != null) Activate(initial, highlight: false);
    }

    // ---- Zone switching ----------------------------------------------------------------

    public void Activate(Zone zone, bool highlight = true)
    {
        if (_output == null) return;
        if (ActiveZone != null) ActiveZone.IsActive = false;
        ActiveZone = zone;
        zone.IsActive = true;
        IsPaused = false;
        Settings.ActiveZoneId = zone.Id;

        try
        {
            _output.Show(zone, Settings.ShareMode, Settings.CaptureCursor, Settings.HideFromTaskbar);
            Status = $"Sharing zone {zone.Number}: {zone.Name} ({zone.SizeText})";
        }
        catch (Exception ex)
        {
            Status = "Failed to share zone: " + ex.Message;
        }

        if (highlight && Settings.HighlightOnSwitch) ZoneHighlight.Flash(zone);
        Persist();
    }

    public void Next() => Step(+1);
    public void Previous() => Step(-1);

    void Step(int delta)
    {
        if (Zones.Count == 0) return;
        int i = ActiveZone == null ? -1 : Zones.IndexOf(ActiveZone);
        Activate(Zones[((i + delta) % Zones.Count + Zones.Count) % Zones.Count]);
    }

    public void TogglePause()
    {
        if (_output == null) return;
        if (IsPaused)
        {
            if (ActiveZone != null) Activate(ActiveZone);
            return;
        }
        _output.Pause();
        IsPaused = true;
        Status = "Paused – share window shows black";
    }

    /// <summary>Re-applies the current zone, e.g. after changing share-window mode or cursor option.</summary>
    public void Refresh()
    {
        if (ActiveZone != null && !IsPaused) Activate(ActiveZone, highlight: false);
        Persist();
    }

    // ---- Zone list editing -------------------------------------------------------------

    /// <summary>Replaces the zones on the edited monitors with the editor's result.</summary>
    public void ApplyEditorResult(IReadOnlyList<Zone> zones)
    {
        var activeId = ActiveZone?.Id;
        Zones.Clear();
        foreach (var z in zones) Zones.Add(z);
        Settings.Zones = Zones.ToList();
        Renumber();
        RegisterHotkeys();

        var active = Zones.FirstOrDefault(z => z.Id == activeId) ?? Zones.FirstOrDefault();
        if (active != null) Activate(active, highlight: false);
        else { _output?.Pause(); ActiveZone = null; }
        Persist();
    }

    public void Remove(Zone zone)
    {
        Zones.Remove(zone);
        Settings.Zones = Zones.ToList();
        Renumber();
        RegisterHotkeys();
        if (ReferenceEquals(zone, ActiveZone))
        {
            ActiveZone = null;
            if (Zones.Count > 0) Activate(Zones[0], highlight: false); else TogglePause();
        }
        Persist();
    }

    public void Move(Zone zone, int delta)
    {
        int i = Zones.IndexOf(zone), j = i + delta;
        if (i < 0 || j < 0 || j >= Zones.Count) return;
        Zones.Move(i, j);
        Settings.Zones = Zones.ToList();
        Renumber();
        RegisterHotkeys();
        Persist();
    }

    void Renumber()
    {
        var monitors = MonitorService.GetMonitors();
        for (int i = 0; i < Zones.Count; i++)
        {
            var z = Zones[i];
            z.Number = i + 1;
            z.MonitorName = MonitorService.MonitorFor(z.Rect, monitors)?.DisplayName ?? "?";
            // Zones without a binding get Ctrl+Alt+1..9 by position.
            if (z.Hotkey.IsEmpty && i < 9 && !Zones.Any(o => o.Hotkey.SameAs(DefaultHotkeyFor(i))))
                z.Hotkey = DefaultHotkeyFor(i);
        }
    }

    static HotkeyBinding DefaultHotkeyFor(int index) =>
        new(AppSettings.DefaultModifiers, (uint)(0x31 + index));

    // ---- Hotkeys -----------------------------------------------------------------------

    public void RegisterHotkeys()
    {
        _hotkeys.UnregisterAll();
        var failed = new List<string>();

        void Reg(HotkeyBinding b, string label, Action a)
        {
            if (!_hotkeys.Register(b, a)) failed.Add($"{label} ({b})");
        }

        foreach (var z in Zones)
        {
            var zone = z;
            Reg(zone.Hotkey, $"Zone {zone.Number}", () => Activate(zone));
        }
        Reg(Settings.NextZoneHotkey, "Next zone", Next);
        Reg(Settings.PrevZoneHotkey, "Previous zone", Previous);
        Reg(Settings.PauseHotkey, "Pause", TogglePause);
        Reg(Settings.EditorHotkey, "Zone editor", () => EditorRequested?.Invoke());

        HotkeysChanged?.Invoke();
        if (failed.Count > 0)
        {
            Status = "Hotkeys in use by another app: " + string.Join(", ", failed);
            HotkeyConflicts?.Invoke(failed);
        }
    }

    public void SuspendHotkeys() => _hotkeys.UnregisterAll();

    /// <summary>After a binding is edited: drop it from anything else that used it, re-register, save.</summary>
    public void OnHotkeyEdited(HotkeyBinding edited)
    {
        if (!edited.IsEmpty)
        {
            foreach (var z in Zones.Where(z => !ReferenceEquals(z.Hotkey, edited) && z.Hotkey.SameAs(edited)))
                z.Hotkey = new HotkeyBinding();
            var s = Settings;
            if (!ReferenceEquals(s.NextZoneHotkey, edited) && s.NextZoneHotkey.SameAs(edited)) s.NextZoneHotkey = new();
            if (!ReferenceEquals(s.PrevZoneHotkey, edited) && s.PrevZoneHotkey.SameAs(edited)) s.PrevZoneHotkey = new();
            if (!ReferenceEquals(s.PauseHotkey, edited) && s.PauseHotkey.SameAs(edited)) s.PauseHotkey = new();
            if (!ReferenceEquals(s.EditorHotkey, edited) && s.EditorHotkey.SameAs(edited)) s.EditorHotkey = new();
        }
        RegisterHotkeys();
        Persist();
    }

    public void Persist()
    {
        Settings.Zones = Zones.ToList();
        try { SettingsService.Save(Settings); }
        catch (Exception ex) { Status = "Could not save settings: " + ex.Message; }
    }

    public void Dispose()
    {
        Persist();
        _hotkeys.Dispose();
        _output?.Dispose();
    }
}
