using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

// Keeps every desktop icon on the main monitor and puts icons back where they were after a monitor change.
// Talks to Explorer's desktop view through the shell's own COM interfaces (IShellWindows -> IFolderView).
public class IconKeeper
{
    // ------------------------------------------------------------------ COM

    [ComImport, Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39")] class ShellWindowsCoClass { }

    [ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface IShellWindows
    {
        int Count { get; }
        [return: MarshalAs(UnmanagedType.IDispatch)] object Item([In, MarshalAs(UnmanagedType.Struct)] object index);
        [return: MarshalAs(UnmanagedType.IUnknown)] object _NewEnum();
        void Register_(); void RegisterPending_(); void Revoke_(); void OnNavigate_(); void OnActivated_();
        [return: MarshalAs(UnmanagedType.IDispatch)]
        object FindWindowSW([In, MarshalAs(UnmanagedType.Struct)] ref object loc, [In, MarshalAs(UnmanagedType.Struct)] ref object locRoot,
                            int swClass, out int hwnd, int options);
    }

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IServiceProvider { void QueryService([In] ref Guid service, [In] ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object obj); }

    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellBrowser
    {
        void GetWindow_(); void ContextSensitiveHelp_(); void InsertMenusSB_(); void SetMenuSB_(); void RemoveMenusSB_();
        void SetStatusTextSB_(); void EnableModelessSB_(); void TranslateAcceleratorSB_(); void BrowseObject_();
        void GetViewStateStream_(); void GetControlWindow_(); void SendControlMsg_();
        [return: MarshalAs(UnmanagedType.IUnknown)] object QueryActiveShellView();
    }

    [ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellView { void GetWindow(out IntPtr hwnd); }

    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; public POINT(int x, int y) { X = x; Y = y; } }

    [ComImport, Guid("CDE725B0-CCC9-4519-917E-325D72FAB4CE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFolderView
    {
        void GetCurrentViewMode(out uint mode);
        void SetCurrentViewMode(uint mode);
        void GetFolder([In] ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
        void Item(int index, out IntPtr pidl);
        void ItemCount(uint flags, out int count);
        void Items_();
        void GetSelectionMarkedItem(out int item);
        void GetFocusedItem(out int item);
        void GetItemPosition(IntPtr pidl, out POINT pt);
        void GetSpacing(out POINT pt);
        void GetDefaultSpacing(out POINT pt);
        [PreserveSig] int GetAutoArrange();
        void SelectItem(int item, uint flags);
        // Arrays must be plain C arrays; COM interop would otherwise pass SAFEARRAYs and Explorer's proxy crashes.
        void SelectAndPositionItems(uint cidl, [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IntPtr[] apidl,
                                    [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] POINT[] apt, uint flags);
    }

    [ComImport, Guid("000214E6-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellFolder
    {
        void ParseDisplayName_(); void EnumObjects_(); void BindToObject_(); void BindToStorage_(); void CompareIDs_();
        void CreateViewObject_(); void GetAttributesOf_(); void GetUIObjectOf_();
        void GetDisplayNameOf(IntPtr pidl, uint flags, out STRRET name);
    }

    [StructLayout(LayoutKind.Explicit, Size = 272)] struct STRRET { [FieldOffset(0)] public uint uType; [FieldOffset(8)] public IntPtr pOleStr; }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] static extern int StrRetToBSTR(ref STRRET pstr, IntPtr pidl, [MarshalAs(UnmanagedType.BStr)] out string bstr);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr h, ref POINT pt);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);

    static readonly Guid SID_STopLevelBrowser = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837");
    const uint SVGIO_ALLVIEW = 2, SHGDN_FORPARSING = 0x8000;
    const uint SVSI_POSITIONITEM = 0x80, SVSI_NOSTATECHANGE = 0x80000000;

    // ------------------------------------------------------------------ state

    static readonly TimeSpan SettleDelay = TimeSpan.FromSeconds(2.5);    // let Explorer apply its own layout first
    static readonly TimeSpan SettleWindow = TimeSpan.FromSeconds(20);    // after a monitor change: restore remembered places

    readonly Action<string> log;
    readonly EventWaitHandle quit;
    readonly AutoResetEvent wake = new AutoResetEvent(false);
    readonly string path;
    readonly object gate = new object();
    DateTime lastChange = DateTime.MinValue;
    int changeId, failures;
    // "main monitor|WxH" -> icon name -> position relative to that monitor's top-left. One layout per
    // resolution, so a game's lower resolution can never overwrite the normal one.
    // (Files from before 2.9 have plain "main monitor" keys; those are still read as a fallback.)
    readonly Dictionary<string, Dictionary<string, POINT>> places = new Dictionary<string, Dictionary<string, POINT>>();
    bool placesDirty;
    // Icons already put back since the last monitor change (only once: Explorer may snap an icon to its
    // grid a few pixels off, and moving it again would fight Explorer until the settling time ends).
    readonly HashSet<string> placedThisChange = new HashSet<string>();
    int placedChange = -1;
    string lastSignature;   // screen and icon positions at the last full look
    bool wasFullscreen;

    IFolderView view;
    IntPtr listView;

    public volatile bool Enabled = true;
    public bool DryRun;

    public IconKeeper(string dir, EventWaitHandle quit, Action<string> log)
    {
        this.quit = quit;
        this.log = log;
        path = Path.Combine(dir, "icons.txt");
    }

    public void Start()
    {
        var t = new Thread(Loop) { IsBackground = true, Name = "Blackout icons" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
    }

    // Monitor layout changed (or Explorer restarted): restore places once Explorer has settled.
    public void DisplayChanged(bool explorerRestarted)
    {
        lock (gate) { lastChange = DateTime.Now; changeId++; if (explorerRestarted) listView = IntPtr.Zero; }
        wake.Set();
    }

    void Loop()
    {
        try { Load(); } catch (Exception ex) { log("icon places not loaded: " + ex.Message); }
        while (!quit.WaitOne(0))
        {
            // Nothing while a fullscreen app (a game) is in front: its resolution would count as the main
            // screen's size, and the passes would only cost the game time. Afterwards icons go back like
            // after a monitor change.
            bool fs = Fullscreen.Current() != Fullscreen.Kind.None;
            if (fs != wasFullscreen) { wasFullscreen = fs; if (!fs) DisplayChanged(false); }
            TimeSpan since; lock (gate) since = DateTime.Now - lastChange;
            int wait;
            if (fs) wait = 2000;
            else if (since < SettleDelay) wait = (int)(SettleDelay - since).TotalMilliseconds + 50;
            else
            {
                bool settling = since < SettleWindow;
                if (Enabled && !broken) SafePass(settling);
                wait = settling ? 1500 : 5000;
            }
            WaitHandle.WaitAny(new WaitHandle[] { quit, wake }, wait);
        }
    }

    bool broken;

    // A crash inside Explorer's COM proxy must never take Blackout (and the disconnected monitors) down.
    [System.Runtime.ExceptionServices.HandleProcessCorruptedStateExceptions, System.Security.SecurityCritical]
    void SafePass(bool settling)
    {
        try { Pass(settling); failures = 0; }
        catch (AccessViolationException ex)
        {
            broken = true;
            log("desktop icons: switched off until Blackout restarts after a crash in Explorer's interface (" + ex.Message + ")");
            view = null; listView = IntPtr.Zero;
        }
        catch (Exception ex)
        {
            // Explorer restarting gives COM errors for a moment; only report lasting trouble.
            if (++failures == 5) log("desktop icons: can't reach Explorer's desktop (" + ex.GetType().Name + ": " + ex.Message + ")");
            Release();
        }
    }

    void Release()
    {
        if (view != null) { try { Marshal.ReleaseComObject(view); } catch { } }
        view = null; listView = IntPtr.Zero;
    }

    bool Connect()
    {
        if (view != null && listView != IntPtr.Zero && IsWindow(listView)) return true;
        Release();
        var windows = (IShellWindows)new ShellWindowsCoClass();
        try
        {
            object loc = 0;      // CSIDL_DESKTOP
            object root = null;  // empty
            int hwnd;
            object disp = windows.FindWindowSW(ref loc, ref root, 8 /*SWC_DESKTOP*/, out hwnd, 1 /*SWFO_NEEDDISPATCH*/);
            if (disp == null) return false;
            Guid sid = SID_STopLevelBrowser, iid = typeof(IShellBrowser).GUID;
            object b;
            ((IServiceProvider)disp).QueryService(ref sid, ref iid, out b);
            object sv = ((IShellBrowser)b).QueryActiveShellView();
            view = (IFolderView)sv;
            IntPtr defView;
            ((IShellView)sv).GetWindow(out defView);
            listView = FindWindowEx(defView, IntPtr.Zero, "SysListView32", null);
            return listView != IntPtr.Zero;
        }
        finally { Marshal.ReleaseComObject(windows); }
    }

    class Icon { public string Name; public IntPtr Pidl; public POINT Screen; public POINT Target; public bool Move, NeedsSlot; }

    // For --diag: where Explorer has every desktop icon right now (must run on an STA thread).
    public static string Describe()
    {
        var sb = new StringBuilder();
        var k = new IconKeeper(Path.GetTempPath(), new EventWaitHandle(false, EventResetMode.ManualReset), s => { });
        try
        {
            if (!k.Connect()) return "  desktop view not found\n";
            DesktopMonitors.Monitor main; string id;
            if (!k.MainMonitor(out main, out id)) return "  main monitor not found\n";
            var mon = main.Bounds; var work = main.Work;
            POINT origin = new POINT(0, 0); ClientToScreen(k.listView, ref origin);
            POINT sp; k.view.GetSpacing(out sp);
            sb.AppendFormat("  main monitor {0},{1}-{2},{3} work {4},{5}-{6},{7} id {8}\n  list origin {9},{10} spacing {11}x{12} auto-arrange {13}\n",
                mon.Left, mon.Top, mon.Right, mon.Bottom, work.Left, work.Top, work.Right, work.Bottom, id, origin.X, origin.Y, sp.X, sp.Y, k.view.GetAutoArrange() == 0);
            object f; Guid fid = typeof(IShellFolder).GUID;
            k.view.GetFolder(ref fid, out f);
            var folder = (IShellFolder)f;
            int n; k.view.ItemCount(SVGIO_ALLVIEW, out n);
            for (int i = 0; i < n; i++)
            {
                IntPtr pidl; k.view.Item(i, out pidl);
                POINT pt; k.view.GetItemPosition(pidl, out pt);
                STRRET sr; folder.GetDisplayNameOf(pidl, SHGDN_FORPARSING, out sr);
                string name; StrRetToBSTR(ref sr, pidl, out name);
                int x = pt.X + origin.X, y = pt.Y + origin.Y;
                bool onMain = x >= mon.Left && x < mon.Right && y >= mon.Top && y < mon.Bottom;
                // Only the icon's own name: the full path would put the Windows user name into a file people send.
                sb.AppendFormat("  {0,6},{1,6} {2} {3}\n", x, y, onMain ? "main " : "OTHER", ShortName(name));
                Marshal.FreeCoTaskMem(pidl);
            }
            Marshal.ReleaseComObject(folder);
        }
        catch (Exception ex) { sb.Append("  error: " + ex.GetType().Name + ": " + ex.Message + "\n"); }
        finally { k.Release(); }
        return sb.ToString();
    }

    // One look at the desktop. settling = right after a monitor change: put every icon back to its remembered place.
    void Pass(bool settling)
    {
        if (!Connect()) return;
        // Auto-arrange arranges each monitor separately and Windows keeps one icon layout per monitor
        // combination, so icons still land on other screens. With it on, stray icons are dropped at the
        // end of the main screen's arrangement and Explorer tidies them in; exact places don't apply.
        bool auto = view.GetAutoArrange() == 0;

        DesktopMonitors.Monitor main; string mainId;
        if (!MainMonitor(out main, out mainId)) return;
        var mon = main.Bounds; var work = main.Work;

        POINT origin = new POINT(0, 0);
        ClientToScreen(listView, ref origin);
        POINT spacing; view.GetSpacing(out spacing);
        if (spacing.X <= 0 || spacing.Y <= 0) return;

        int change; lock (gate) change = changeId;
        if (change != placedChange) { placedChange = change; placedThisChange.Clear(); }

        var icons = new List<Icon>();
        IShellFolder folder = null;
        try
        {
            // Positions first. When they and the screen are the same as at the last full look, there is
            // nothing to do, and asking Explorer for every icon's name can be skipped.
            int n; view.ItemCount(SVGIO_ALLVIEW, out n);
            var sig = new StringBuilder();
            sig.Append(mainId).Append('|').Append(mon.Left).Append(',').Append(mon.Top).Append(',').Append(mon.Right).Append(',').Append(mon.Bottom)
               .Append('|').Append(work.Left).Append(',').Append(work.Top).Append(',').Append(work.Right).Append(',').Append(work.Bottom)
               .Append('|').Append(origin.X).Append(',').Append(origin.Y).Append('|').Append(spacing.X).Append('x').Append(spacing.Y).Append('|').Append(auto);
            for (int i = 0; i < n; i++)
            {
                IntPtr pidl; view.Item(i, out pidl);
                var ic = new Icon { Pidl = pidl };
                icons.Add(ic);
                POINT pt; view.GetItemPosition(pidl, out pt);
                ic.Screen = new POINT(pt.X + origin.X, pt.Y + origin.Y);
                sig.Append(';').Append(ic.Screen.X).Append(',').Append(ic.Screen.Y);
            }
            string signature = sig.ToString();
            if (!settling && signature == lastSignature) return;
            lastSignature = null;

            object f; Guid fid = typeof(IShellFolder).GUID;
            view.GetFolder(ref fid, out f);
            folder = (IShellFolder)f;
            for (int i = 0; i < icons.Count; i++)
            {
                STRRET sr; folder.GetDisplayNameOf(icons[i].Pidl, SHGDN_FORPARSING, out sr);
                string name; StrRetToBSTR(ref sr, icons[i].Pidl, out name);
                icons[i].Name = name ?? ("#" + i);
            }

            string placesKey = mainId + "|" + (mon.Right - mon.Left) + "x" + (mon.Bottom - mon.Top);
            Dictionary<string, POINT> known;
            if (!places.TryGetValue(placesKey, out known)) places.TryGetValue(mainId, out known);
            Func<POINT, bool> onMain = p => p.X >= mon.Left && p.X < mon.Right && p.Y >= mon.Top && p.Y < mon.Bottom;
            Func<POINT, bool> inWork = p => p.X >= work.Left && p.X + spacing.X / 2 <= work.Right && p.Y >= work.Top && p.Y + spacing.Y / 2 <= work.Bottom;

            foreach (var ic in icons)
            {
                if (auto)
                {
                    if (onMain(ic.Screen)) ic.Target = ic.Screen;
                    else { ic.NeedsSlot = true; ic.Move = true; }
                    continue;
                }
                POINT rel = new POINT(); bool hasPlace = known != null && known.TryGetValue(ic.Name, out rel);
                POINT place = hasPlace ? new POINT(mon.Left + rel.X, mon.Top + rel.Y) : new POINT();
                hasPlace = hasPlace && inWork(place);
                bool onMainNow = onMain(ic.Screen);
                // After a monitor change every icon goes back to its place once; stray icons always do.
                if (settling && hasPlace && (!onMainNow || placedThisChange.Add(ic.Name)))
                {
                    ic.Target = place; ic.Move = place.X != ic.Screen.X || place.Y != ic.Screen.Y;
                }
                else if (!onMainNow)
                {
                    if (hasPlace) { ic.Target = place; ic.Move = true; }
                    else { ic.NeedsSlot = true; ic.Move = true; }
                }
                else ic.Target = ic.Screen;
            }

            // Free grid cells on the main screen for icons that have no remembered place there.
            Func<POINT, string> cell = p => ((p.X - work.Left) / spacing.X) + "," + ((p.Y - work.Top) / spacing.Y);
            var taken = new HashSet<string>(icons.Where(i => !i.NeedsSlot).Select(i => cell(i.Target)));
            foreach (var ic in icons.Where(i => i.Move && !i.NeedsSlot).ToList())
                if (icons.Any(o => o != ic && !o.NeedsSlot && o.Target.X == ic.Target.X && o.Target.Y == ic.Target.Y && !o.Move))
                    ic.NeedsSlot = true;   // its old place is taken now
            int ox = 0, oy = 0;
            var sample = icons.Where(i => !i.NeedsSlot && onMain(i.Target)).Select(i => i.Target).ToList();
            if (sample.Count > 0)
            {
                ox = sample.GroupBy(p => (p.X - work.Left) % spacing.X).OrderByDescending(g => g.Count()).First().Key;
                oy = sample.GroupBy(p => (p.Y - work.Top) % spacing.Y).OrderByDescending(g => g.Count()).First().Key;
            }
            int cols = Math.Max(1, (work.Right - work.Left) / spacing.X), rows = Math.Max(1, (work.Bottom - work.Top) / spacing.Y);
            foreach (var ic in icons.Where(i => i.NeedsSlot))
            {
                bool placed = false;
                for (int c = 0; c < cols && !placed; c++)
                    for (int r = 0; r < rows && !placed; r++)
                    {
                        string k = c + "," + r;
                        if (taken.Contains(k)) continue;
                        taken.Add(k);
                        ic.Target = new POINT(work.Left + c * spacing.X + ox, work.Top + r * spacing.Y + oy);
                        placed = true;
                    }
                if (!placed) { ic.Move = false; ic.Target = ic.Screen; }   // main screen is full
            }

            var moves = icons.Where(i => i.Move).ToList();
            if (moves.Count > 0)
            {
                if (DryRun)
                    foreach (var m in moves) log(string.Format("desktop icons (dry run): {0} {1},{2} -> {3},{4}", ShortName(m.Name), m.Screen.X, m.Screen.Y, m.Target.X, m.Target.Y));
                else
                {
                    var pidls = moves.Select(m => m.Pidl).ToArray();
                    var pts = moves.Select(m => new POINT(m.Target.X - origin.X, m.Target.Y - origin.Y)).ToArray();
                    view.SelectAndPositionItems((uint)pidls.Length, pidls, pts, SVSI_POSITIONITEM | SVSI_NOSTATECHANGE);
                    log(string.Format("desktop icons: moved {0} back onto the main screen ({1})", moves.Count,
                        string.Join(", ", moves.Take(6).Select(m => Path.GetFileNameWithoutExtension(m.Name)).ToArray()) + (moves.Count > 6 ? ", ..." : "")));
                }
            }

            // Remember the places on the main screen (not while Explorer may still be shuffling things).
            if (!settling && !DryRun && !auto)
            {
                var now = new Dictionary<string, POINT>();
                foreach (var ic in icons)
                    if (onMain(ic.Target)) now[ic.Name] = new POINT(ic.Target.X - mon.Left, ic.Target.Y - mon.Top);
                if (known == null || known.Count != now.Count || now.Any(kv => { POINT o; return !known.TryGetValue(kv.Key, out o) || o.X != kv.Value.X || o.Y != kv.Value.Y; }))
                {
                    places[placesKey] = now;
                    placesDirty = true;
                }
                if (placesDirty) Save();
            }
            if (!settling && moves.Count == 0) lastSignature = signature;
        }
        finally
        {
            foreach (var ic in icons) if (ic.Pidl != IntPtr.Zero) Marshal.FreeCoTaskMem(ic.Pidl);
            if (folder != null) Marshal.ReleaseComObject(folder);
        }
    }

    // "C:\Users\...\Desktop\Game.lnk" -> "Game.lnk"
    static string ShortName(string parsingName)
    {
        if (string.IsNullOrEmpty(parsingName)) return parsingName;
        int i = parsingName.LastIndexOf('\\');
        return i >= 0 && i < parsingName.Length - 1 ? parsingName.Substring(i + 1) : parsingName;
    }

    // ------------------------------------------------------------------ main monitor

    // The main monitor, and an id that stays the same for it (its device path, or else its GDI name).
    bool MainMonitor(out DesktopMonitors.Monitor main, out string id)
    {
        main = DesktopMonitors.Primary();
        id = null;
        if (main == null) return false;
        id = main.Device;
        var active = DisplayCfg.Query(DisplayCfg.QDC_ONLY_ACTIVE_PATHS);
        if (active != null)
            foreach (var p in active.Paths)
                if (string.Equals(DisplayCfg.GdiName(p), main.Device, StringComparison.OrdinalIgnoreCase))
                {
                    string dp = DisplayCfg.MonitorDevicePath(p);
                    if (!string.IsNullOrEmpty(dp)) { id = dp; break; }
                }
        return true;
    }

    // ------------------------------------------------------------------ remembered places

    void Save()
    {
        placesDirty = false;
        var sb = new StringBuilder();
        foreach (var kv in places)
        {
            sb.Append("M\t").Append(kv.Key).Append('\n');
            foreach (var ic in kv.Value) sb.Append("I\t").Append(ic.Value.X).Append('\t').Append(ic.Value.Y).Append('\t').Append(ic.Key).Append('\n');
        }
        try { File.WriteAllText(path, sb.ToString(), Encoding.UTF8); } catch { }
    }

    void Load()
    {
        if (!File.Exists(path)) return;
        Dictionary<string, POINT> cur = null;
        foreach (var line in File.ReadAllLines(path, Encoding.UTF8))
        {
            var f = line.Split(new[] { '\t' }, 4);
            if (f[0] == "M" && f.Length >= 2) { cur = new Dictionary<string, POINT>(); places[f[1]] = cur; }
            else if (f[0] == "I" && f.Length == 4 && cur != null)
            {
                int x, y;
                if (int.TryParse(f[1], out x) && int.TryParse(f[2], out y)) cur[f[3]] = new POINT(x, y);
            }
        }
    }
}
