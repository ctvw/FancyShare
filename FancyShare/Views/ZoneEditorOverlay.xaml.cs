using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using FancyShare.Interop;
using FancyShare.Models;
using FancyShare.Services;

namespace FancyShare.Views;

/// <summary>Coordinates one overlay per monitor and owns the working copy of the zone list.</summary>
public sealed class ZoneEditorSession
{
    static ZoneEditorSession? _open;

    readonly ZoneManager _manager;
    readonly List<ZoneEditorOverlay> _overlays = new();

    /// <summary>Working copy, in final order. Overlays mutate these directly.</summary>
    public List<Zone> Zones { get; }
    public int Spacing { get; set; }

    public event Action? Changed;

    ZoneEditorSession(ZoneManager manager)
    {
        _manager = manager;
        Zones = manager.Zones.Select(z => z.CloneShallow()).ToList();
        for (int i = 0; i < Zones.Count; i++) Zones[i].Number = i + 1;
        Spacing = manager.Settings.EditorSpacing;
    }

    public static void Open(ZoneManager manager)
    {
        if (_open != null)
        {
            _open._overlays.FirstOrDefault()?.Activate();
            return;
        }
        var session = new ZoneEditorSession(manager);
        _open = session;
        foreach (var monitor in MonitorService.GetMonitors())
        {
            var overlay = new ZoneEditorOverlay(session, monitor);
            session._overlays.Add(overlay);
            overlay.Show();
        }
        session._overlays.FirstOrDefault(o => o.Monitor.IsPrimary)?.Activate();
    }

    public void NotifyChanged()
    {
        for (int i = 0; i < Zones.Count; i++) Zones[i].Number = i + 1;
        Changed?.Invoke();
    }

    public void Save()
    {
        _manager.Settings.EditorSpacing = Spacing;
        _manager.ApplyEditorResult(Zones.Where(z => z.Width >= 16 && z.Height >= 16).ToList());
        Close();
    }

    public void Close()
    {
        foreach (var o in _overlays.ToList()) o.CloseFromSession();
        _overlays.Clear();
        _open = null;
    }
}

public partial class ZoneEditorOverlay : Window
{
    const double EdgeGrip = 8;
    const double SnapDistance = 12;
    const double MinZone = 40;

    [Flags]
    enum Edge { None = 0, Left = 1, Top = 2, Right = 4, Bottom = 8 }
    enum DragMode { None, Draw, Move, Resize }

    sealed class ZoneVisual
    {
        public required Zone Zone;
        public required Border Root;
        public required TextBlock Number;
        public required TextBlock Name;
        public required TextBlock Size;
        public required Grid Label; // separate top layer so overlapped zones keep readable labels
        public Rect Rect; // DIPs, relative to this monitor
    }

    readonly ZoneEditorSession _session;
    readonly List<ZoneVisual> _visuals = new();
    readonly double _scale;
    bool _closingFromSession;

    ZoneVisual? _selected;
    DragMode _mode;
    Edge _edges;
    Point _dragStart;
    Rect _startRect;

    int _count = 3;
    int _spacing;
    Func<int, IEnumerable<Rect>>? _template;
    string _templateName = "";
    Wpf.Ui.Controls.Button? _templateButton;

    Point _toolbarDragStart;
    bool _toolbarDragging;
    readonly TranslateTransform _toolbarOffset = new();

    public MonitorInfo Monitor { get; }

    double CanvasW => Monitor.Bounds.Width / _scale;
    double CanvasH => Monitor.Bounds.Height / _scale;

    public ZoneEditorOverlay(ZoneEditorSession session, MonitorInfo monitor)
    {
        InitializeComponent();
        _session = session;
        Monitor = monitor;
        _scale = monitor.Scale;
        MonitorLabel.Text = $"{monitor.DisplayName} · {monitor.Bounds.Width} × {monitor.Bounds.Height}";
        _spacing = session.Spacing;
        CountText.Text = _count.ToString();
        SpacingText.Text = $"{_spacing} px";
        Toolbar.RenderTransform = _toolbarOffset;

        SourceInitialized += (_, _) => OverlayHelper.PlaceAndExclude(this, Monitor.Bounds, clickThrough: false);
        Loaded += (_, _) =>
        {
            // Second pass: after WPF has adopted the target monitor's DPI the size is exact.
            OverlayHelper.PlaceAndExclude(this, Monitor.Bounds, clickThrough: false);
            Toolbar.MaxWidth = Math.Max(400, CanvasW - 48);
            Rebuild();
            Feedback.Text = $"{_session.Zones.Count(IsOnThisMonitor)} zone(s) on this monitor. Pick a template or draw your own.";
        };
        session.Changed += Rebuild;
        Closed += (_, _) => session.Changed -= Rebuild;

        Surface.MouseLeftButtonDown += Surface_MouseDown;
        Surface.MouseMove += Surface_MouseMove;
        Surface.MouseLeftButtonUp += Surface_MouseUp;
        Surface.MouseRightButtonUp += Surface_RightClick;
        PreviewKeyDown += OnKey;
    }

