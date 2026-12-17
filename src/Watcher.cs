using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

// One monitor as Windows sees it (keyed by adapter + target id).
public class Mon
{
    public string Key, Name, Gdi, DevicePath;
    public IVendor Vendor;          // graphics-driver path that still reaches it when disconnected (null = not watched)
    public object Handle;
    public string VendorTopo;       // layout the vendor handle was found for
    public bool Active;             // part of the Windows desktop right now
    public bool Ours;               // Blackout disconnected it and will bring it back
    public bool Primary;
    public bool WindowsRestored, GuardCursor;
    public int OnConfirmations, RecoveryDelaySeconds;
    public DateTime RecoveryUntil, LastWindowsRestore;
    public DateTime RestoreRetryAfter;
    public string Unwatchable;      // why it is not watched on this PC (null = watched)
    public int Power = -2;          // last power reading (VCP D6): 1 on, 2-5 off/standby, -1 no answer, -2 not read
    public int OffStreak, DriverFails;
    public DateTime SilentSince = DateTime.MinValue;   // stopped answering right after "on"
    public DateTime OffSince, NextPoll, GraceUntil, NextConnCheck;
    public DcConfig Before;         // full layout from just before Blackout disconnected it
    public bool DriverVerified;     // its graphics-driver path has agreed with Windows once (checked once per run)
    public readonly List<KeyValuePair<DateTime, int>> History = new List<KeyValuePair<DateTime, int>>();

    public DateTime LastAnswer = DateTime.MinValue;

    // Silent, but answered within the last 3 s: something is changing (switching off or starting up).
    // A monitor that never answers (DDC/CI off) does not count, so it is not asked 10 times a second.
    public bool FreshSilence(DateTime now) { return Power == -1 && now - LastAnswer < TimeSpan.FromSeconds(3); }

    public void Note(int v, DateTime t)
    {
        if (v >= 0) LastAnswer = t;
        History.Add(new KeyValuePair<DateTime, int>(t, v));
        if (History.Count > 60) History.RemoveRange(0, History.Count - 60);
    }

    // Last few seconds of answers, e.g. "on -2.10…-0.95s · no answer -0.80…-0.70s · off -0.55…0.00s".
    public string Timeline(DateTime now)
    {
        var parts = new List<string>();
        int i = 0;
        while (i < History.Count && (now - History[i].Key).TotalSeconds > 8) i++;
        while (i < History.Count)
        {
            int v = History[i].Value, j = i;
            while (j + 1 < History.Count && History[j + 1].Value == v) j++;
            string what = v == 1 ? "on" : Ddc.IsOff(v) ? "off" : "no answer";
            parts.Add(string.Format("{0} {1:N2}…{2:N2}s", what, -(now - History[i].Key).TotalSeconds, -(now - History[j].Key).TotalSeconds));
            i = j + 1;
        }
        return string.Join(" · ", parts.ToArray());
    }
    public DateTime CheckUntil; public bool CheckOk;            // after disconnecting: the driver path must keep answering
    public DateTime ConfirmUntil; public bool ConfirmPending;   // after the driver said "on": Windows must see it on too
}

public class Watcher
{
    // Timing
    static readonly TimeSpan StartGrace = TimeSpan.FromSeconds(3);       // after Blackout starts
    static readonly TimeSpan WakeGrace = TimeSpan.FromSeconds(15);       // after the PC wakes the screens (monitors wake slowly)
    static readonly TimeSpan AttachGrace = TimeSpan.FromSeconds(5);      // after a monitor comes back
    static readonly TimeSpan ModeChangeGrace = TimeSpan.FromSeconds(3);  // after any resolution/Hz/HDR change
    static readonly TimeSpan OffTimeNeeded = TimeSpan.FromSeconds(0.25); // "off" (incl. the silence before it) must hold this long...
    const int OffReadsNeeded = 2;                                         // ...over at least this many answers
    static readonly TimeSpan PollOn = TimeSpan.FromSeconds(0.25);        // monitors in use (Windows' own path)
    static readonly TimeSpan PollFast = TimeSpan.FromSeconds(0.1);       // right after an "off" or a sudden silence
    static readonly TimeSpan PollOff = TimeSpan.FromSeconds(0.25);       // monitors Blackout disconnected (driver path)
    static readonly TimeSpan PollHeld = TimeSpan.FromSeconds(1);         // every monitor while a fullscreen app is in front
    static readonly TimeSpan FullscreenGrace = TimeSpan.FromSeconds(10); // no layout change for this long after leaving one (Alt+Tab)
    static readonly TimeSpan CheckTime = TimeSpan.FromSeconds(6);        // driver path must answer within this after disconnecting
    static readonly TimeSpan ConfirmTime = TimeSpan.FromSeconds(12);     // Windows must see "on" within this after reconnecting
    static readonly TimeSpan SessionEndWait = TimeSpan.FromSeconds(60);  // a logoff/shutdown still running after this was cancelled
    // Measured 27 Nov 2026: 13.6 checks/s caused 0 late frames at 240 Hz. While a fullscreen app is in front
    // the checks still slow down to one per second, since nothing is changed then anyway.

