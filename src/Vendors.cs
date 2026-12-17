using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Threading;

// A graphics-driver path to a monitor's DDC/CI line that still works after Windows has
// removed the monitor from the desktop. Windows' own path (Dxva) stops working then.
public interface IVendor
{
    string Name { get; }
    // True when the vendor finds the monitor by its Windows name, so a reading is certainly that monitor's.
    bool TrustedMapping { get; }
    bool Start();
    object HandleFor(byte[] path, string gdi, string monitorName);   // monitor in the desktop -> handle, or null
    bool StillConnected(ref object h);                                // cable still in? may refresh the handle
    int GetVcp(object h, byte code, int attempts);                    // -1 = no valid answer
    string Save(object h);
    object Load(string s);
    string Describe();                                                 // for --diag
}

static class Native
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryEx(string name, IntPtr file, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] public static extern IntPtr GetProcAddress(IntPtr h, string name);

    // Graphics-driver DLLs come from System32 only, never from the folder Blackout.exe is in.
    public static IntPtr LoadSystemLibrary(string name) { return LoadLibraryEx(name, IntPtr.Zero, 0x800 /*LOAD_LIBRARY_SEARCH_SYSTEM32*/); }

    public static T Proc<T>(IntPtr lib, string name) where T : class
    {
        IntPtr p = GetProcAddress(lib, name);
        if (p == IntPtr.Zero) return null;
        return Marshal.GetDelegateForFunctionPointer(p, typeof(T)) as T;
    }
}

// ------------------------------------------------------------------ NVIDIA (NVAPI)

public class NvidiaVendor : IVendor
{
    public string Name { get { return "NVIDIA"; } }
    public bool TrustedMapping { get { return true; } }

    [HandleProcessCorruptedStateExceptions, SecurityCritical]
    public bool Start() { try { return NvDdc.Start(); } catch { return false; } }

    [HandleProcessCorruptedStateExceptions, SecurityCritical]
    public object HandleFor(byte[] path, string gdi, string monitorName)
    {
        try { uint id = NvDdc.IdForGdiName(gdi); return id == 0 ? null : (object)id; }
        catch { return null; }
    }

    [HandleProcessCorruptedStateExceptions, SecurityCritical]
    public bool StillConnected(ref object h)
    {
        try
        {
            uint id = (uint)h;
            var list = NvDdc.Displays();
            if (list.Count == 0) { NvDdc.Reset(); NvDdc.Start(); list = NvDdc.Displays(); }
            foreach (var d in list) if (d.DisplayId == id) return d.Connected;
            return false;
        }
        catch { return true; }
    }

    // GPU handle per display, so a check doesn't have to list every display first.
    readonly Dictionary<uint, DateTime> nextLookup = new Dictionary<uint, DateTime>();
    readonly Dictionary<uint, IntPtr> gpuOf = new Dictionary<uint, IntPtr>();

    [HandleProcessCorruptedStateExceptions, SecurityCritical]
    public int GetVcp(object h, byte code, int attempts)
    {
        try
        {
            uint id = (uint)h;
            IntPtr gpu;
            if (gpuOf.TryGetValue(id, out gpu))
            {
                int v = NvDdc.GetVcp(gpu, id, code, attempts);
                if (v >= 0) return v;
            }
            // Silence is common during power transitions. Throttle full adapter discovery.
            DateTime now = DateTime.UtcNow;
            DateTime allowed;
            if (nextLookup.TryGetValue(id, out allowed) && now < allowed) return -1;
            nextLookup[id] = now.AddSeconds(10);
            gpuOf.Remove(id);
            foreach (var d in NvDdc.Displays())
                if (d.DisplayId == id) { gpuOf[id] = d.Gpu; return NvDdc.GetVcp(d.Gpu, id, code, attempts); }
            return -1;
        }
        catch { return -1; }
    }

    public string Save(object h) { return ((uint)h).ToString(); }
    public object Load(string s) { uint v; return uint.TryParse(s, out v) ? (object)v : null; }

    [HandleProcessCorruptedStateExceptions, SecurityCritical]
    public string Describe()
    {
        try
        {
            var sb = new StringBuilder();
            foreach (var d in NvDdc.Displays())
                sb.AppendFormat("  display 0x{0:X8} connector={1} active={2} connected={3}\n", d.DisplayId, d.Conn, d.Active, d.Connected);
            return sb.ToString();
        }
        catch (Exception ex) { return "  error: " + ex.Message + "\n"; }
    }
}

