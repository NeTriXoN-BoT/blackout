using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

internal sealed class RecoveryCursor
{
    [StructLayout(LayoutKind.Sequential)]
    struct Bounds
    {
        public int Left, Top, Right, Bottom;
        public Rectangle Rect { get { return Rectangle.FromLTRB(Left, Top, Right, Bottom); } }
    }
    [DllImport("user32.dll")] static extern bool GetClipCursor(out Bounds bounds);
    [DllImport("user32.dll")] static extern bool ClipCursor(ref Bounds bounds);
    [DllImport("user32.dll", EntryPoint="ClipCursor")] static extern bool Unclip(IntPtr none);
    Rectangle? owned;

    public void Release()
    {
        Bounds current;
        if (owned.HasValue && GetClipCursor(out current) && current.Rect == owned.Value)
            Unclip(IntPtr.Zero);
        owned = null;
    }

    public void Update(DcConfig layout, HashSet<string> blocked)
    {
        if (blocked.Count == 0) { Release(); return; }
        var allowed = new List<Rectangle>();
        var excluded = new List<Rectangle>();
        foreach (var path in layout.Paths)
        {
            uint index = DisplayCfg.SrcModeIdx(path);
            if (index >= layout.Modes.Count) { Release(); return; }
            var m = layout.Modes[(int)index];
            var bounds = new Rectangle(DisplayCfg.I(m, 28), DisplayCfg.I(m, 32), DisplayCfg.I(m, 16), DisplayCfg.I(m, 20));
            (blocked.Contains(DisplayCfg.TargetKey(path)) ? excluded : allowed).Add(bounds);
        }
        // A cloned display shares its cursor space with its active partner.
        excluded.RemoveAll(allowed.Contains);
        if (allowed.Count == 0 || excluded.Count == 0) { Release(); return; }
        Rectangle area = allowed.Aggregate(Rectangle.Union);
        Rectangle desktop = excluded.Aggregate(area, Rectangle.Union);
        Bounds current;
        if (!GetClipCursor(out current)) return;
        if (owned.HasValue && owned.Value == area && current.Rect == area && !excluded.Any(area.IntersectsWith)) return;
        Release();
        if (!GetClipCursor(out current) || current.Rect != desktop) return;
        if (!excluded.Any(area.IntersectsWith))
        {
            var bounds = new Bounds { Left = area.Left, Top = area.Top, Right = area.Right, Bottom = area.Bottom };
            if (ClipCursor(ref bounds)) owned = area;
            return;
        }
        // A single clip rectangle cannot exclude a screen between two usable screens.
        Point pos = Cursor.Position;
        if (!excluded.Any(r => r.Contains(pos))) return;
        Cursor.Position = allowed.Select(r => new Point(Math.Max(r.Left, Math.Min(r.Right-1, pos.X)),
            Math.Max(r.Top, Math.Min(r.Bottom-1, pos.Y)))).OrderBy(p => (double)(p.X-pos.X)*(p.X-pos.X)
            + (double)(p.Y-pos.Y)*(p.Y-pos.Y)).First();
    }
}

