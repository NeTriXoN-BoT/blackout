using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Blackout")]
[assembly: AssemblyProduct("Blackout")]
[assembly: AssemblyDescription("Disconnects monitors that are switched off, reconnects them when switched on")]
[assembly: AssemblyVersion("2.9.1.0")]
[assembly: AssemblyFileVersion("2.9.1.0")]
// Native DLLs (user32, the graphics drivers' nvapi64 ...) only from System32, never from the folder
// Blackout.exe happens to be in (e.g. Downloads, where a planted DLL could wait).
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

static class Program
{
    public const string QuitEventName = "Local\\Blackout.Quit";

    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr ctx);

    // Real pixels on every monitor (needed to place desktop icons exactly).
    static void DpiAware()
    {
        try { if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return; } catch (EntryPointNotFoundException) { }
        SetProcessDPIAware();
    }

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0].Equals("--quit", StringComparison.OrdinalIgnoreCase))
        {
            EventWaitHandle ev;
            if (!EventWaitHandle.TryOpenExisting(QuitEventName, out ev)) return 1;
            ev.Set();
            return 0;
        }

        // --autostart on|off|remove|status  (status: exit code 1 = on, 0 = off; on/off/remove: 0 = done, 2 = failed;
        // 3 = unknown option). remove deletes the logon task; the uninstaller uses it.
        if (args.Length > 0 && args[0].Equals("--autostart", StringComparison.OrdinalIgnoreCase))
        {
            string mode = args.Length > 1 ? args[1].ToLowerInvariant() : "";
            if (mode == "status") return Autostart.IsOn() ? 1 : 0;
            if (mode == "remove") return Autostart.Remove() == null ? 0 : 2;
            if (mode != "on" && mode != "off") return 3;
            return Autostart.Set(mode == "on") == null ? 0 : 2;
        }

        if (args.Length > 0 && args[0].Equals("--diag", StringComparison.OrdinalIgnoreCase))
        {
            string file = args.Length > 1 ? args[1] : System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "diagnostics.txt");
            Diagnostics.Run(file);
            if (args.Length == 1) Process.Start("notepad.exe", "\"" + file + "\"");
            return 0;
        }

        bool created;
        using (var single = new Mutex(true, "Local\\Blackout.Single", out created))
        {
            if (!created) return 2;
            DpiAware();
            // Errors in the tray (menu, icon) are logged by TrayApp instead of showing .NET's error dialog.
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new TrayApp());
        }
        return 0;
    }
}

class TrayApp : ApplicationContext
{
    readonly NotifyIcon icon;
    readonly ContextMenuStrip menu;
    readonly ToolStripMenuItem pauseItem;
    readonly ToolStripSeparator statusEnd;
    readonly List<ToolStripItem> statusItems = new List<ToolStripItem>();
    readonly Watcher watcher;
    readonly IconKeeper icons;
    readonly EventWaitHandle quit;
    readonly PowerWindow power;
    readonly SynchronizationContext ui;
    readonly string settingsPath;
    List<string> pendingLines;

    public TrayApp()
    {
        power = new PowerWindow();
        ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        quit = new EventWaitHandle(false, EventResetMode.ManualReset, Program.QuitEventName);
        watcher = new Watcher(quit);
        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
        {
            watcher.Log("crash: " + e.ExceptionObject);
            watcher.Emergency();
        };
        // A failing menu click or tray update is not worth a crash: log it and carry on.
        Application.ThreadException += (s, e) => watcher.Log("error in the tray: " + e.Exception);
        icons = new IconKeeper(watcher.Dir, quit, watcher.Log);
        settingsPath = System.IO.Path.Combine(watcher.Dir, "settings.txt");
        icons.Enabled = ReadSetting("icons", "on") == "on";
        icons.DryRun = ReadSetting("icons-dry-run", "off") == "on";
        power.Watcher = watcher;
        power.Icons = icons;
        power.Register();

        menu = new ContextMenuStrip();
        var title = new ToolStripMenuItem("Blackout") { Enabled = false };
        title.Font = new Font(menu.Font, FontStyle.Bold);
        menu.Items.Add(title);
        menu.Items.Add(new ToolStripSeparator());
        statusEnd = new ToolStripSeparator();
        menu.Items.Add(statusEnd);
        var iconsItem = new ToolStripMenuItem("Keep desktop icons on the main screen") { Checked = icons.Enabled };
        iconsItem.Click += delegate
        {
            iconsItem.Checked = !iconsItem.Checked;
            icons.Enabled = iconsItem.Checked;
            WriteSetting("icons", iconsItem.Checked ? "on" : "off");
        };
        menu.Items.Add(iconsItem);
        var startItem = new ToolStripMenuItem("Start with Windows");
        startItem.Click += delegate
        {
            string err = Autostart.Set(!startItem.Checked);
            if (err != null) { watcher.Log("start with Windows: " + err); MessageBox.Show("Could not change \"Start with Windows\":\n" + err, "Blackout"); }
            else watcher.Log("start with Windows: " + (!startItem.Checked ? "on" : "off"));
            startItem.Checked = Autostart.IsOn();
        };
        menu.Opening += delegate { startItem.Checked = Autostart.IsOn(); };
        menu.Items.Add(startItem);
        pauseItem = new ToolStripMenuItem("Pause");
        pauseItem.Click += delegate { pauseItem.Checked = !pauseItem.Checked; watcher.Paused = pauseItem.Checked; };
        menu.Items.Add(pauseItem);
        menu.Items.Add("Open log", null, delegate { try { Process.Start("notepad.exe", "\"" + watcher.LogPath + "\""); } catch { } });
        menu.Items.Add("Exit", null, delegate { quit.Set(); });
        menu.Closed += delegate { if (pendingLines != null) { var l = pendingLines; pendingLines = null; SetLines(l); } };

        icon = new NotifyIcon { Icon = LoadIcon(), Text = "Blackout", ContextMenuStrip = menu, Visible = true };
        SetLines(new List<string> { "starting…" });

        watcher.StatusChanged += (tip, lines) => ui.Post(delegate { icon.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip; SetLines(lines); }, null);
        watcher.Stopped += () => ui.Post(delegate { Shutdown(); }, null);
        SystemEvents.SessionEnding += delegate { watcher.SessionEnding(); };

        var worker = new Thread(watcher.Run) { IsBackground = true, Name = "Blackout watcher" };
        worker.Start();
        icons.Start();
    }

