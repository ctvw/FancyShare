using System.Runtime.InteropServices;

namespace FancyShare.Interop;

[ComImport, Guid("56FDF342-FD6D-11d0-958A-006097C9A090"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface ITaskbarList
{
    void HrInit();
    void AddTab(IntPtr hwnd);
    void DeleteTab(IntPtr hwnd);
    void ActivateTab(IntPtr hwnd);
    void SetActiveAlt(IntPtr hwnd);
}

/// <summary>
/// Adds/removes a window's taskbar button without changing its styles, so share pickers
/// (which filter on styles such as WS_EX_TOOLWINDOW) still list it.
/// </summary>
public static class TaskbarList
{
    static ITaskbarList? _instance;

    static ITaskbarList? Instance
    {
        get
        {
            if (_instance != null) return _instance;
            try
            {
                var type = Type.GetTypeFromCLSID(new Guid("56FDF344-FD6D-11d0-958A-006097C9A090"));
                if (type == null) return null;
                var list = (ITaskbarList)Activator.CreateInstance(type)!;
                list.HrInit();
                _instance = list;
            }
            catch { _instance = null; }
            return _instance;
        }
    }

    public static void SetVisible(IntPtr hwnd, bool visible)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            if (visible) Instance?.AddTab(hwnd);
            else Instance?.DeleteTab(hwnd);
        }
        catch
        {
            // Explorer restarted under us: drop the stale proxy and retry once.
            _instance = null;
            try
            {
                if (visible) Instance?.AddTab(hwnd);
                else Instance?.DeleteTab(hwnd);
            }
            catch { }
        }
    }
}
