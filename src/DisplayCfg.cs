using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

// Windows display topology (QueryDisplayConfig / SetDisplayConfig) kept as raw structs.
// DISPLAYCONFIG_PATH_INFO = 72 bytes, DISPLAYCONFIG_MODE_INFO = 64 bytes.
public class DcConfig
{
    public List<byte[]> Paths = new List<byte[]>();
    public List<byte[]> Modes = new List<byte[]>();

    public DcConfig Clone()
    {
        var c = new DcConfig();
        foreach (var p in Paths) c.Paths.Add((byte[])p.Clone());
        foreach (var m in Modes) c.Modes.Add((byte[])m.Clone());
        return c;
    }

    public string Serialize()
    {
        var sb = new StringBuilder();
        foreach (var p in Paths) sb.Append("P").Append(Convert.ToBase64String(p)).Append('\n');
        foreach (var m in Modes) sb.Append("M").Append(Convert.ToBase64String(m)).Append('\n');
        return sb.ToString();
    }

    // Throws on damaged input (wrong record size or bad Base64).
    public static DcConfig Parse(string s)
    {
        var c = new DcConfig();
        foreach (var line in s.Split('\n'))
        {
            if (line.Length < 2) continue;
            var b = Convert.FromBase64String(line.Substring(1).Trim());
            if (line[0] == 'P' && b.Length == 72) c.Paths.Add(b);
            else if (line[0] == 'M' && b.Length == 64) c.Modes.Add(b);
            else throw new FormatException("damaged layout record");
        }
        return c;
    }
}

public static class DisplayCfg
{
    public const uint QDC_ALL_PATHS = 1, QDC_ONLY_ACTIVE_PATHS = 2;
    const uint SDC_TOPOLOGY_EXTEND = 0x4, SDC_USE_SUPPLIED_DISPLAY_CONFIG = 0x20, SDC_APPLY = 0x80, SDC_ALLOW_CHANGES = 0x400;
    public const uint INVALID_IDX = 0xFFFFFFFF;

    [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint np, out uint nm);
    [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref uint np, [Out] byte[] paths, ref uint nm, [Out] byte[] modes, IntPtr topo);
    [DllImport("user32.dll")] static extern int SetDisplayConfig(uint np, byte[] paths, uint nm, byte[] modes, uint flags);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(byte[] packet);

    // ---- path field helpers
    public static uint U(byte[] b, int o) { return BitConverter.ToUInt32(b, o); }
    public static int I(byte[] b, int o) { return BitConverter.ToInt32(b, o); }
    public static void W(byte[] b, int o, uint v) { BitConverter.GetBytes(v).CopyTo(b, o); }
    public static void W(byte[] b, int o, int v) { BitConverter.GetBytes(v).CopyTo(b, o); }

    public static string TargetKey(byte[] path) { return string.Format("{0:X8}{1:X8}:{2}", I(path, 24), U(path, 20), U(path, 28)); }
    public static string SourceKey(byte[] path) { return string.Format("{0:X8}{1:X8}:{2}", I(path, 4), U(path, 0), U(path, 8)); }
    // Same key as SourceKey, for a source mode (DISPLAYCONFIG_MODE_INFO with infoType 1).
    public static string ModeKey(byte[] mode) { return string.Format("{0:X8}{1:X8}:{2}", I(mode, 12), U(mode, 8), U(mode, 4)); }
    public static bool IsSourceMode(byte[] mode) { return U(mode, 0) == 1; }
    public static uint SrcModeIdx(byte[] p) { return U(p, 12); }
    public static bool TargetAvailable(byte[] p) { return U(p, 60) != 0; }

    public static DcConfig Query(uint flags)
    {
        for (int tries = 0; tries < 5; tries++)
        {
            uint np, nm;
            if (GetDisplayConfigBufferSizes(flags, out np, out nm) != 0) return null;
            var pb = new byte[np * 72]; var mb = new byte[nm * 64];
            int r = QueryDisplayConfig(flags, ref np, pb, ref nm, mb, IntPtr.Zero);
            if (r == 122) continue; // ERROR_INSUFFICIENT_BUFFER: topology changed in between
            if (r != 0) return null;
            var c = new DcConfig();
            for (int i = 0; i < np; i++) { var p = new byte[72]; Array.Copy(pb, i * 72, p, 0, 72); c.Paths.Add(p); }
            for (int i = 0; i < nm; i++) { var m = new byte[64]; Array.Copy(mb, i * 64, m, 0, 64); c.Modes.Add(m); }
            return c;
        }
        return null;
    }

    public static string GdiName(byte[] path)
    {
        var pkt = new byte[84];
        W(pkt, 0, 1u); W(pkt, 4, 84u);
        Array.Copy(path, 0, pkt, 8, 8); W(pkt, 16, U(path, 8));
        if (DisplayConfigGetDeviceInfo(pkt) != 0) return null;
        return Encoding.Unicode.GetString(pkt, 20, 64).TrimEnd('\0');
    }