    volatile string[] cursorCandidates = new string[0];
    readonly RecoveryCursor cursor = new RecoveryCursor();
    readonly object gate = new object();
    readonly Dictionary<string, Mon> mons = new Dictionary<string, Mon>();
    readonly Dictionary<string, string> unwatchable = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    readonly List<IVendor> allVendors = new List<IVendor> { new NvidiaVendor(), new AmdVendor(), new IntelVendor() };
    readonly List<IVendor> vendors = new List<IVendor>();
    readonly List<Mon> reattachSoon = new List<Mon>();
    readonly EventWaitHandle quit;
    public readonly string Dir, LogPath, StatePath, UnwatchablePath;

    bool displayOn = true;
    DateTime displayGraceUntil, nextVendorTry, nextAvailCheck, holdUntil;
    bool stateDirty, wasPaused, fastPhase, holdLogged;
    string lastStatus = "", lastMonitors = "", topo = "";
    int lastMonCount = -1;
    volatile bool anyOurs;          // for Emergency(), which may run on another thread
    long sessionEndingTicks;        // UTC ticks of the last "Windows is logging off / shutting down", 0 = none

    public volatile bool Paused;
    public event Action<string, List<string>> StatusChanged;
    public event Action Stopped;

    public Watcher(EventWaitHandle quit)
    {
        this.quit = quit;
        Dir = AppDomain.CurrentDomain.BaseDirectory;
        LogPath = Path.Combine(Dir, "Blackout.log");
        StatePath = Path.Combine(Dir, "state.txt");
        UnwatchablePath = Path.Combine(Dir, "unwatchable.txt");
        displayGraceUntil = DateTime.Now + StartGrace;
    }

    // ---------------------------------------------------------------- events from the UI thread

    public void SetDisplayState(int s)
    {
        lock (gate)
        {
            bool on = s != 0;
            if (on && !displayOn) displayGraceUntil = DateTime.Now + WakeGrace;
            if (on != displayOn) Log("screens " + (on ? "woke up" : "went to sleep"));
            displayOn = on;
        }
    }

    public void Suspending() { lock (gate) displayOn = false; Log("PC going to sleep"); }

    // Logoff/shutdown: monitors are not reconnected on the way out (Windows restores its own layout
    // at the next start). Windows doesn't say when a shutdown is cancelled, so this expires.
    public void SessionEnding() { Interlocked.Exchange(ref sessionEndingTicks, DateTime.UtcNow.Ticks); }

    bool Ending
    {
        get
        {
            long t = Interlocked.Read(ref sessionEndingTicks);
            return t != 0 && DateTime.UtcNow - new DateTime(t, DateTimeKind.Utc) < SessionEndWait;
        }
    }

    public void Resumed()
    {
        lock (gate) { displayOn = true; displayGraceUntil = DateTime.Now + WakeGrace; }
        Log("PC woke up");
    }