    // ---- Coordinate conversion ------------------------------------------------------------

    Rect ToLocal(Zone z) => new(
        (z.X - Monitor.Bounds.Left) / _scale, (z.Y - Monitor.Bounds.Top) / _scale,
        z.Width / _scale, z.Height / _scale);

    void FromLocal(Zone z, Rect r)
    {
        int l = (int)Math.Round(r.Left * _scale) + Monitor.Bounds.Left;
        int t = (int)Math.Round(r.Top * _scale) + Monitor.Bounds.Top;
        int rr = (int)Math.Round(r.Right * _scale) + Monitor.Bounds.Left;
        int b = (int)Math.Round(r.Bottom * _scale) + Monitor.Bounds.Top;
        z.X = l; z.Y = t; z.Width = rr - l; z.Height = b - t;
    }

    bool IsOnThisMonitor(Zone z)
    {
        var cx = z.X + z.Width / 2; var cy = z.Y + z.Height / 2;
        var b = Monitor.Bounds;
        if (cx >= b.Left && cx < b.Right && cy >= b.Top && cy < b.Bottom) return true;
        // Zones whose center is off every monitor get shown on the nearest one.
        return MonitorService.MonitorFor(z.Rect)?.Handle == Monitor.Handle &&
               !MonitorService.GetMonitors().Any(m => cx >= m.Bounds.Left && cx < m.Bounds.Right && cy >= m.Bounds.Top && cy < m.Bounds.Bottom);
    }

    // ---- Visuals --------------------------------------------------------------------------

    void Rebuild()
    {
        var selectedId = _selected?.Zone.Id;
        Surface.Children.Clear();
        _visuals.Clear();
        _selected = null;
        // Big zones underneath so overlapping smaller ones (e.g. halves over Centered) stay visible and clickable.
        foreach (var z in _session.Zones.Where(IsOnThisMonitor).OrderByDescending(z => (long)z.Width * z.Height))
        {
            var v = CreateVisual(z);
            if (z.Id == selectedId) _selected = v;
        }
        UpdateVisuals();
    }

    ZoneVisual CreateVisual(Zone z)
    {
        var number = new TextBlock { FontSize = 64, FontWeight = FontWeights.Light, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center };
        var name = new TextBlock { FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var size = new TextBlock { FontSize = 12, Foreground = new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)), HorizontalAlignment = HorizontalAlignment.Center };
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        stack.Children.Add(number);
        stack.Children.Add(name);
        stack.Children.Add(size);