    // Monitor name and device path with one driver call (DISPLAYCONFIG_TARGET_DEVICE_NAME).
    public static bool TargetInfo(byte[] path, out string name, out string devicePath)
    {
        name = devicePath = null;
        var pkt = new byte[420];
        W(pkt, 0, 2u); W(pkt, 4, 420u);
        Array.Copy(path, 20, pkt, 8, 8); W(pkt, 16, U(path, 28));
        if (DisplayConfigGetDeviceInfo(pkt) != 0) return false;
        name = Encoding.Unicode.GetString(pkt, 36, 128).TrimEnd('\0');
        devicePath = Encoding.Unicode.GetString(pkt, 164, 256).TrimEnd('\0');
        return true;
    }

    public static string MonitorName(byte[] path) { string n, d; return TargetInfo(path, out n, out d) ? n : null; }
    public static string MonitorDevicePath(byte[] path) { string n, d; return TargetInfo(path, out n, out d) ? d : null; }

    static int ModeX(byte[] m) { return I(m, 28); }
    static int ModeY(byte[] m) { return I(m, 32); }

    // Copies a path and the modes it references from src into dst (re-indexed).
    static void CopyPath(DcConfig src, byte[] path, DcConfig dst)
    {
        var p = (byte[])path.Clone();
        foreach (int off in new int[] { 12, 32 })
        {
            uint idx = U(p, off);
            if (idx == INVALID_IDX || idx >= src.Modes.Count) continue;
            dst.Modes.Add((byte[])src.Modes[(int)idx].Clone());
            W(p, off, (uint)(dst.Modes.Count - 1));
        }
        dst.Paths.Add(p);
    }

    static void Shift(DcConfig c, int dx, int dy)
    {
        if (dx == 0 && dy == 0) return;
        foreach (var m in c.Modes)
            if (IsSourceMode(m)) { W(m, 28, ModeX(m) + dx); W(m, 32, ModeY(m) + dy); }
    }

    // Active config without the given targets. Shifts the desktop so a display stays at 0,0.
    public static DcConfig Without(DcConfig active, ICollection<string> targetKeys)
    {
        var res = new DcConfig();
        foreach (var p in active.Paths)
            if (!targetKeys.Contains(TargetKey(p))) CopyPath(active, p, res);
        if (res.Paths.Count == 0) return null;

        bool originUsed = false; byte[] first = null;
        foreach (var m in res.Modes)
            if (IsSourceMode(m)) { if (first == null) first = m; if (ModeX(m) == 0 && ModeY(m) == 0) originUsed = true; }
        if (!originUsed && first != null) Shift(res, -ModeX(first), -ModeY(first));
        return res;
    }

    // The current layout plus one target as it was in `before`. The other screens keep their current
    // settings (resolution, refresh rate, rotation, made in a game or by hand meanwhile); the desktop
    // is shifted back by what Without() moved it, so the returning screen gets its old place and the
    // old main screen is the main screen again. Null if the target's source is taken now.
    public static DcConfig Restore(DcConfig current, DcConfig before, string targetKey)
    {
        var res = current.Clone();
        var usedSources = new HashSet<string>();
        foreach (var p in current.Paths) usedSources.Add(SourceKey(p));
        var add = new List<byte[]>();
        foreach (var p in before.Paths)
            if (TargetKey(p) == targetKey)
            {
                if (usedSources.Contains(SourceKey(p))) return null;
                add.Add(p);
            }
        if (add.Count == 0) return null;

        var oldPos = new Dictionary<string, byte[]>();
        foreach (var m in before.Modes) if (IsSourceMode(m)) oldPos[ModeKey(m)] = m;
        foreach (var m in res.Modes)
        {
            byte[] o;
            if (IsSourceMode(m) && oldPos.TryGetValue(ModeKey(m), out o)) { Shift(res, ModeX(o) - ModeX(m), ModeY(o) - ModeY(m)); break; }
        }
        foreach (var p in add) CopyPath(before, p, res);
        return res;
    }

    public static int Apply(DcConfig c)
    {
        var pb = new byte[c.Paths.Count * 72]; var mb = new byte[c.Modes.Count * 64];
        for (int i = 0; i < c.Paths.Count; i++) Array.Copy(c.Paths[i], 0, pb, i * 72, 72);
        for (int i = 0; i < c.Modes.Count; i++) Array.Copy(c.Modes[i], 0, mb, i * 64, 64);
        // Never SDC_SAVE_TO_DATABASE: a restart, a crash or Win+P "Extend" must always bring everything back.
        return SetDisplayConfig((uint)c.Paths.Count, pb, (uint)c.Modes.Count, mb, SDC_APPLY | SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_ALLOW_CHANGES);
    }

    // Same as Win+P "Extend": uses the layout Windows stored for these monitors.
    public static int ExtendFromDatabase()
    {
        return SetDisplayConfig(0, null, 0, null, SDC_APPLY | SDC_TOPOLOGY_EXTEND);
    }
}
