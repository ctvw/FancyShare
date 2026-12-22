using System.Runtime.InteropServices;
using FancyShare.Interop;
using FancyShare.Models;
using FancyShare.Services;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Windows.Foundation.Metadata;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;

namespace FancyShare.Capture;

/// <summary>
/// The window that Teams/Discord share. Captures the monitor under the active zone with
/// Windows.Graphics.Capture, crops the zone out on the GPU and presents it to a flip-model
/// swap chain on a plain Win32 window.
/// </summary>
public sealed class ShareOutput : IDisposable
{
    const string ClassName = "FancyShare.ShareWindow";
    const int OffscreenGap = 400;

    static WndProc? _wndProcKeepAlive;
    static bool _classRegistered;

    // Explorer broadcasts this when the taskbar is (re)created; hidden buttons come back then.
    static readonly uint TaskbarCreatedMsg = NativeMethods.RegisterWindowMessage("TaskbarCreated");
    static ShareOutput? _current;
    bool _hideFromTaskbar;

    readonly object _lock = new();
    readonly ID3D11Device _device;
    readonly ID3D11DeviceContext _context;
    readonly IDirect3DDevice _winrtDevice;

    IntPtr _hwnd;
    IDXGISwapChain1? _swapChain;
    ShareWindowMode _mode;
    int _width, _height;
    RECT _crop;               // relative to captured monitor
    bool _paused;
    bool _previewPlaced;

    GraphicsCaptureItem? _item;
    Direct3D11CaptureFramePool? _pool;
    GraphicsCaptureSession? _session;
    Windows.Graphics.SizeInt32 _poolSize;

    // Cached per swap chain; flip-model buffer 0 is always the current back buffer.
    ID3D11Texture2D? _backBuffer;
    ID3D11RenderTargetView? _backRtv;
    long _lastErrorTicks;

    /// <summary>Share apps send at most 30–60 fps; capturing faster only burns GPU on high-refresh monitors.</summary>
    static readonly TimeSpan MinFrameInterval = TimeSpan.FromSeconds(1.0 / 60);

    public event Action<string>? Error;

    public IntPtr Handle => _hwnd;
    public bool IsRunning => _session != null || _paused;