        var root = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(2),
        };
        var label = new Grid { IsHitTestVisible = false, Children = { stack } };
        Panel.SetZIndex(label, 1000);
        Surface.Children.Add(root);
        Surface.Children.Add(label);
        var v = new ZoneVisual { Zone = z, Root = root, Number = number, Name = name, Size = size, Label = label, Rect = ToLocal(z) };
        _visuals.Add(v);
        return v;
    }

    Color Accent => (Application.Current.TryFindResource("AccentFillColorDefault") as Color?) ?? Color.FromRgb(0, 120, 212);

    static readonly Color[] Palette =
    {
        Color.FromRgb(0x4C, 0xC2, 0xFF), Color.FromRgb(0xB1, 0x46, 0xC2), Color.FromRgb(0x6C, 0xCB, 0x5F),
        Color.FromRgb(0xFF, 0xB9, 0x00), Color.FromRgb(0xE7, 0x48, 0x56), Color.FromRgb(0x00, 0xB7, 0xC3),
    };

    /// <summary>First zone uses the accent; others rotate through distinct hues so overlaps stay readable.</summary>
    Color ColorFor(Zone z)
    {
        int i = Math.Max(0, z.Number - 1);
        return i == 0 ? Accent : Palette[(i - 1) % Palette.Length];
    }

    void UpdateVisuals()
    {
        foreach (var v in _visuals)
        {
            var accent = ColorFor(v.Zone);
            bool sel = ReferenceEquals(v, _selected);
            v.Root.Background = new SolidColorBrush(Color.FromArgb(sel ? (byte)120 : (byte)55, accent.R, accent.G, accent.B));
            v.Root.BorderBrush = sel ? Brushes.White : new SolidColorBrush(accent);
            v.Root.BorderThickness = new Thickness(sel ? 4 : 3);
            Canvas.SetLeft(v.Root, v.Rect.X);
            Canvas.SetTop(v.Root, v.Rect.Y);
            v.Root.Width = Math.Max(1, v.Rect.Width);
            v.Root.Height = Math.Max(1, v.Rect.Height);
            Canvas.SetLeft(v.Label, v.Rect.X);
            Canvas.SetTop(v.Label, v.Rect.Y);
            v.Label.Width = v.Root.Width;
            v.Label.Height = v.Root.Height;
            v.Number.Text = v.Zone.Number > 0 ? v.Zone.Number.ToString() : "+";
            v.Name.Text = v.Zone.Name;
            v.Size.Text = $"{(int)Math.Round(v.Rect.Width * _scale)} × {(int)Math.Round(v.Rect.Height * _scale)}";
            bool small = v.Rect.Height < 140 || v.Rect.Width < 120;
            v.Number.FontSize = small ? 28 : 64;
        }
    }

    // ---- Mouse interaction ----------------------------------------------------------------

    ZoneVisual? HitZone(Point p)
    {
        for (int i = _visuals.Count - 1; i >= 0; i--)
        {
            var r = _visuals[i].Rect;
            r.Inflate(EdgeGrip / 2, EdgeGrip / 2);
            if (r.Contains(p)) return _visuals[i];
        }
        return null;
    }

    static Edge HitEdges(Rect r, Point p)
    {
        var e = Edge.None;
        if (Math.Abs(p.X - r.Left) <= EdgeGrip) e |= Edge.Left;
        else if (Math.Abs(p.X - r.Right) <= EdgeGrip) e |= Edge.Right;
        if (Math.Abs(p.Y - r.Top) <= EdgeGrip) e |= Edge.Top;
        else if (Math.Abs(p.Y - r.Bottom) <= EdgeGrip) e |= Edge.Bottom;
        return e;
    }

    static Cursor CursorFor(Edge e) => e switch
    {
        Edge.Left or Edge.Right => Cursors.SizeWE,
        Edge.Top or Edge.Bottom => Cursors.SizeNS,
        Edge.Left | Edge.Top or Edge.Right | Edge.Bottom => Cursors.SizeNWSE,
        Edge.Right | Edge.Top or Edge.Left | Edge.Bottom => Cursors.SizeNESW,
        _ => Cursors.SizeAll,
    };

    void Surface_MouseDown(object sender, MouseButtonEventArgs e)
    {
        var p = e.GetPosition(Surface);
        var hit = HitZone(p);

        if (hit != null && e.ClickCount == 2)
        {
            Rename(hit);
            return;
        }

        _dragStart = p;
        if (hit != null)
        {
            _selected = hit;
            _startRect = hit.Rect;
            _edges = HitEdges(hit.Rect, p);
            _mode = _edges == Edge.None ? DragMode.Move : DragMode.Resize;
            // Bring to front so it's on top while dragging.
            Surface.Children.Remove(hit.Root);
            Surface.Children.Add(hit.Root);
            _visuals.Remove(hit);
            _visuals.Add(hit);
        }
        else
        {
            var zone = new Zone { Name = $"Zone {_session.Zones.Count + 1}" };
            var snapped = Snap(p, null);
            _startRect = new Rect(snapped, snapped);
            FromLocal(zone, _startRect);
            _session.Zones.Add(zone);
            for (int i = 0; i < _session.Zones.Count; i++) _session.Zones[i].Number = i + 1;
            _selected = CreateVisual(zone);
            _selected.Rect = _startRect;
            _mode = DragMode.Draw;
            _dragStart = snapped;
        }
        Surface.CaptureMouse();
        UpdateVisuals();
        Focus();
    }

    void Surface_MouseMove(object sender, MouseEventArgs e)
    {
        var p = e.GetPosition(Surface);
        if (_mode == DragMode.None || _selected == null)
        {
            var hit = HitZone(p);
            Surface.Cursor = hit == null ? Cursors.Cross : CursorFor(HitEdges(hit.Rect, p));
            return;
        }

        var v = _selected;
        switch (_mode)
        {
            case DragMode.Draw:
            {
                var q = Snap(p, v);
                v.Rect = new Rect(_dragStart, q);
                break;
            }
            case DragMode.Move:
            {
                var r = _startRect;
                r.Offset(p.X - _dragStart.X, p.Y - _dragStart.Y);
                r.X = Math.Clamp(r.X, 0, Math.Max(0, CanvasW - r.Width));
                r.Y = Math.Clamp(r.Y, 0, Math.Max(0, CanvasH - r.Height));
                if (!SnappingDisabled)
                {
                    r.X += SnapDelta(new[] { r.Left, r.Right }, XLines(v));
                    r.Y += SnapDelta(new[] { r.Top, r.Bottom }, YLines(v));
                }
                v.Rect = r;
                break;
            }
            case DragMode.Resize:
            {
                double l = _startRect.Left, t = _startRect.Top, rr = _startRect.Right, b = _startRect.Bottom;
                var q = Snap(p, v);
                if (_edges.HasFlag(Edge.Left)) l = Math.Min(q.X, rr - MinZone);
                if (_edges.HasFlag(Edge.Right)) rr = Math.Max(q.X, l + MinZone);
                if (_edges.HasFlag(Edge.Top)) t = Math.Min(q.Y, b - MinZone);
                if (_edges.HasFlag(Edge.Bottom)) b = Math.Max(q.Y, t + MinZone);
                v.Rect = new Rect(new Point(l, t), new Point(rr, b));
                break;
            }
        }
        FromLocal(v.Zone, v.Rect);
        UpdateVisuals();
    }

    void Surface_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_mode == DragMode.None) return;
        Surface.ReleaseMouseCapture();
        var v = _selected;
        var mode = _mode;
        _mode = DragMode.None;

        bool moved = v != null && v.Rect != _startRect;
        if (mode == DragMode.Draw && v != null && (v.Rect.Width < MinZone || v.Rect.Height < MinZone))
        {
            _session.Zones.Remove(v.Zone);
            _selected = null;
        }
        else if (moved)
        {
            StopTemplate();
        }
        _session.NotifyChanged();
    }

    void Surface_RightClick(object sender, MouseButtonEventArgs e)
    {
        var hit = HitZone(e.GetPosition(Surface));
        if (hit == null) return;
        _selected = hit;
        UpdateVisuals();

        var menu = new ContextMenu();
        void Add(string header, Action action)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        Add("Split vertically", () => Split(hit, vertical: true));
        Add("Split horizontally", () => Split(hit, vertical: false));
        Add("Fill monitor", () => { hit.Rect = new Rect(0, 0, CanvasW, CanvasH); FromLocal(hit.Zone, hit.Rect); _session.NotifyChanged(); });
        Add("Set size…", () => SetSize(hit));
        Add("Rename…", () => Rename(hit));
        menu.Items.Add(new Separator());
        Add("Delete", () => Delete(hit));
        menu.PlacementTarget = Surface;
        menu.IsOpen = true;
    }

    void Toolbar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        for (var d = e.OriginalSource as DependencyObject; d != null && d != Toolbar; d = VisualTreeHelper.GetParent(d))
            if (d is ButtonBase or TextBox) return;
        _toolbarDragStart = e.GetPosition(this);
        _toolbarDragging = true;
        Toolbar.CaptureMouse();
        e.Handled = true;
    }

    void Toolbar_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_toolbarDragging) return;
        var p = e.GetPosition(this);
        _toolbarOffset.X += p.X - _toolbarDragStart.X;
        _toolbarOffset.Y += p.Y - _toolbarDragStart.Y;
        _toolbarDragStart = p;
    }

    void Toolbar_MouseUp(object sender, MouseButtonEventArgs e)
    {
        _toolbarDragging = false;
        Toolbar.ReleaseMouseCapture();
    }

    // ---- Snapping -------------------------------------------------------------------------

    static bool SnappingDisabled => Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
    double Gap => _session.Spacing;

    List<double> XLines(ZoneVisual? except)
    {
        var lines = new List<double> { 0, CanvasW, Gap, CanvasW - Gap };
        foreach (var v in _visuals.Where(v => v != except))
            lines.AddRange(new[] { v.Rect.Left, v.Rect.Right, v.Rect.Left - Gap, v.Rect.Right + Gap });
        return lines;
    }

    List<double> YLines(ZoneVisual? except)
    {
        var lines = new List<double> { 0, CanvasH, Gap, CanvasH - Gap };
        foreach (var v in _visuals.Where(v => v != except))
            lines.AddRange(new[] { v.Rect.Top, v.Rect.Bottom, v.Rect.Top - Gap, v.Rect.Bottom + Gap });
        return lines;
    }

    /// <summary>Smallest offset that lands any of <paramref name="edges"/> on a snap line.</summary>
    static double SnapDelta(IEnumerable<double> edges, List<double> lines)
    {
        double best = 0, bestDist = SnapDistance + 1;
        foreach (var e in edges)
            foreach (var l in lines)
            {
                var d = Math.Abs(l - e);
                if (d < bestDist) { bestDist = d; best = l - e; }
            }
        return bestDist <= SnapDistance ? best : 0;
    }

    Point Snap(Point p, ZoneVisual? except)
    {
        p = new Point(Math.Clamp(p.X, 0, CanvasW), Math.Clamp(p.Y, 0, CanvasH));
        if (SnappingDisabled) return p;
        return new Point(p.X + SnapDelta(new[] { p.X }, XLines(except)), p.Y + SnapDelta(new[] { p.Y }, YLines(except)));
    }

    // ---- Zone commands --------------------------------------------------------------------

    void Split(ZoneVisual v, bool vertical)
    {
        var r = v.Rect;
        var g = Gap / 2;
        Rect a, b;
        if (vertical)
        {
            a = new Rect(r.Left, r.Top, Math.Max(1, r.Width / 2 - g), r.Height);
            b = new Rect(r.Left + r.Width / 2 + g, r.Top, Math.Max(1, r.Width / 2 - g), r.Height);
        }
        else
        {
            a = new Rect(r.Left, r.Top, r.Width, Math.Max(1, r.Height / 2 - g));
            b = new Rect(r.Left, r.Top + r.Height / 2 + g, r.Width, Math.Max(1, r.Height / 2 - g));
        }
        FromLocal(v.Zone, a);
        var zone = new Zone { Name = $"Zone {_session.Zones.Count + 1}" };
        FromLocal(zone, b);
        _session.Zones.Insert(_session.Zones.IndexOf(v.Zone) + 1, zone);
        StopTemplate();
        _session.NotifyChanged();
    }

    void Delete(ZoneVisual v)
    {
        _session.Zones.Remove(v.Zone);
        if (ReferenceEquals(_selected, v)) _selected = null;
        StopTemplate();
        _session.NotifyChanged();
    }

    /// <summary>Type exact pixel size/position. Position is relative to this monitor's top-left.</summary>
    void SetSize(ZoneVisual v)
    {
        var z = v.Zone;
        var b = Monitor.Bounds;
        Wpf.Ui.Controls.NumberBox Box(double value, double max) => new()
        {
            Value = value, Minimum = 0, Maximum = max, SmallChange = 1, MaxDecimalPlaces = 0,
            ClearButtonEnabled = false, Width = 130, Margin = new Thickness(0, 0, 8, 0),
            SpinButtonPlacementMode = Wpf.Ui.Controls.NumberBoxSpinButtonPlacementMode.Hidden,
        };
        var w = Box(z.Width, b.Width);
        var h = Box(z.Height, b.Height);
        var x = Box(z.X - b.Left, b.Width);
        var y = Box(z.Y - b.Top, b.Height);
        w.Minimum = h.Minimum = 16;

        TextBlock Label(string t) => new()
        {
            Text = t, FontSize = 12, Margin = new Thickness(2, 0, 0, 4),
            Foreground = (Brush)FindResource("TextFillColorSecondaryBrush"),
        };
        StackPanel Field(string label, Control box) => new() { Children = { Label(label), box } };

        var apply = new Wpf.Ui.Controls.Button { Content = "Apply", Appearance = Wpf.Ui.Controls.ControlAppearance.Primary, Margin = new Thickness(0, 0, 8, 0) };
        var center = new Wpf.Ui.Controls.Button { Content = "Center on monitor", Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Wpf.Ui.Controls.Button { Content = "Cancel" };
        var error = new TextBlock { Foreground = Brushes.OrangeRed, FontSize = 12, Margin = new Thickness(2, 8, 0, 0), TextWrapping = TextWrapping.Wrap, MaxWidth = 560 };

        var panel = new StackPanel
        {
            Children =
            {
                new TextBlock { Text = $"Zone {z.Number} · {z.Name} — size in pixels", FontWeight = FontWeights.SemiBold, FontSize = 15,
                                Margin = new Thickness(0, 0, 0, 10), Foreground = (Brush)FindResource("TextFillColorPrimaryBrush") },
                new StackPanel { Orientation = Orientation.Horizontal, Children = { Field("Width", w), Field("Height", h), Field("X (from monitor left)", x), Field("Y (from monitor top)", y) } },
                error,
                new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0), Children = { apply, center, cancel } },
            },
        };
        var popup = new Popup
        {
            PlacementTarget = v.Root,
            Placement = PlacementMode.Center,
            StaysOpen = false,
            AllowsTransparency = true,
            Child = new Border
            {
                Padding = new Thickness(16),
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                BorderBrush = (Brush)FindResource("ControlStrokeColorDefaultBrush"),
                Background = (Brush)FindResource("SolidBackgroundFillColorBaseBrush"),
                Child = panel,
            },
        };

        // Read the text: Enter can arrive before NumberBox commits what was typed into Value.
        int Val(Wpf.Ui.Controls.NumberBox nb) =>
            double.TryParse(nb.Text, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.CurrentCulture, out var d)
                ? (int)Math.Round(d) : (int)Math.Round(nb.Value ?? 0);
        void Apply()
        {
            int ww = Val(w), hh = Val(h), xx = Val(x), yy = Val(y);
            if (ww < 16 || hh < 16) { error.Text = "Width and height must be at least 16 px."; return; }
            if (ww > b.Width || hh > b.Height) { error.Text = $"Max size on this monitor is {b.Width} × {b.Height}."; return; }
            // Keep the zone on the monitor: shift position rather than rejecting.
            xx = Math.Clamp(xx, 0, b.Width - ww);
            yy = Math.Clamp(yy, 0, b.Height - hh);
            z.X = b.Left + xx; z.Y = b.Top + yy; z.Width = ww; z.Height = hh;
            v.Rect = ToLocal(z);
            popup.IsOpen = false;
            StopTemplate();
            _session.NotifyChanged();
            Feedback.Text = $"Zone {z.Number} set to {ww} × {hh} at {xx}, {yy}.";
        }
        apply.Click += (_, _) => Apply();
        cancel.Click += (_, _) => popup.IsOpen = false;
        center.Click += (_, _) =>
        {
            x.Value = Math.Max(0, (b.Width - Val(w)) / 2);
            y.Value = Math.Max(0, (b.Height - Val(h)) / 2);
        };
        panel.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { Apply(); e.Handled = true; }
            else if (e.Key == Key.Escape) { popup.IsOpen = false; e.Handled = true; }
        };
        popup.IsOpen = true;
        w.Focus();
    }

    void Rename(ZoneVisual v)
    {
        var box = new TextBox
        {
            Text = v.Zone.Name,
            MinWidth = 180,
            FontSize = 16,
        };
        var popup = new Popup
        {
            PlacementTarget = v.Root,
            Placement = PlacementMode.Center,
            StaysOpen = false,
            AllowsTransparency = true,
            Child = new Border
            {
                Padding = new Thickness(8),
                CornerRadius = new CornerRadius(8),
                Background = (Brush)FindResource("SolidBackgroundFillColorBaseBrush"),
                Child = box,
            },
        };
        void Commit()
        {
            if (!popup.IsOpen) return;
            popup.IsOpen = false;
            var name = box.Text.Trim();
            if (name.Length > 0) v.Zone.Name = name;
            _session.NotifyChanged();
        }
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { Commit(); e.Handled = true; }
            else if (e.Key == Key.Escape) { popup.IsOpen = false; e.Handled = true; }
        };
        popup.Closed += (_, _) => Commit();
        popup.IsOpen = true;
        box.Focus();
        box.SelectAll();
    }

    // ---- Templates ------------------------------------------------------------------------

    int Count => _count;

    void UseTemplate(string name, Wpf.Ui.Controls.Button button, Func<int, IEnumerable<Rect>> template)
    {
        _template = template;
        _templateName = name;
        if (_templateButton != null) _templateButton.Appearance = Wpf.Ui.Controls.ControlAppearance.Secondary;
        _templateButton = button;
        button.Appearance = Wpf.Ui.Controls.ControlAppearance.Info;
        ApplyTemplate(template(Count));
        Feedback.Text = $"{name}: {Count} zone(s), spacing {_session.Spacing}px. Change Zones/Spacing to adjust, or edit zones directly.";
    }

    // Count/spacing are live: changing them re-applies the last template, like FancyZones.
    void CountDown_Click(object sender, RoutedEventArgs e) => SetCount(_count - 1);
    void CountUp_Click(object sender, RoutedEventArgs e) => SetCount(_count + 1);
    void SpacingDown_Click(object sender, RoutedEventArgs e) => SetSpacing(_spacing - 4);
    void SpacingUp_Click(object sender, RoutedEventArgs e) => SetSpacing(_spacing + 4);

    void SetCount(int value)
    {
        _count = Math.Clamp(value, 1, 9);
        CountText.Text = _count.ToString();
        OnLayoutParamsChanged();
    }

    void SetSpacing(int value)
    {
        _spacing = Math.Clamp(value, 0, 64);
        SpacingText.Text = $"{_spacing} px";
        OnLayoutParamsChanged();
    }

    void OnLayoutParamsChanged()
    {
        _session.Spacing = _spacing;
        if (_template != null)
        {
            ApplyTemplate(_template(Count));
            Feedback.Text = $"{_templateName}: {Count} zone(s), spacing {_session.Spacing}px.";
        }
        else
        {
            Feedback.Text = $"Spacing {_session.Spacing}px (used by snapping and templates). Zones count applies when you pick a template.";
        }
    }

    void ApplyTemplate(IEnumerable<Rect> rects)
    {
        _session.Spacing = _spacing;
        // Template rects are expressed in the work area (taskbar excluded), relative to this monitor.
        var wa = new Rect((Monitor.WorkArea.Left - Monitor.Bounds.Left) / _scale, (Monitor.WorkArea.Top - Monitor.Bounds.Top) / _scale,
                          Monitor.WorkArea.Width / _scale, Monitor.WorkArea.Height / _scale);
        double g = _session.Spacing;

        var mine = _session.Zones.Where(IsOnThisMonitor).ToList();
        int insertAt = mine.Count > 0 ? _session.Zones.IndexOf(mine[0]) : _session.Zones.Count;
        foreach (var z in mine) _session.Zones.Remove(z);

        int i = 0;
        foreach (var unit in rects)
        {
            // unit is in 0..1 space; apply outer + inner spacing.
            var r = new Rect(
                wa.Left + g + unit.Left * (wa.Width - g),
                wa.Top + g + unit.Top * (wa.Height - g),
                Math.Max(MinZone, unit.Width * (wa.Width - g) - g),
                Math.Max(MinZone, unit.Height * (wa.Height - g) - g));
            // Reuse existing zone objects so names and hotkeys survive re-layout.
            // Reuse zone objects so ids/hotkeys survive, but rename: old names ("Centered") would now be wrong.
            var zone = i < mine.Count ? mine[i] : new Zone();
            zone.Name = $"Zone {Math.Min(insertAt + i, _session.Zones.Count) + 1}";
            FromLocal(zone, r);
            _session.Zones.Insert(Math.Min(insertAt + i, _session.Zones.Count), zone);
            i++;
        }
        _session.NotifyChanged();
    }

    static IEnumerable<Rect> ColumnsLayout(int n) => Enumerable.Range(0, n).Select(i => new Rect((double)i / n, 0, 1.0 / n, 1));
    static IEnumerable<Rect> RowsLayout(int n) => Enumerable.Range(0, n).Select(i => new Rect(0, (double)i / n, 1, 1.0 / n));

    static IEnumerable<Rect> GridLayout(int n)
    {
        int cols = (int)Math.Ceiling(Math.Sqrt(n));
        int rows = (int)Math.Ceiling((double)n / cols);
        int k = 0;
        for (int r = 0; r < rows; r++)
        {
            int inRow = Math.Min(cols, n - k);
            for (int c = 0; c < inRow; c++, k++)
                yield return new Rect((double)c / inRow, (double)r / rows, 1.0 / inRow, 1.0 / rows);
        }
    }

    static IEnumerable<Rect> PriorityLayout(int n)
    {
        if (n < 3) return ColumnsLayout(n);
        var list = new List<Rect>();
        int left = (int)Math.Ceiling((n - 1) / 2.0), right = n - 1 - left;
        for (int i = 0; i < left; i++) list.Add(new Rect(0, (double)i / left, 0.25, 1.0 / left));
        list.Add(new Rect(0.25, 0, 0.5, 1));
        for (int i = 0; i < right; i++) list.Add(new Rect(0.75, (double)i / right, 0.25, 1.0 / right));
        return list;
    }

    void Columns_Click(object sender, RoutedEventArgs e) => UseTemplate("Columns", ColumnsBtn, ColumnsLayout);
    void Rows_Click(object sender, RoutedEventArgs e) => UseTemplate("Rows", RowsBtn, RowsLayout);
    void Grid_Click(object sender, RoutedEventArgs e) => UseTemplate("Grid", GridBtn, GridLayout);
    void Priority_Click(object sender, RoutedEventArgs e) => UseTemplate("Priority", PriorityBtn, PriorityLayout);

    /// <summary>
    /// Centered 16:9 (full height) plus an 8:9 zone each side — on 32:9 that's 1280 | 2560 | 1280.
    /// Uses full monitor bounds and no spacing so the shared resolutions are exact.
    /// </summary>
    void Wide_Click(object sender, RoutedEventArgs e)
    {
        var b = Monitor.Bounds;
        var center = ZoneManager.CenteredZone(b);
        int leftW = center.X - b.Left;
        int rightW = b.Right - (center.X + center.Width);
        if (leftW < 16 || rightW < 16)
        {
            Feedback.Text = "This monitor isn't wider than 16:9, so there's no room for side zones.";
            return;
        }
        var rects = new List<(string Name, RECT Rect)>
        {
            ("Centered 16:9", new RECT(center.X, center.Y, center.X + center.Width, center.Y + center.Height)),
            ("Left side", new RECT(b.Left, b.Top, b.Left + leftW, b.Bottom)),
            ("Right side", new RECT(b.Right - rightW, b.Top, b.Right, b.Bottom)),
        };

        var mine = _session.Zones.Where(IsOnThisMonitor).ToList();
        int insertAt = mine.Count > 0 ? _session.Zones.IndexOf(mine[0]) : _session.Zones.Count;
        foreach (var z in mine) _session.Zones.Remove(z);
        for (int i = 0; i < rects.Count; i++)
        {
            // Reuse zone objects so ids and hotkeys carry over.
            var zone = i < mine.Count ? mine[i] : new Zone();
            var r = rects[i].Rect;
            zone.Name = rects[i].Name;
            zone.X = r.Left; zone.Y = r.Top; zone.Width = r.Width; zone.Height = r.Height;
            _session.Zones.Insert(Math.Min(insertAt + i, _session.Zones.Count), zone);
        }
        StopTemplate();
        if (_templateButton != null) _templateButton.Appearance = Wpf.Ui.Controls.ControlAppearance.Secondary;
        WideBtn.Appearance = Wpf.Ui.Controls.ControlAppearance.Info;
        _templateButton = WideBtn;
        _session.NotifyChanged();
        Feedback.Text = $"Centered {center.Width} × {center.Height}, sides {leftW} × {b.Height} and {rightW} × {b.Height}.";
    }

    void Center_Click(object sender, RoutedEventArgs e)
    {
        var zone = ZoneManager.CenteredZone(Monitor.Bounds);
        if (_session.Zones.Any(z => z.Name == zone.Name)) zone.Name = $"Centered {_session.Zones.Count + 1}";
        _session.Zones.Add(zone);
        StopTemplate();
        _session.NotifyChanged();
        _selected = _visuals.FirstOrDefault(v => v.Zone == zone);
        UpdateVisuals();
        Feedback.Text = $"Added “{zone.Name}” {zone.Width} × {zone.Height}, centered. Overlapping zones are fine.";
    }

    /// <summary>Manual edits detach the layout from the template so count/spacing stop rewriting it.</summary>
    void StopTemplate()
    {
        _template = null;
        if (_templateButton != null) _templateButton.Appearance = Wpf.Ui.Controls.ControlAppearance.Secondary;
        _templateButton = null;
    }

    void Clear_Click(object sender, RoutedEventArgs e)
    {
        foreach (var z in _session.Zones.Where(IsOnThisMonitor).ToList()) _session.Zones.Remove(z);
        _selected = null;
        StopTemplate();
        _session.NotifyChanged();
        Feedback.Text = "Cleared. Draw zones or pick a template.";
    }

    void Save_Click(object sender, RoutedEventArgs e)
    {
        _session.Spacing = _spacing;
        _session.Save();
    }

    void Cancel_Click(object sender, RoutedEventArgs e) => _session.Close();

    void OnKey(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is TextBox) return;
        if (e.Key == Key.Escape) { _session.Close(); e.Handled = true; }
        else if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control) { _session.Save(); e.Handled = true; }
        else if (e.Key == Key.Delete && _selected != null) { Delete(_selected); e.Handled = true; }
    }

    public void CloseFromSession()
    {
        _closingFromSession = true;
        Close();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // Alt+F4 on one overlay cancels the whole editor.
        if (!_closingFromSession)
        {
            e.Cancel = true;
            Dispatcher.BeginInvoke(_session.Close);
        }
        base.OnClosing(e);
    }
}
