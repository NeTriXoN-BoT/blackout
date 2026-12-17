using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

// Monitors as the desktop (GDI) sees them right now.
public static class DesktopMonitors
{
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MONITORINFOEX { public int cbSize; public RECT rcMonitor; public RECT rcWork; public uint dwFlags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice; }
    delegate bool MonEnumProc(IntPtr h, IntPtr hdc, ref RECT r, IntPtr d);

    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonEnumProc cb, IntPtr d);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr h, ref MONITORINFOEX mi);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);

    public class Monitor { public IntPtr Handle; public RECT Bounds, Work; public bool Primary; public string Device; }

    static Monitor Info(IntPtr h)
    {
        var mi = new MONITORINFOEX();
        mi.cbSize = Marshal.SizeOf(typeof(MONITORINFOEX));
        if (h == IntPtr.Zero || !GetMonitorInfo(h, ref mi)) return null;
        return new Monitor { Handle = h, Bounds = mi.rcMonitor, Work = mi.rcWork, Primary = (mi.dwFlags & 1) != 0, Device = mi.szDevice };
    }

    public static List<Monitor> All()
    {
        var res = new List<Monitor>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr dc, ref RECT r, IntPtr d) =>
        {
            var m = Info(h);
            if (m != null) res.Add(m);
            return true;
        }, IntPtr.Zero);
        return res;
    }

    public static Monitor Primary()
    {
        foreach (var m in All()) if (m.Primary) return m;
        return null;
    }

    public static Monitor ForWindow(IntPtr hwnd) { return Info(MonitorFromWindow(hwnd, 2 /*MONITOR_DEFAULTTONEAREST*/)); }
}

// Is a fullscreen app (a game, a fullscreen video, a presentation) in front? While one is, Blackout
// changes no monitor layout: every change makes games re-check their screens (stutters, windows
// jumping, losing fullscreen).
public static class Fullscreen
{
    public enum Kind { None, Borderless, Exclusive }

    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out DesktopMonitors.RECT r);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int index);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder name, int size);

    const int GWL_STYLE = -16;
    const int WS_CAPTION = 0x00C00000;
    static readonly int ownPid = Process.GetCurrentProcess().Id;

    public static Kind Current()
    {
        int s;
        if (SHQueryUserNotificationState(out s) == 0)
        {
            if (s == 3) return Kind.Exclusive;    // QUNS_RUNNING_D3D_FULL_SCREEN
            if (s == 2) return Kind.Borderless;   // QUNS_BUSY: a fullscreen app or presentation mode
        }
        return ForegroundCoversItsMonitor() ? Kind.Borderless : Kind.None;
    }

    // Backup for games Windows does not report: the window in front covers its whole monitor
    // and has no title bar (a maximized normal window has one).
    static bool ForegroundCoversItsMonitor()
    {
        IntPtr h = GetForegroundWindow();
        if (h == IntPtr.Zero) return false;
        uint pid;
        GetWindowThreadProcessId(h, out pid);
        if (pid == ownPid) return false;
        var cls = new StringBuilder(64);
        GetClassName(h, cls, cls.Capacity);
        switch (cls.ToString())
        {
            case "Progman": case "WorkerW": case "Shell_TrayWnd": case "Shell_SecondaryTrayWnd": return false;   // desktop, taskbar
        }
        if ((GetWindowLong(h, GWL_STYLE) & WS_CAPTION) == WS_CAPTION) return false;
        DesktopMonitors.RECT r;
        if (!GetWindowRect(h, out r)) return false;
        var m = DesktopMonitors.ForWindow(h);
        if (m == null) return false;
        return r.Left <= m.Bounds.Left && r.Top <= m.Bounds.Top && r.Right >= m.Bounds.Right && r.Bottom >= m.Bounds.Bottom;
    }
}