    public ShareOutput()
    {
        D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
            new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1 },
            out _device!, out _context!).CheckError();
        using (var mt = _device.QueryInterfaceOrNull<ID3D11Multithread>())
            mt?.SetMultithreadProtected(true);
        _winrtDevice = WinRtInterop.CreateWinRtDevice(_device);
        _current = this;

        if (ApiInformation.IsMethodPresent("Windows.Graphics.Capture.GraphicsCaptureAccess", "RequestAccessAsync"))
        {
            // Lets us turn off the yellow capture border on Windows 11. Best effort.
            try { _ = GraphicsCaptureAccess.RequestAccessAsync(GraphicsCaptureAccessKind.Borderless); } catch { }
        }
    }

    /// <summary>Start (or retarget) sharing the given zone.</summary>
    public void Show(Zone zone, ShareWindowMode mode, bool captureCursor, bool hideFromTaskbar)
    {
        _hideFromTaskbar = hideFromTaskbar;
        var monitor = MonitorService.MonitorFor(zone.Rect);
        if (monitor == null) { Error?.Invoke("No monitor found for zone."); return; }

        int w = Math.Max(16, zone.Width), h = Math.Max(16, zone.Height);

        StopCapture();

        if (_hwnd == IntPtr.Zero || mode != _mode)
            CreateWindow(mode, w, h);

        lock (_lock)
        {
            _paused = false;
            _crop = new RECT(zone.X - monitor.Bounds.Left, zone.Y - monitor.Bounds.Top,
                             zone.X - monitor.Bounds.Left + w, zone.Y - monitor.Bounds.Top + h);
            if (w != _width || h != _height)
            {
                _width = w; _height = h;
                ReleaseTargets();
                _swapChain!.ResizeBuffers(2, (uint)w, (uint)h, Format.B8G8R8A8_UNorm, SwapChainFlags.None).CheckError();
            }
            ClearToBlack();
        }

        PlaceWindow(monitor, w, h);
        NativeMethods.SetWindowText(_hwnd, $"FancyShare – {zone.Name}");
        TaskbarList.SetVisible(_hwnd, !_hideFromTaskbar);

        StartCapture(monitor, captureCursor);
    }

    /// <summary>Freeze output to a black frame. The window stays shareable.</summary>
    public void Pause()
    {
        StopCapture();
        lock (_lock)
        {
            _paused = true;
            if (_swapChain != null) ClearToBlack();
        }
        if (_hwnd != IntPtr.Zero) NativeMethods.SetWindowText(_hwnd, "FancyShare – paused");
    }

    void StartCapture(MonitorInfo monitor, bool captureCursor)
    {
        try
        {
            var item = WinRtInterop.CreateItemForMonitor(monitor.Handle);
            var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(_winrtDevice,
                DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, item.Size);
            var session = pool.CreateCaptureSession(item);
            session.IsCursorCaptureEnabled = captureCursor;
            if (ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "MinUpdateInterval"))
            {
                try { session.MinUpdateInterval = MinFrameInterval; } catch { }
            }
            if (ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsBorderRequired"))
            {
                try { session.IsBorderRequired = false; } catch { }
            }

            lock (_lock)
            {
                _item = item; _pool = pool; _session = session; _poolSize = item.Size;
            }
            pool.FrameArrived += OnFrameArrived;
            session.StartCapture();
        }
        catch (Exception ex)
        {
            Error?.Invoke("Could not start screen capture: " + ex.Message);
        }
    }

    void StopCapture()
    {
        Direct3D11CaptureFramePool? pool;
        GraphicsCaptureSession? session;
        lock (_lock)
        {
            pool = _pool; session = _session;
            _pool = null; _session = null; _item = null;
        }
        if (pool != null) pool.FrameArrived -= OnFrameArrived;
        session?.Dispose();
        pool?.Dispose();
    }

    void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        using var frame = sender.TryGetNextFrame();
        if (frame == null) return;

        lock (_lock)
        {
            if (!ReferenceEquals(sender, _pool) || _swapChain == null || _paused) return;
            try
            {
                if (frame.ContentSize.Width != _poolSize.Width || frame.ContentSize.Height != _poolSize.Height)
                {
                    // Monitor resolution changed; next frame will have the new size.
                    _poolSize = frame.ContentSize;
                    sender.Recreate(_winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _poolSize);
                    return;
                }

                using var source = WinRtInterop.GetTexture(frame.Surface);
                var desc = source.Description;
                int left = Math.Clamp(_crop.Left, 0, (int)desc.Width);
                int top = Math.Clamp(_crop.Top, 0, (int)desc.Height);
                int right = Math.Clamp(_crop.Right, left, (int)desc.Width);
                int bottom = Math.Clamp(_crop.Bottom, top, (int)desc.Height);

                var back = EnsureTargets();
                if (right - left < _width || bottom - top < _height)
                    _context.ClearRenderTargetView(_backRtv!, new Color4(0, 0, 0, 1));
                if (right > left && bottom > top)
                {
                    _context.CopySubresourceRegion(back, 0, (uint)(left - _crop.Left), (uint)(top - _crop.Top), 0,
                        source, 0, new Box(left, top, 0, right, bottom, 1));
                }
                _swapChain.Present(0, PresentFlags.None);
            }
            catch (Exception ex)
            {
                // Throttled: a persistent failure must not flood the UI thread every frame.
                var now = Environment.TickCount64;
                if (now - _lastErrorTicks > 2000)
                {
                    _lastErrorTicks = now;
                    Error?.Invoke("Frame error: " + ex.Message);
                }
            }
        }
    }

    void ClearToBlack()
    {
        EnsureTargets();
        _context.ClearRenderTargetView(_backRtv!, new Color4(0, 0, 0, 1));
        _swapChain!.Present(0, PresentFlags.None);
    }

    /// <summary>Caller holds _lock.</summary>
    ID3D11Texture2D EnsureTargets()
    {
        if (_backBuffer == null)
        {
            _backBuffer = _swapChain!.GetBuffer<ID3D11Texture2D>(0);
            _backRtv = _device.CreateRenderTargetView(_backBuffer);
        }
        return _backBuffer;
    }

    /// <summary>Caller holds _lock. Must run before ResizeBuffers or swap chain release.</summary>
    void ReleaseTargets()
    {
        _backRtv?.Dispose();
        _backBuffer?.Dispose();
        _backRtv = null;
        _backBuffer = null;
    }

    // ---- Win32 window -------------------------------------------------------------------

    static void EnsureClass()
    {
        if (_classRegistered) return;
        _wndProcKeepAlive = WindowProc;
        var hInstance = NativeMethods.GetModuleHandle(null);
        var wc = new WNDCLASSEX
        {
            cbSize = Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcKeepAlive),
            hInstance = hInstance,
            hCursor = NativeMethods.LoadCursor(IntPtr.Zero, 32512),
            hbrBackground = NativeMethods.GdiGetStockObject(4), // BLACK_BRUSH
            lpszClassName = ClassName,
            hIcon = NativeMethods.LoadImage(hInstance, "#32512", 1, 0, 0, 0x40),
        };
        // "#32512" is the resource id the SDK uses for <ApplicationIcon>.
        wc.hIconSm = wc.hIcon;
        if (NativeMethods.RegisterClassEx(ref wc) == 0)
            throw new InvalidOperationException("RegisterClassEx failed: " + Marshal.GetLastWin32Error());
        _classRegistered = true;
    }

    static IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case NativeMethods.WM_ERASEBKGND:
                return new IntPtr(1);
            case NativeMethods.WM_CLOSE:
                // Closing would end the share. The app controls the window's lifetime.
                return IntPtr.Zero;
        }
        if (msg == TaskbarCreatedMsg && _current != null && _current._hwnd == hWnd && _current._hideFromTaskbar)
            TaskbarList.SetVisible(hWnd, false);
        return NativeMethods.DefWindowProc(hWnd, msg, wParam, lParam);
    }

    static (int style, int exStyle) StylesFor(ShareWindowMode mode) => mode switch
    {
        ShareWindowMode.Preview => (NativeMethods.WS_OVERLAPPEDWINDOW, NativeMethods.WS_EX_APPWINDOW),
        // No WS_EX_NOACTIVATE: it hides the window from Alt+Tab-style enumerations, which Discord's picker uses.
        _ => (NativeMethods.WS_POPUP, NativeMethods.WS_EX_APPWINDOW),
    };

    void CreateWindow(ShareWindowMode mode, int w, int h)
    {
        EnsureClass();
        DestroyWindow();

        var (style, exStyle) = StylesFor(mode);
        var vs = NativeMethods.VirtualScreen;
        _hwnd = NativeMethods.CreateWindowEx(exStyle, ClassName, "FancyShare", style,
            vs.Right + OffscreenGap, vs.Top, w, h, IntPtr.Zero, IntPtr.Zero, NativeMethods.GetModuleHandle(null), IntPtr.Zero);
        if (_hwnd == IntPtr.Zero)
            throw new InvalidOperationException("CreateWindowEx failed: " + Marshal.GetLastWin32Error());

        _mode = mode;
        _previewPlaced = false;
        _width = w; _height = h;

        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory2>();
        var desc = new SwapChainDescription1
        {
            Width = (uint)w,
            Height = (uint)h,
            Format = Format.B8G8R8A8_UNorm,
            BufferCount = 2,
            BufferUsage = Usage.RenderTargetOutput,
            SampleDescription = new SampleDescription(1, 0),
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipDiscard,
            AlphaMode = AlphaMode.Ignore,
        };
        lock (_lock)
        {
            _swapChain = factory.CreateSwapChainForHwnd(_device, _hwnd, desc, null, null);
            factory.MakeWindowAssociation(_hwnd, WindowAssociationFlags.IgnoreAll);
        }

        NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_SHOWNOACTIVATE);
    }

    void PlaceWindow(MonitorInfo zoneMonitor, int w, int h)
    {
        var (style, exStyle) = StylesFor(_mode);
        var r = new RECT(0, 0, w, h);
        var dpi = NativeMethods.GetDpiForWindow(_hwnd);
        NativeMethods.AdjustWindowRectExForDpi(ref r, style, false, exStyle, dpi == 0 ? 96 : dpi);
        int ww = r.Width, wh = r.Height;
        var vs = NativeMethods.VirtualScreen;

        switch (_mode)
        {
            case ShareWindowMode.OffScreen:
            {
                // Leave one pixel column on the rightmost monitor: share pickers (Discord) skip windows that
                // don't intersect any monitor. Bottom of the Z-order, so it's effectively invisible.
                var monitors = MonitorService.GetMonitors();
                var edge = monitors.OrderByDescending(m => m.Bounds.Right).ThenBy(m => m.Bounds.Top).FirstOrDefault() ?? zoneMonitor;
                NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_BOTTOM, edge.Bounds.Right - 1, edge.Bounds.Top, ww, wh,
                    NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
                break;
            }

            case ShareWindowMode.Behind:
            {
                // Prefer a monitor that doesn't contain the zone so an exposed desktop can't feed back.
                var monitors = MonitorService.GetMonitors();
                var target = monitors.FirstOrDefault(m => m.Handle != zoneMonitor.Handle) ?? zoneMonitor;
                NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_BOTTOM, target.WorkArea.Left, target.WorkArea.Top, ww, wh,
                    NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
                break;
            }

            case ShareWindowMode.Preview:
                if (!_previewPlaced)
                {
                    var monitors = MonitorService.GetMonitors();
                    var target = monitors.FirstOrDefault(m => m.Handle != zoneMonitor.Handle) ?? zoneMonitor;
                    var wa = target.WorkArea;
                    // Scale the preview down so it fits on the target monitor.
                    double fit = Math.Min(1.0, Math.Min(wa.Width * 0.6 / ww, wa.Height * 0.6 / wh));
                    int pw = (int)(ww * fit), ph = (int)(wh * fit);
                    var (px, py) = PreviewSpot(wa, pw, ph, _crop, zoneMonitor);
                    NativeMethods.SetWindowPos(_hwnd, IntPtr.Zero, px, py, pw, ph,
                        NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
                    _previewPlaced = true;
                }
                else
                {
                    // Keep where the user put it; match the zone's aspect ratio at the current width.
                    NativeMethods.GetWindowRect(_hwnd, out var cur);
                    double scale = (double)cur.Width / ww;
                    NativeMethods.SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, cur.Width, (int)(wh * scale),
                        NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
                }
                break;
        }
    }

    /// <summary>
    /// Picks a spot in the work area that doesn't overlap the zone (a preview inside its own zone
    /// would mirror itself). Tries right, left, below, above; falls back to centered.
    /// </summary>
    static (int x, int y) PreviewSpot(RECT wa, int w, int h, RECT cropOnMonitor, MonitorInfo zoneMonitor)
    {
        var zone = new RECT(cropOnMonitor.Left + zoneMonitor.Bounds.Left, cropOnMonitor.Top + zoneMonitor.Bounds.Top,
                            cropOnMonitor.Right + zoneMonitor.Bounds.Left, cropOnMonitor.Bottom + zoneMonitor.Bounds.Top);
        int cy = Math.Clamp(zone.Top, wa.Top, Math.Max(wa.Top, wa.Bottom - h));
        int cx = Math.Clamp(zone.Left, wa.Left, Math.Max(wa.Left, wa.Right - w));
        var candidates = new (int x, int y)[]
        {
            (zone.Right + 16, cy),
            (zone.Left - 16 - w, cy),
            (cx, zone.Bottom + 16),
            (cx, zone.Top - 16 - h),
        };
        foreach (var (x, y) in candidates)
        {
            bool inside = x >= wa.Left && y >= wa.Top && x + w <= wa.Right && y + h <= wa.Bottom;
            bool overlaps = x < zone.Right && x + w > zone.Left && y < zone.Bottom && y + h > zone.Top;
            if (inside && !overlaps) return (x, y);
        }
        return (wa.Left + (wa.Width - w) / 2, wa.Top + (wa.Height - h) / 2);
    }

    void DestroyWindow()
    {
        lock (_lock)
        {
            ReleaseTargets();
            _swapChain?.Dispose();
            _swapChain = null;
        }
        if (_hwnd != IntPtr.Zero)
        {
            NativeMethods.DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        StopCapture();
        DestroyWindow();
        (_winrtDevice as IDisposable)?.Dispose();
        _context.Dispose();
        _device.Dispose();
    }
}