// ------------------------------------------------------------------ AMD (ADL, atiadlxx.dll)

public class AmdVendor : IVendor
{
    public string Name { get { return "AMD"; } }
    public bool TrustedMapping { get { return true; } }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate IntPtr MallocCb(int size);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CreateD(MallocCb cb, int enumConnected, out IntPtr ctx);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int NumAdaptersD(IntPtr ctx, out int n);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int AdapterInfoD(IntPtr ctx, IntPtr buf, int size);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int DisplayInfoD(IntPtr ctx, int adapter, out int num, out IntPtr info, int forceDetect);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int DdcD(IntPtr ctx, int adapter, int display, int option, int cmdIndex, int sendLen, byte[] send, ref int recvLen, byte[] recv);

    static readonly MallocCb malloc = size => Marshal.AllocHGlobal(size);   // kept alive for the process lifetime
    IntPtr ctx;
    NumAdaptersD numAdapters; AdapterInfoD adapterInfo; DisplayInfoD displayInfo; DdcD ddc;

    const int AdapterInfoSize = 1572, DisplayInfoSize = 552;
    const int CONNECTED = 1, MAPPED = 2;

    public class Handle { public int Adapter, Display; public int Mode; }   // Mode: 0 unknown, 1 combined, 2 split
    class Adapter { public int Index, Vendor; public string Gdi; public bool IsAmd { get { return Vendor == 1002 || Vendor == 0x1002; } } }
    class Display { public int Logical, LogicalAdapter, PhysicalAdapter, Value, Mask; public string Name; public bool Connected { get { return (Mask & Value & CONNECTED) != 0; } } public bool Mapped { get { return (Mask & Value & MAPPED) != 0; } } }

    [HandleProcessCorruptedStateExceptions, SecurityCritical]
    public bool Start()
    {
        if (ctx != IntPtr.Zero) return true;
        try
        {
            IntPtr lib = Native.LoadSystemLibrary("atiadlxx.dll");
            if (lib == IntPtr.Zero) return false;
            var create = Native.Proc<CreateD>(lib, "ADL2_Main_Control_Create");
            numAdapters = Native.Proc<NumAdaptersD>(lib, "ADL2_Adapter_NumberOfAdapters_Get");
            adapterInfo = Native.Proc<AdapterInfoD>(lib, "ADL2_Adapter_AdapterInfo_Get");
            displayInfo = Native.Proc<DisplayInfoD>(lib, "ADL2_Display_DisplayInfo_Get");
            ddc = Native.Proc<DdcD>(lib, "ADL2_Display_DDCBlockAccess_Get");
            if (create == null || numAdapters == null || adapterInfo == null || displayInfo == null || ddc == null) return false;
            IntPtr c;
            if (create(malloc, 1, out c) != 0) return false;
            ctx = c;
            return true;
        }
        catch { return false; }
    }