    // WM_DISPLAYCHANGE: a mode change can make a monitor report "standby" for a moment.
    public void DisplayChanged()
    {
        lock (gate)
        {
            DateTime until = DateTime.Now + ModeChangeGrace;
            if (until > displayGraceUntil) displayGraceUntil = until;
        }
        // Windows can reset its cursor clip during a mode change while the watcher is inside a driver call.
        var keys = cursorCandidates;
        if (keys.Length > 0 && !Paused && !Ending)
        {
            var active = DisplayCfg.Query(DisplayCfg.QDC_ONLY_ACTIVE_PATHS);
            if (active != null) lock (cursor)
                cursor.Update(active, new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase));
        }
    }

    // ---------------------------------------------------------------- main loop

    public void Run()
    {
        Log("started");
        StartVendors(true);
        try { LoadUnwatchable(); } catch (Exception ex) { Log("unwatchable list not loaded: " + ex.Message); }
        try { LoadState(); }
        catch (Exception ex) { try { StateDamaged(ex.GetType().Name + ": " + ex.Message); } catch { } }
        while (!quit.WaitOne(fastPhase ? 20 : 100))
        {
            try { Tick(); }
            catch (Exception ex) { lock (cursor) cursor.Release(); Log("error: " + ex); quit.WaitOne(5000); }
        }
        try
        {
            lock (cursor) cursor.Release();
            if (!Ending) ReattachAll("Blackout closed");
            SaveState();
        }
        catch (Exception ex) { Log("error on exit: " + ex); }
        Log("stopped");
        var h = Stopped; if (h != null) h();
    }

    void StartVendors(bool first)
    {
        foreach (var v in allVendors)
            if (!vendors.Contains(v) && v.Start())
            {
                vendors.Add(v);
                if (!first) Log(v.Name + " graphics driver found");
                topo = "";   // re-resolve monitors
            }
        if (first)
            Log("graphics drivers: " + string.Join(", ", allVendors.Select(v => v.Name + (vendors.Contains(v) ? " yes" : " no")).ToArray()));
        nextVendorTry = DateTime.Now.AddSeconds(60);
    }

    void Tick()
    {
        DateTime now = DateTime.Now;
        if (now >= nextVendorTry && vendors.Count < allVendors.Count) StartVendors(false);

        DcConfig active = DisplayCfg.Query(DisplayCfg.QDC_ONLY_ACTIVE_PATHS);
        if (active == null) { lock (cursor) cursor.Release(); return; }

        // 1. what is on the desktop right now
        var activeKeys = new HashSet<string>();
        var primarySources = new HashSet<string>();
        foreach (var m in active.Modes)
            if (DisplayCfg.IsSourceMode(m) && DisplayCfg.I(m, 28) == 0 && DisplayCfg.I(m, 32) == 0)
                primarySources.Add(DisplayCfg.ModeKey(m));

        string newTopo = string.Join("|", active.Paths.Select(p => DisplayCfg.TargetKey(p) + "=" + DisplayCfg.SourceKey(p)).OrderBy(k => k, StringComparer.Ordinal).ToArray());
        bool topoChanged = newTopo != topo;
        topo = newTopo;

        foreach (var p in active.Paths)
        {
            string key = DisplayCfg.TargetKey(p);
            activeKeys.Add(key);
            Mon mon;
            if (!mons.TryGetValue(key, out mon)) { mon = new Mon { Key = key, GraceUntil = now }; mons[key] = mon; }
            if (mon.Ours)
            {
                mon.RecoveryDelaySeconds = now - mon.LastWindowsRestore > TimeSpan.FromMinutes(10)
                    ? 10 : Math.Min(300, Math.Max(10, mon.RecoveryDelaySeconds * 2));
                mon.LastWindowsRestore = now;
                Log(mon.Name + " restored by Windows; waiting for " + mon.RecoveryDelaySeconds + " quiet seconds");
                mon.WindowsRestored = true;
                mon.GuardCursor = true;
                mon.OnConfirmations = 0;
                mon.SilentSince = DateTime.MinValue;
                mon.Ours = false; mon.Before = null; mon.OffStreak = 0; mon.GraceUntil = now + AttachGrace; stateDirty = true;
            }
            if (mon.WindowsRestored && topoChanged)
                mon.RecoveryUntil = now.AddSeconds(mon.RecoveryDelaySeconds);
            mon.Active = true;
            mon.Primary = primarySources.Contains(DisplayCfg.SourceKey(p));
            // Names and driver paths only change with the layout, so they are looked up only then.
            if (topoChanged || mon.VendorTopo != topo)
            {
                mon.Gdi = DisplayCfg.GdiName(p);
                string name, devicePath;
                DisplayCfg.TargetInfo(p, out name, out devicePath);
                mon.Name = string.IsNullOrEmpty(name) ? (mon.Gdi ?? "Monitor") : name;
                mon.DevicePath = string.IsNullOrEmpty(devicePath) ? mon.Key : devicePath;
                mon.Vendor = null; mon.Handle = null;
                foreach (var v in vendors)
                {
                    object h = v.HandleFor(p, mon.Gdi, mon.Name);
                    if (h != null) { mon.Vendor = v; mon.Handle = h; break; }
                }
                mon.VendorTopo = topo;
            }
            string why;
            mon.Unwatchable = mon.Vendor == null ? null
                            : unwatchable.TryGetValue(mon.Vendor.Name + "|" + mon.DevicePath, out why) ? why : null;
        }

        // Windows' list of plugged-in monitors is only needed for monitors Blackout disconnected (once a second).
        HashSet<string> availableKeys = null;
        if (mons.Values.Any(m => m.Ours && !activeKeys.Contains(m.Key)) && (topoChanged || now >= nextAvailCheck))
        {
            DcConfig all = DisplayCfg.Query(DisplayCfg.QDC_ALL_PATHS);
            if (all != null)
            {
                availableKeys = new HashSet<string>();
                foreach (var p in all.Paths) if (DisplayCfg.TargetAvailable(p)) availableKeys.Add(DisplayCfg.TargetKey(p));
            }
            nextAvailCheck = now.AddSeconds(1);
        }

        foreach (var mon in mons.Values.ToList())
        {
            if (activeKeys.Contains(mon.Key)) continue;
            if (!mon.Ours) { mons.Remove(mon.Key); continue; }   // turned off by Windows or by hand: not ours
            mon.Active = false;
            if (availableKeys != null && !availableKeys.Contains(mon.Key))
            {
                Log(mon.Name + " was unplugged, forgetting it");
                mons.Remove(mon.Key); stateDirty = true;
                continue;
            }
            if (now < mon.NextConnCheck) continue;
            mon.NextConnCheck = now.AddSeconds(2);
            if (mon.Vendor == null || mon.Handle == null || !mon.Vendor.StillConnected(ref mon.Handle))
            {
                Log(mon.Name + ": the graphics driver lost track of it, giving it back to Windows");
                reattachSoon.Add(mon);
            }
        }

        if (topoChanged || stateDirty || mons.Count != lastMonCount)
        {
            lastMonCount = mons.Count;
            string sig = string.Join(", ", mons.Values.OrderBy(m => m.Name)
                .Select(m => m.Name + (m.Ours ? " (disconnected)" : m.Vendor == null ? " (not watched)" : " via " + m.Vendor.Name)).ToArray());
            if (sig != lastMonitors) { lastMonitors = sig; Log("monitors: " + sig); }
        }

        // 2. ask the monitors whether they are on
        bool on; DateTime grace;
        lock (gate) { on = displayOn; grace = displayGraceUntil; }
        bool paused = Paused;
        // While a fullscreen app (a game, a video) is in front, and for a moment after it, no layout is
        // changed: every change makes games re-check their screens (stutters, windows jumping, losing
        // fullscreen). A monitor switched off meanwhile only gets the mouse kept away from it and is
        // disconnected once the app is left. In exclusive fullscreen the game holds the mouse itself.
        var fs = Fullscreen.Current();
        bool game = fs == Fullscreen.Kind.Exclusive;
        if (fs != Fullscreen.Kind.None) holdUntil = now + FullscreenGrace;
        bool hold = now < holdUntil;
        bool watching = on && !paused && !game && now >= grace;
        foreach (var mon in mons.Values)
        {
            if (mon.Ours)
            {
                if (now < mon.NextPoll || mon.Vendor == null || mon.Handle == null) continue;
                DateTime r0 = DateTime.Now;
                int dv = mon.Vendor.GetVcp(mon.Handle, Ddc.PowerMode, 1);
                double took = (DateTime.Now - r0).TotalMilliseconds;
                if (took > 500) Log(string.Format("{0}: a check through the graphics driver took {1:N0} ms (answer {2})", mon.Name, took, dv));
                mon.Power = dv;
                mon.Note(dv, DateTime.Now);
                // No answer while disconnected = usually the monitor starting up: look again quickly.
                mon.NextPoll = DateTime.Now + (hold ? PollHeld : mon.FreshSilence(DateTime.Now) ? PollFast : PollOff);
                if (dv >= 0) mon.CheckOk = true;
                continue;
            }
            // Monitors without a driver path are never disconnected, so they are not asked at all.
            if (mon.Vendor == null || mon.Unwatchable != null) { mon.Power = -2; mon.OffStreak = 0; continue; }
            // While Windows has the screens asleep every monitor says "off".
            if (!on) { mon.OffStreak = 0; continue; }
            if (now < mon.NextPoll) continue;
            int prev = mon.Power;
            DateTime w0 = DateTime.Now;
            // Through the graphics driver when it surely reads this monitor: Windows' own path waits behind
            // other monitor tools (Monitorian, OnScreen Control) for seconds after every display change.
            bool viaDriver = mon.Vendor.TrustedMapping || mon.DriverVerified;
            int v = viaDriver ? mon.Vendor.GetVcp(mon.Handle, Ddc.PowerMode, 1) : Dxva.GetVcp(mon.Gdi, Ddc.PowerMode, 1);
            mon.Power = v;
            DateTime t = DateTime.Now;
            if ((t - w0).TotalMilliseconds > 500)
                Log(string.Format("{0}: a check through {1} took {2:N0} ms (answer {3})", mon.Name, viaDriver ? "the graphics driver" : "Windows", (t - w0).TotalMilliseconds, v));
            mon.Note(v, t);
            // An "off" (or a sudden silence) gets re-checked quickly, so a real switch-off is confirmed fast.
            mon.NextPoll = t + (hold ? PollHeld : Ddc.IsOff(v) || mon.FreshSilence(t) ? PollFast : PollOn);
            // Monitors go quiet for a moment while switching off, before they say "off". When "off"
            // follows such a silence, the switch-off started when it went quiet.
            if (v == -1 && prev == 1) mon.SilentSince = t;
            if (v == 1) mon.SilentSince = DateTime.MinValue;
            if (mon.WindowsRestored)
            {
                if (Ddc.IsOff(v)) mon.GuardCursor = true;
                mon.OnConfirmations = watching && t >= mon.GraceUntil && v == 1 ? mon.OnConfirmations + 1 : 0;
                if (mon.OnConfirmations >= 2)
                {
                    mon.WindowsRestored = false;
                    mon.LastWindowsRestore = DateTime.MinValue;
                }
                // Grace also advances on display-mode notifications with identical active paths.
                DateTime quietUntil = grace - ModeChangeGrace + TimeSpan.FromSeconds(mon.RecoveryDelaySeconds);
                if (!watching || t < mon.RecoveryUntil || t < quietUntil || !Ddc.IsOff(v))
                {
                    mon.OffStreak = 0;
                    continue;
                }
                // Require fresh consecutive off readings after the quiet period.
                mon.SilentSince = DateTime.MinValue;
            }
            if (Ddc.IsOff(v) && watching)
            {
                if (mon.OffStreak == 0)
                    mon.OffSince = mon.SilentSince != DateTime.MinValue && t - mon.SilentSince < TimeSpan.FromSeconds(2) ? mon.SilentSince : t;
                mon.OffStreak++;
            }
            else if (v == 1 || !watching) mon.OffStreak = 0;
            if (mon.ConfirmPending)
            {
                if (v == 1) mon.ConfirmPending = false;
                else if (t > mon.ConfirmUntil)
                {
                    mon.ConfirmPending = false;
                    if (Ddc.IsOff(v)) MarkUnwatchable(mon, "its graphics driver reported it on while it stayed off");
                }
            }
        }

        // 3. bring back monitors that were switched on, or that can't be watched after all
        if (paused && !wasPaused) ReattachAll("paused");
        wasPaused = paused;
        foreach (var mon in reattachSoon.Distinct().ToList()) Reattach(mon, "back to Windows", false);
        reattachSoon.Clear();
        foreach (var mon in mons.Values.Where(x => x.Ours && x.Power == 1).ToList())
            Reattach(mon, "switched on", true);
        foreach (var mon in mons.Values.Where(x => x.Ours && !x.CheckOk && DateTime.Now > x.CheckUntil).ToList())
        {
            // Self-check failed: this graphics driver can't reach the monitor once it is disconnected,
            // so Blackout could never notice it being switched on. Give it back and leave it alone.
            Reattach(mon, "could not be checked while disconnected", false);
            MarkUnwatchable(mon, "its graphics driver can't reach it while it is disconnected");
        }

        // 4. disconnect monitors that were switched off
        now = DateTime.Now;
        var held = new List<Mon>();     // off, but a fullscreen app is in front: disconnected later
        if (watching)
        {
            var cands = mons.Values.Where(m => m.Active && !m.Ours && m.Vendor != null && m.Unwatchable == null && !m.ConfirmPending
                                               && m.OffStreak >= OffReadsNeeded && now - m.OffSince >= OffTimeNeeded
                                               && now >= m.GraceUntil).ToList();
            // The driver path must see the same monitor as "off" too, before Blackout relies on it
            // (once per monitor and run; after that the self-check after disconnecting still applies).
            foreach (var c in cands.ToList())
            {
                if (c.DriverVerified || c.Vendor.TrustedMapping) continue;   // the "off" already came through the driver
                int dv = c.Vendor.GetVcp(c.Handle, Ddc.PowerMode, 2);
                if (Ddc.IsOff(dv)) { c.DriverFails = 0; c.DriverVerified = true; continue; }
                cands.Remove(c);
                c.GraceUntil = now.AddSeconds(5);
                if (++c.DriverFails >= 3)
                    MarkUnwatchable(c, dv == -1 ? "its graphics driver gives no answer for it"
                                                : "its graphics driver and Windows disagree about it");
            }
            if (cands.Count > 0)
            {
                // Keep at least one screen that is (or may be) on. If every screen is off, the main one stays.
                var candKeys = new HashSet<string>(cands.Select(c => c.Key));
                bool keeperOn = false;
                foreach (var k in activeKeys)
                {
                    if (candKeys.Contains(k)) continue;
                    Mon km;
                    if (!mons.TryGetValue(k, out km) || !Ddc.IsOff(km.Power)) { keeperOn = true; break; }
                }
                if (!keeperOn)
                {
                    var keep = cands.FirstOrDefault(c => c.Primary) ?? cands[0];
                    cands.Remove(keep);
                }
                if (cands.Count > 0)
                {
                    if (hold) held = cands;
                    else Detach(cands, active);
                }
            }
        }
        if (held.Count > 0 && !holdLogged)
        {
            Log(string.Join(", ", held.Select(c => c.Name).ToArray()) + " switched off; a fullscreen app is in front, so it is "
                + "disconnected once you leave it (the mouse is kept off it meanwhile)");
            holdLogged = true;
        }
        if (!hold) holdLogged = false;

        var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (on && !paused && !game)
        {
            foreach (var m in mons.Values)
                if (m.Ours || (m.Active && m.WindowsRestored && m.GuardCursor)) blocked.Add(m.Key);
            foreach (var m in held) blocked.Add(m.Key);
        }
        cursorCandidates = blocked.ToArray();
        // Detach may have changed the layout since the snapshot at the start of this tick.
        if (stateDirty && blocked.Count > 0) active = DisplayCfg.Query(DisplayCfg.QDC_ONLY_ACTIVE_PATHS);
        lock (cursor)
        {
            if (active != null) cursor.Update(active, blocked);
            else cursor.Release();
        }
        if (stateDirty) SaveState();
        PublishStatus(paused, hold);
        // Something is changing (an "off", a silence, a monitor starting up): wake up more often,
        // so the 0.1 s re-checks really happen every 0.1 s. Not while a fullscreen app is in front.
        DateTime end = DateTime.Now;
        fastPhase = !hold && mons.Values.Any(m => m.FreshSilence(end) || (m.Active && !m.Ours && Ddc.IsOff(m.Power)));
    }

    // ---------------------------------------------------------------- actions

    void Detach(List<Mon> cands, DcConfig active)
    {
        var keys = cands.Select(c => c.Key).ToList();
        string names = string.Join(", ", cands.Select(c => c.Name).ToArray());
        DcConfig cfg = DisplayCfg.Without(active, keys);
        if (cfg == null) return;
        DateTime t0 = DateTime.Now;
        int r = DisplayCfg.Apply(cfg);
        DateTime now = DateTime.Now;
        if (r == 0)
        {
            Log(string.Format("{0} switched off -> disconnected ({1:N2} s after it stopped saying 'on', Windows took {2:N0} ms) | {3}",
                names, cands.Max(c => (t0 - c.OffSince).TotalSeconds), (now - t0).TotalMilliseconds, cands[0].Timeline(t0)));
            foreach (var c in cands)
            {
                c.Ours = true; c.Active = false; c.Before = active.Clone();
                c.WindowsRestored = false;
                c.OffStreak = 0; c.NextPoll = now + PollOff; c.NextConnCheck = now.AddSeconds(2);
                c.CheckOk = false; c.CheckUntil = now + CheckTime;
            }
            anyOurs = true;
            stateDirty = true;
        }
        else
        {
            foreach (var c in cands) c.GraceUntil = now.AddMinutes(1);
            Log("could not disconnect " + names + " (error " + r + "), retrying in a minute");
        }
    }

    bool IsActive(string key)
    {
        var cur = DisplayCfg.Query(DisplayCfg.QDC_ONLY_ACTIVE_PATHS);
        return cur != null && cur.Paths.Any(p => DisplayCfg.TargetKey(p) == key);
    }

    bool Reattach(Mon mon, string why, bool confirm)
    {
        if (!mon.Ours) return true;
        DateTime now = DateTime.Now;
        if (why != "paused" && why != "Blackout closed" && now < mon.RestoreRetryAfter) return false;
        string timeline = mon.Timeline(now);
        bool ok = false;
        var cur = DisplayCfg.Query(DisplayCfg.QDC_ONLY_ACTIVE_PATHS);
        if (cur != null && mon.Before != null)
        {
            // 1. This monitor back in its old place, everything else as it is now (a resolution or refresh
            //    rate changed meanwhile, by hand or by a game, stays).
            // 2. Same screens as before: the exact old layout.
            // 3. Windows' saved layout (below).
            var tries = new List<DcConfig>();
            var merged = DisplayCfg.Restore(cur, mon.Before, mon.Key);
            if (merged != null) tries.Add(merged);
            var curKeys = new HashSet<string>(cur.Paths.Select(p => DisplayCfg.TargetKey(p)));
            curKeys.Add(mon.Key);
            if (curKeys.SetEquals(mon.Before.Paths.Select(p => DisplayCfg.TargetKey(p)))) tries.Add(mon.Before);
            int r = -1;
            foreach (var cfg in tries)
            {
                r = DisplayCfg.Apply(cfg);
                ok = r == 0 && IsActive(mon.Key);
                if (ok) break;
            }
            if (!ok) Log("layout restore for " + mon.Name + " failed (error " + r + "), using Windows' saved layout");
        }
        if (!ok)
        {
            int r = DisplayCfg.ExtendFromDatabase();
            ok = r == 0 && IsActive(mon.Key);
        }
        if (ok)
        {
            mon.Ours = false; mon.Active = true; mon.Before = null; mon.OffStreak = 0;
            mon.GraceUntil = now + AttachGrace; mon.NextPoll = now + PollOn;
            if (confirm) { mon.ConfirmPending = true; mon.ConfirmUntil = now + ConfirmTime; }
            Log(string.Format("{0} {1} -> reconnected (Windows took {2:N0} ms) | {3}", mon.Name, why, (DateTime.Now - now).TotalMilliseconds, timeline));
            stateDirty = true;
        }
        else
        {
            mon.RestoreRetryAfter = now.AddMinutes(1);
            mon.NextPoll = now.AddSeconds(5);
            Log("could not reconnect " + mon.Name + ", retrying in a minute");
        }
        return ok;
    }

    void ReattachAll(string why)
    {
        foreach (var mon in mons.Values.Where(m => m.Ours).ToList()) Reattach(mon, why, false);
    }

    // Last resort when Blackout is crashing: hand every monitor it disconnected back to Windows.
    public void Emergency()
    {
        try
        {
            // A flag, not a look at the monitor list: this may run on another thread while the list changes.
            if (!anyOurs) return;
            DisplayCfg.ExtendFromDatabase();
            if (File.Exists(StatePath)) File.Delete(StatePath);
            Log("crashing: gave all disconnected monitors back to Windows");
        }
        catch { }
    }

    // ---------------------------------------------------------------- monitors this PC can't watch

    void MarkUnwatchable(Mon mon, string reason)
    {
        if (mon.Vendor == null) return;
        string key = mon.Vendor.Name + "|" + mon.DevicePath;
        if (unwatchable.ContainsKey(key)) return;
        unwatchable[key] = reason;
        mon.Unwatchable = reason;
        Log(mon.Name + " is no longer watched: " + reason + " (delete unwatchable.txt to try again)");
        try { File.AppendAllText(UnwatchablePath, key + "\t" + reason + "\t" + mon.Name + "\t" + DateTime.Now.ToString("yyyy-MM-dd HH:mm") + Environment.NewLine); }
        catch { }
    }

    void LoadUnwatchable()
    {
        if (!File.Exists(UnwatchablePath)) return;
        foreach (var line in File.ReadAllLines(UnwatchablePath))
        {
            var f = line.Split('\t');
            if (f.Length >= 2 && f[0].Length > 0) unwatchable[f[0]] = f[1];
        }
    }

    // ---------------------------------------------------------------- status for the tray

    void PublishStatus(bool paused, bool hold)
    {
        var lines = new List<string>();
        int ours = 0, watched = 0;
        foreach (var m in mons.Values.OrderBy(x => x.Ours).ThenBy(x => x.Name))
        {
            string s;
            if (m.Ours) { s = "off, disconnected"; ours++; }
            else if (m.Vendor == null) s = "not watched (graphics card not supported)";
            else if (m.Unwatchable != null) s = "not watched: " + m.Unwatchable;
            else
            {
                watched++;
                if (m.Power == 1) s = "on";
                else if (Ddc.IsOff(m.Power)) s = "off";
                else if (m.Power == -1) s = "no answer (is DDC/CI on in its menu?)";
                else s = "checking";
            }
            lines.Add(m.Name + "  ·  " + s);
        }
        string tip = paused ? "Blackout · paused"
                   : ours > 0 ? string.Format("Blackout · {0} off and disconnected", ours)
                   : string.Format("Blackout · watching {0} monitor{1}", watched, watched == 1 ? "" : "s");
        if (hold && !paused) lines.Add("(fullscreen app in front: no changes until you leave it)");
        // ✓ = this graphics driver runs one of the monitors right now, ✗ = it doesn't (or isn't in this PC).
        var inUse = new HashSet<IVendor>(mons.Values.Where(m => m.Vendor != null).Select(m => m.Vendor));
        lines.Add("Graphics:  " + string.Join("  ·  ", allVendors.Select(v => v.Name + (inUse.Contains(v) ? " ✓" : " ✗")).ToArray()));
        Publish(tip, lines);
    }

    void Publish(string tip, List<string> lines)
    {
        string key = tip + "|" + string.Join("|", lines.ToArray());
        if (key == lastStatus) return;
        lastStatus = key;
        var h = StatusChanged; if (h != null) h(tip, lines);
    }

    // ---------------------------------------------------------------- state (survives a Blackout restart, not a PC restart)

    [DllImport("kernel32.dll")] static extern ulong GetTickCount64();
    static DateTime BootTime() { return DateTime.UtcNow - TimeSpan.FromMilliseconds(GetTickCount64()); }

    static string B64(string s) { return Convert.ToBase64String(Encoding.UTF8.GetBytes(s ?? "")); }
    static string UnB64(string s) { return Encoding.UTF8.GetString(Convert.FromBase64String(s)); }

    void SaveState()
    {
        stateDirty = false;
        anyOurs = mons.Values.Any(m => m.Ours);
        var ours = mons.Values.Where(m => m.Ours && m.Before != null && m.Vendor != null && m.Handle != null).ToList();
        if (ours.Count == 0) { if (File.Exists(StatePath)) File.Delete(StatePath); return; }
        var sb = new StringBuilder();
        sb.Append("boot2\t").Append(BootTime().Ticks).Append('\n');
        foreach (var m in ours)
            sb.Append("D\t").Append(m.Key).Append('\t').Append(m.Vendor.Name).Append('\t').Append(B64(m.Vendor.Save(m.Handle)))
              .Append('\t').Append(B64(m.Name)).Append('\t').Append(B64(m.DevicePath)).Append('\t').Append(B64(m.Before.Serialize())).Append('\n');
        string tmp = StatePath + ".tmp";
        File.WriteAllText(tmp, sb.ToString());
        // Swapped in one step, so a crash in between never leaves no state (or half a state) behind.
        if (File.Exists(StatePath)) File.Replace(tmp, StatePath, null);
        else File.Move(tmp, StatePath);
    }

    void LoadState()
    {
        if (File.Exists(StatePath + ".tmp")) File.Delete(StatePath + ".tmp");   // left over from a crash while saving
        if (!File.Exists(StatePath)) return;
        var lines = File.ReadAllLines(StatePath);
        long bootTicks;
        if (lines.Length == 0 || !lines[0].StartsWith("boot2\t") || !long.TryParse(lines[0].Substring(6), out bootTicks))
        {
            StateDamaged("its first line is not readable");
            return;
        }
        var boot = new DateTime(bootTicks, DateTimeKind.Utc);
        if (Math.Abs((boot - BootTime()).TotalMinutes) > 2) { File.Delete(StatePath); return; } // from before a restart
        int damaged = 0;
        foreach (var line in lines.Skip(1))
        {
            if (line.Length == 0) continue;
            try
            {
                var f = line.Split('\t');
                if (f.Length != 7 || f[0] != "D") throw new FormatException("unknown line");
                var m = new Mon { Key = f[1], Name = UnB64(f[4]), DevicePath = UnB64(f[5]), Before = DcConfig.Parse(UnB64(f[6])), Ours = true, CheckOk = true };
                m.Vendor = vendors.FirstOrDefault(v => v.Name == f[2]);
                if (m.Vendor != null) m.Handle = m.Vendor.Load(UnB64(f[3]));
                mons[m.Key] = m;
                Log("still disconnected from last run: " + m.Name);
            }
            catch (Exception) { damaged++; }
        }
        anyOurs = mons.Values.Any(m => m.Ours);
        if (damaged > 0) StateDamaged(damaged + " monitor line(s) are not readable");
    }

    // A monitor Blackout disconnected can't be tracked any more: hand everything back to Windows
    // (it is disconnected again if it is still off).
    void StateDamaged(string why)
    {
        Log("state.txt is damaged (" + why + "): giving all monitors back to Windows");
        DisplayCfg.ExtendFromDatabase();
        File.Delete(StatePath);
        foreach (var m in mons.Values) m.Ours = false;
        mons.Clear();
        anyOurs = false;
    }

    // ---------------------------------------------------------------- log

    static readonly object logGate = new object();

    public void Log(string msg)
    {
        lock (logGate)
        {
            try
            {
                var fi = new FileInfo(LogPath);
                if (fi.Exists && fi.Length > 512 * 1024)
                {
                    var keep = File.ReadAllLines(LogPath);
                    File.WriteAllLines(LogPath, keep.Skip(keep.Length / 2).ToArray());
                }
                File.AppendAllText(LogPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + msg + Environment.NewLine);
            }
            catch { }
        }
    }
}
