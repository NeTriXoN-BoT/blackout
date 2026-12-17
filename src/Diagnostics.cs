using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

// Blackout.exe --diag [file]: writes what Blackout can see on this PC.
public static class Diagnostics
{
    public static void Run(string outPath)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Blackout diagnostics " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        sb.AppendLine("Windows " + Environment.OSVersion.Version);
        var vendors = new List<IVendor> { new NvidiaVendor(), new AmdVendor(), new IntelVendor() };
        var started = new List<IVendor>();
        foreach (var v in vendors)
        {
            bool ok = v.Start();
            sb.AppendLine(v.Name + " driver: " + (ok ? "found" : "not found"));
            if (ok) started.Add(v);
        }
        foreach (var v in started)
        {
            sb.AppendLine("--- " + v.Name);
            sb.Append(v.Describe());
        }
        sb.AppendLine("--- fullscreen app in front: " + Fullscreen.Current());
        sb.AppendLine("--- monitors in the desktop");
        var active = DisplayCfg.Query(DisplayCfg.QDC_ONLY_ACTIVE_PATHS);
        if (active != null)
            foreach (var p in active.Paths)
            {
                string gdi = DisplayCfg.GdiName(p), name = DisplayCfg.MonitorName(p);
                sb.AppendFormat("{0} '{1}' target={2} cable={3}\n", gdi, name, DisplayCfg.TargetKey(p), DisplayCfg.U(p, 36));
                sb.AppendFormat("  windows power reading: {0}\n", Dxva.GetVcp(gdi, Ddc.PowerMode));
                bool claimed = false;
                foreach (var v in started)
                {
                    object h = v.HandleFor(p, gdi, name);
                    if (h == null) continue;
                    claimed = true;
                    sb.AppendFormat("  {0} path: handle {1}, power reading: {2}\n", v.Name, v.Save(h), v.GetVcp(h, Ddc.PowerMode, 2));
                    break;
                }
                if (!claimed) sb.AppendLine("  no graphics driver path (would show as 'not watched')");
            }
        sb.AppendLine("--- all connected monitors");
        var all = DisplayCfg.Query(DisplayCfg.QDC_ALL_PATHS);
        var seen = new HashSet<string>();
        if (all != null)
            foreach (var p in all.Paths)
            {
                string k = DisplayCfg.TargetKey(p);
                if (!DisplayCfg.TargetAvailable(p) || !seen.Add(k)) continue;
                string name, devicePath;
                DisplayCfg.TargetInfo(p, out name, out devicePath);
                sb.AppendFormat("'{0}' target={1} {2}\n", name, k, devicePath);
            }
        sb.AppendLine("--- desktop icons");
        string icons = null;
        // Background thread: if Explorer hangs, --diag still finishes and exits.
        var t = new System.Threading.Thread(() => icons = IconKeeper.Describe()) { IsBackground = true };
        t.SetApartmentState(System.Threading.ApartmentState.STA);
        t.Start(); t.Join(15000);
        sb.Append(icons ?? "  (timed out)\n");
        File.WriteAllText(outPath, sb.ToString());
    }
}