    List<Adapter> Adapters()
    {
        var res = new List<Adapter>();
        int n;
        if (numAdapters(ctx, out n) != 0 || n <= 0 || n > 256) return res;
        IntPtr buf = Marshal.AllocHGlobal(n * AdapterInfoSize);
        try
        {
            Marshal.Copy(new byte[n * AdapterInfoSize], 0, buf, n * AdapterInfoSize);   // zero it in one go
            for (int i = 0; i < n; i++) Marshal.WriteInt32(buf, i * AdapterInfoSize, AdapterInfoSize);
            if (adapterInfo(ctx, buf, n * AdapterInfoSize) != 0) return res;
            for (int i = 0; i < n; i++)
            {
                IntPtr e = buf + i * AdapterInfoSize;
                res.Add(new Adapter { Index = Marshal.ReadInt32(e, 4), Vendor = Marshal.ReadInt32(e, 276), Gdi = Marshal.PtrToStringAnsi(e + 536) });
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
        return res;
    }

    List<Display> Displays(int adapter)
    {
        var res = new List<Display>();
        int num; IntPtr info;
        if (displayInfo(ctx, adapter, out num, out info, 0) != 0 || info == IntPtr.Zero) return res;
        try
        {
            for (int i = 0; i < num && i < 64; i++)
            {
                IntPtr e = info + i * DisplayInfoSize;
                res.Add(new Display
                {
                    Logical = Marshal.ReadInt32(e, 0), LogicalAdapter = Marshal.ReadInt32(e, 8), PhysicalAdapter = Marshal.ReadInt32(e, 12),
                    Name = Marshal.PtrToStringAnsi(e + 20), Mask = Marshal.ReadInt32(e, 544), Value = Marshal.ReadInt32(e, 548)
                });
            }
        }
        finally { Marshal.FreeHGlobal(info); }
        return res;
    }

    [HandleProcessCorruptedStateExceptions, SecurityCritical]
    public object HandleFor(byte[] path, string gdi, string monitorName)
    {
        if (ctx == IntPtr.Zero || gdi == null) return null;
        try
        {
            foreach (var a in Adapters())
            {
                if (!a.IsAmd || !string.Equals(a.Gdi, gdi, StringComparison.OrdinalIgnoreCase)) continue;
                var mine = Displays(a.Index).FindAll(d => d.Connected && d.Mapped && d.LogicalAdapter == a.Index);
                if (mine.Count > 1) mine = mine.FindAll(d => string.Equals(d.Name, monitorName, StringComparison.OrdinalIgnoreCase));
                if (mine.Count == 1) return new Handle { Adapter = a.Index, Display = mine[0].Logical };
            }
        }
        catch { }
        return null;
    }

    [HandleProcessCorruptedStateExceptions, SecurityCritical]
    public bool StillConnected(ref object h)
    {
        try
        {
            var hd = (Handle)h;
            var list = Displays(hd.Adapter);
            if (list.Count == 0) return true;   // can't tell; Windows' own check still applies
            foreach (var d in list) if (d.Logical == hd.Display) return d.Connected;
            return false;
        }
        catch { return true; }
    }

    [HandleProcessCorruptedStateExceptions, SecurityCritical]
    public int GetVcp(object h, byte code, int attempts)
    {
        try
        {
            var hd = (Handle)h;
            var req = Ddc.Request(code);
            var send = new byte[6];
            send[0] = 0x6E; Array.Copy(req, 0, send, 1, 5);
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                // 1: one call writes the request and reads the reply (how AMD's own DDC sample does it)
                if (hd.Mode != 2)
                {
                    var recv = new byte[16]; int len = 11;
                    if (ddc(ctx, hd.Adapter, hd.Display, 0, 0, send.Length, send, ref len, recv) == 0)
                    {
                        int v = Ddc.ParseReply(recv, recv.Length, code);
                        if (v >= 0) { hd.Mode = 1; return v; }
                    }
                }
                // 2: separate write, wait, read
                if (hd.Mode != 1)
                {
                    int none = 0;
                    if (ddc(ctx, hd.Adapter, hd.Display, 0, 0, send.Length, send, ref none, new byte[1]) == 0)
                    {
                        Thread.Sleep(45);
                        var recv = new byte[16]; int len = 11;
                        if (ddc(ctx, hd.Adapter, hd.Display, 0, 0, 1, new byte[] { 0x6F }, ref len, recv) == 0)
                        {
                            int v = Ddc.ParseReply(recv, recv.Length, code);
                            if (v >= 0) { hd.Mode = 2; return v; }
                        }
                    }
                }
                Thread.Sleep(40);
            }
            return -1;
        }
        catch { return -1; }
    }

    [HandleProcessCorruptedStateExceptions, SecurityCritical]
    public string Describe()
    {
        if (ctx == IntPtr.Zero) return "  (ADL not loaded)\n";
        try
        {
            var sb = new StringBuilder();
            var seen = new HashSet<string>();
            foreach (var a in Adapters())
            {
                sb.AppendFormat("  adapter {0}: {1} vendor={2}{3}\n", a.Index, a.Gdi, a.Vendor, a.IsAmd ? "" : " (not AMD, ignored)");
                if (!a.IsAmd) continue;
                foreach (var d in Displays(a.Index))
                {
                    string k = d.PhysicalAdapter + ":" + d.Logical;
                    if (!seen.Add(k)) continue;
                    sb.AppendFormat("    display {0} '{1}' logicalAdapter={2} physicalAdapter={3} connected={4} mapped={5}\n",
                        d.Logical, d.Name, d.LogicalAdapter, d.PhysicalAdapter, d.Connected, d.Mapped);
                }
            }
            return sb.ToString();
        }
        catch (Exception ex) { return "  error: " + ex.Message + "\n"; }
    }

    public string Save(object h) { var hd = (Handle)h; return hd.Adapter + "," + hd.Display + "," + hd.Mode; }
    public object Load(string s)
    {
        var f = s.Split(',');
        int a, d, m;
        if (f.Length < 3 || !int.TryParse(f[0], out a) || !int.TryParse(f[1], out d) || !int.TryParse(f[2], out m)) return null;
        return new Handle { Adapter = a, Display = d, Mode = m };
    }
}

// ------------------------------------------------------------------ Intel (IGCL, ControlLib.dll)

public class IntelVendor : IVendor
{
    public string Name { get { return "Intel"; } }
    public bool TrustedMapping { get { return false; } }   // matched by target id only

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int InitD(IntPtr args, out IntPtr api);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int EnumD(IntPtr parent, ref uint count, [In, Out] IntPtr[] items);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int PropsD(IntPtr output, IntPtr props);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int I2CD(IntPtr output, IntPtr args);