    // settings.txt: one "key=value" per line (spaces around either are ignored).
    static string SettingKey(string line)
    {
        int eq = line.IndexOf('=');
        return eq > 0 ? line.Substring(0, eq).Trim() : null;
    }

    string ReadSetting(string key, string fallback)
    {
        try
        {
            if (System.IO.File.Exists(settingsPath))
                foreach (var line in System.IO.File.ReadAllLines(settingsPath))
                    if (SettingKey(line) == key) return line.Substring(line.IndexOf('=') + 1).Trim();
        }
        catch { }
        return fallback;
    }

    void WriteSetting(string key, string value)
    {
        try
        {
            var lines = new List<string>();
            if (System.IO.File.Exists(settingsPath))
                foreach (var line in System.IO.File.ReadAllLines(settingsPath))
                    if (SettingKey(line) != key) lines.Add(line);
            lines.Add(key + "=" + value);
            System.IO.File.WriteAllLines(settingsPath, lines.ToArray());
        }
        catch { }
    }

    static Icon LoadIcon()
    {
        try
        {
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Blackout.ico"))
                if (s != null) return new Icon(s, SystemInformation.SmallIconSize);
        }
        catch { }
        return SystemIcons.Application;
    }

    void SetLines(List<string> lines)
    {
        if (menu.Visible) { pendingLines = lines; return; }
        foreach (var it in statusItems) { menu.Items.Remove(it); it.Dispose(); }
        statusItems.Clear();
        int at = menu.Items.IndexOf(statusEnd);
        foreach (var l in lines)
        {
            var it = new ToolStripMenuItem(l) { Enabled = false };
            menu.Items.Insert(at++, it);
            statusItems.Add(it);
        }
    }

    void Shutdown()
    {
        icon.Visible = false;
        icon.Dispose();
        power.DestroyHandle();
        ExitThread();
    }
}

// Hidden window that hears when Windows turns the screens off/on and when the PC sleeps/wakes.
class PowerWindow : NativeWindow
{
    static Guid ConsoleDisplayState = new Guid("6FE69556-704A-47A0-8F24-C28D936FDA47");
    [DllImport("user32.dll")] static extern IntPtr RegisterPowerSettingNotification(IntPtr h, ref Guid g, int flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int RegisterWindowMessage(string name);

    public Watcher Watcher;
    public IconKeeper Icons;
    readonly int taskbarCreated = RegisterWindowMessage("TaskbarCreated");

    public PowerWindow() { CreateHandle(new CreateParams { Caption = "Blackout.Power" }); }

    public void Register() { RegisterPowerSettingNotification(Handle, ref ConsoleDisplayState, 0); }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x7E)   // WM_DISPLAYCHANGE
        {
            if (Watcher != null) Watcher.DisplayChanged();
            if (Icons != null) Icons.DisplayChanged(false);
        }
        if (m.Msg == taskbarCreated && Icons != null) Icons.DisplayChanged(true);   // Explorer restarted
        if (m.Msg == 0x218 && Watcher != null)   // WM_POWERBROADCAST
        {
            int ev = m.WParam.ToInt32();
            if (ev == 0x8013)                     // PBT_POWERSETTINGCHANGE
            {
                var g = (Guid)Marshal.PtrToStructure(m.LParam, typeof(Guid));
                if (g == ConsoleDisplayState) Watcher.SetDisplayState(Marshal.ReadInt32(m.LParam, 20));
            }
            else if (ev == 0x4) Watcher.Suspending();               // PBT_APMSUSPEND
            else if (ev == 0x12 || ev == 0x7) Watcher.Resumed();    // PBT_APMRESUMEAUTOMATIC / RESUMESUSPEND
        }
        base.WndProc(ref m);
    }
}

