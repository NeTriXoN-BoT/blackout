using System;
using System.Runtime.InteropServices;

// DDC/CI helpers shared by all graphics-driver paths.
public static class Ddc
{
    public const byte PowerMode = 0xD6;   // VCP code: 1 on, 2 standby, 3 suspend, 4 off, 5 power off

    public static bool IsOff(int v) { return v >= 2 && v <= 5; }

    // "Get VCP feature" request without the destination byte: 51 82 01 <code> <checksum>.
    // The checksum covers the 0x6E destination address too.
    public static byte[] Request(byte code)
    {
        byte chk = (byte)(0x6E ^ 0x51 ^ 0x82 ^ 0x01 ^ code);
        return new byte[] { 0x51, 0x82, 0x01, code, chk };
    }

    // Finds a valid "Get VCP feature reply" (88 02 <result> <code> <type> <maxH> <maxL> <curH> <curL> <chk>)
    // anywhere in the buffer. Returns the current value, or -1.
    public static int ParseReply(byte[] buf, int len, byte code)
    {
        if (buf == null) return -1;
        len = Math.Min(len, buf.Length);
        for (int k = 0; k + 9 < len; k++)
        {
            if (buf[k] != 0x88 || buf[k + 1] != 0x02 || buf[k + 3] != code) continue;
            byte x = 0x50 ^ 0x6E;
            for (int i = k; i <= k + 8; i++) x ^= buf[i];
            if (x != buf[k + 9]) continue;
            if (buf[k + 2] != 0x00) return -1;   // monitor says "unsupported VCP code"
            return (buf[k + 7] << 8) | buf[k + 8];
        }
        return -1;
    }
}

// Windows' own DDC/CI path (works on every graphics card, but only for monitors that are part of the desktop).
public static class Dxva
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PHYSICAL_MONITOR { public IntPtr h; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string desc; }
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int l, t, r, b; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MONITORINFOEX { public int cbSize; public RECT rcMonitor; public RECT rcWork; public uint dwFlags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice; }
    delegate bool MonEnumProc(IntPtr h, IntPtr hdc, ref RECT r, IntPtr d);

    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonEnumProc cb, IntPtr d);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr h, ref MONITORINFOEX mi);
    [DllImport("dxva2.dll")] static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr h, out uint n);
    [DllImport("dxva2.dll")] static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr h, uint n, [Out] PHYSICAL_MONITOR[] a);
    [DllImport("dxva2.dll")] static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr h, byte code, out uint type, out uint cur, out uint max);
    [DllImport("dxva2.dll")] static extern bool DestroyPhysicalMonitors(uint n, PHYSICAL_MONITOR[] a);

    static IntPtr Find(string gdi)
    {
        IntPtr found = IntPtr.Zero;
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hm, IntPtr dc, ref RECT r, IntPtr d) =>
        {
            var mi = new MONITORINFOEX();
            mi.cbSize = Marshal.SizeOf(typeof(MONITORINFOEX));
            if (GetMonitorInfo(hm, ref mi) && string.Equals(mi.szDevice, gdi, StringComparison.OrdinalIgnoreCase)) { found = hm; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    // Current value of a VCP code for the monitor shown as \\.\DISPLAYn, or -1.
    // Skips duplicated (cloned) screens, where it can't tell the monitors apart.
    public static int GetVcp(string gdi, byte code, int attempts = 2)
    {
        if (string.IsNullOrEmpty(gdi)) return -1;
        IntPtr hm = Find(gdi);
        if (hm == IntPtr.Zero) return -1;
        uint n;
        if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hm, out n) || n != 1) return -1;
        var pm = new PHYSICAL_MONITOR[1];
        if (!GetPhysicalMonitorsFromHMONITOR(hm, 1, pm)) return -1;
        try
        {
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                uint type, cur, max;
                if (GetVCPFeatureAndVCPFeatureReply(pm[0].h, code, out type, out cur, out max)) return (int)cur;
            }
            return -1;
        }
        finally { DestroyPhysicalMonitors(1, pm); }
    }
}