    IntPtr api;
    EnumD enumDevices, enumOutputs; PropsD props; I2CD i2c;

    const int PropsSize = 200, I2CSize = 168;
    const uint ACTIVE = 1, ATTACHED = 2;

    public class Handle { public IntPtr Output; public uint Target; }
    class Output { public IntPtr H; public uint Target; public uint Flags; }

    [HandleProcessCorruptedStateExceptions, SecurityCritical]
    public bool Start()
    {
        if (api != IntPtr.Zero) return true;
        try
        {
            IntPtr lib = Native.LoadSystemLibrary("ControlLib.dll");
            if (lib == IntPtr.Zero) return false;
            var init = Native.Proc<InitD>(lib, "ctlInit");
            enumDevices = Native.Proc<EnumD>(lib, "ctlEnumerateDevices");
            enumOutputs = Native.Proc<EnumD>(lib, "ctlEnumerateDisplayOutputs");
            props = Native.Proc<PropsD>(lib, "ctlGetDisplayProperties");
            i2c = Native.Proc<I2CD>(lib, "ctlI2CAccess");
            if (init == null || enumDevices == null || enumOutputs == null || props == null || i2c == null) return false;
            foreach (uint minor in new uint[] { 1, 0 })
            {
                IntPtr args = Marshal.AllocHGlobal(64);
                try
                {
                    for (int i = 0; i < 64; i += 4) Marshal.WriteInt32(args, i, 0);
                    Marshal.WriteInt32(args, 0, 36);                       // Size
                    Marshal.WriteInt32(args, 8, (int)((1u << 16) | minor));  // AppVersion 1.x
                    Marshal.Copy(Guid.NewGuid().ToByteArray(), 0, args + 20, 16);
                    IntPtr a;
                    if (init(args, out a) == 0 && a != IntPtr.Zero) { api = a; return true; }
                }
                finally { Marshal.FreeHGlobal(args); }
            }
            return false;
        }
        catch { return false; }
    }

    List<Output> Outputs()
    {
        var res = new List<Output>();
        uint n = 0;
        if (enumDevices(api, ref n, null) != 0 || n == 0 || n > 16) return res;
        var devs = new IntPtr[n];
        if (enumDevices(api, ref n, devs) != 0) return res;
        foreach (var dev in devs)
        {
            uint m = 0;
            if (enumOutputs(dev, ref m, null) != 0 || m == 0 || m > 32) continue;
            var outs = new IntPtr[m];
            if (enumOutputs(dev, ref m, outs) != 0) continue;
            foreach (var o in outs)
            {
                IntPtr p = Marshal.AllocHGlobal(512);
                try
                {
                    for (int i = 0; i < 512; i += 4) Marshal.WriteInt32(p, i, 0);
                    Marshal.WriteInt32(p, 0, PropsSize);
                    if (props(o, p) != 0) continue;
                    res.Add(new Output { H = o, Target = (uint)Marshal.ReadInt32(p, 8), Flags = (uint)Marshal.ReadInt32(p, 48) });
                }
                finally { Marshal.FreeHGlobal(p); }
            }
        }
        return res;
    }

    [HandleProcessCorruptedStateExceptions, SecurityCritical]
    public object HandleFor(byte[] path, string gdi, string monitorName)
    {
        if (api == IntPtr.Zero) return null;
        try
        {
            uint target = DisplayCfg.U(path, 28);
            var hits = Outputs().FindAll(o => o.Target == target && (o.Flags & ACTIVE) != 0);
            if (hits.Count == 1) return new Handle { Output = hits[0].H, Target = target };
        }
        catch { }
        return null;
    }

    [HandleProcessCorruptedStateExceptions, SecurityCritical]
    public bool StillConnected(ref object h)
    {
        try
        {
            var hd = (Handle)h;
            var all = Outputs();
            if (all.Count == 0) return true;   // the driver listed nothing at all: can't tell (like AMD)
            var hits = all.FindAll(o => o.Target == hd.Target);
            if (hits.Count == 0) return false;
            if (hits.Count > 1) return true;   // ambiguous: keep the handle, Windows' own check still applies
            hd.Output = hits[0].H;
            return (hits[0].Flags & ATTACHED) != 0;
        }
        catch { return true; }
    }

    int Access(IntPtr output, bool write, byte[] data, int size, byte[] readBack)
    {
        IntPtr a = Marshal.AllocHGlobal(I2CSize);
        try
        {
            for (int i = 0; i < I2CSize; i++) Marshal.WriteByte(a, i, 0);
            Marshal.WriteInt32(a, 0, I2CSize);
            Marshal.WriteInt32(a, 8, size);        // DataSize
            Marshal.WriteInt32(a, 12, 0x6E);       // Address
            Marshal.WriteInt32(a, 16, write ? 2 : 1);  // OpType: 1 read, 2 write
            Marshal.WriteInt32(a, 20, 0x51);       // Offset (DDC/CI host address)
            if (write) Marshal.Copy(data, 0, a + 40, size);
            int r = i2c(output, a);
            if (r == 0 && readBack != null) Marshal.Copy(a + 40, readBack, 0, Math.Min(size, readBack.Length));
            return r;
        }
        finally { Marshal.FreeHGlobal(a); }
    }

    [HandleProcessCorruptedStateExceptions, SecurityCritical]
    public int GetVcp(object h, byte code, int attempts)
    {
        try
        {
            var hd = (Handle)h;
            var req = Ddc.Request(code);              // 51 82 01 code chk; IGCL sends the 0x51 as Offset
            var body = new byte[] { req[1], req[2], req[3], req[4] };
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                if (Access(hd.Output, true, body, body.Length, null) == 0)
                {
                    Thread.Sleep(45);
                    var recv = new byte[16];
                    if (Access(hd.Output, false, null, 11, recv) == 0)
                    {
                        int v = Ddc.ParseReply(recv, recv.Length, code);
                        if (v >= 0) return v;
                    }
                }
                Thread.Sleep(40);
            }
            return -1;
        }
        catch { return -1; }
    }

    public string Save(object h) { return ((Handle)h).Target.ToString(); }

    [HandleProcessCorruptedStateExceptions, SecurityCritical]
    public string Describe()
    {
        if (api == IntPtr.Zero) return "  (IGCL not loaded)\n";
        try
        {
            var sb = new StringBuilder();
            foreach (var o in Outputs()) sb.AppendFormat("  output target={0} flags=0x{1:X} active={2} attached={3}\n", o.Target, o.Flags, (o.Flags & ACTIVE) != 0, (o.Flags & ATTACHED) != 0);
            return sb.ToString();
        }
        catch (Exception ex) { return "  error: " + ex.Message + "\n"; }
    }

    [HandleProcessCorruptedStateExceptions, SecurityCritical]
    public object Load(string s)
    {
        try
        {
            uint t;
            if (api == IntPtr.Zero || !uint.TryParse(s, out t)) return null;
            var hits = Outputs().FindAll(o => o.Target == t);
            return hits.Count == 1 ? new Handle { Output = hits[0].H, Target = t } : null;
        }
        catch { return null; }
    }
}
