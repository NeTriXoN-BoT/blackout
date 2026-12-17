using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

// DDC/CI through the NVIDIA driver's I2C access. Works for connected outputs
// even when Windows has them detached from the desktop.
public static class NvDdc
{
    [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr QueryInterface(uint id);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int InitD();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int EnumGpusD([Out] IntPtr[] h, out int n);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int ConnIdsD(IntPtr gpu, IntPtr ids, ref uint n, uint flags);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int I2CD(IntPtr gpu, IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int IdByNameD([MarshalAs(UnmanagedType.LPStr)] string name, out uint id);

    static InitD Init; static EnumGpusD EnumGpus; static ConnIdsD ConnIds; static I2CD I2CRead, I2CWrite; static IdByNameD IdByName;
    static bool ready;

    static T F<T>(uint id) where T : class
    {
        IntPtr p = QueryInterface(id);
        if (p == IntPtr.Zero) return null;
        return Marshal.GetDelegateForFunctionPointer(p, typeof(T)) as T;
    }

    public static bool Start()
    {
        if (ready) return true;
        try
        {
            Init = F<InitD>(0x0150E828); EnumGpus = F<EnumGpusD>(0xE5AC921F); ConnIds = F<ConnIdsD>(0x0078DBA2);
            I2CRead = F<I2CD>(0x2FDE12C5); I2CWrite = F<I2CD>(0xE812EB07); IdByName = F<IdByNameD>(0xAE457190);
            if (Init == null || EnumGpus == null || ConnIds == null || I2CRead == null || I2CWrite == null || IdByName == null) return false;
            ready = Init() == 0;
        }
        catch (DllNotFoundException) { ready = false; }
        return ready;
    }

    // Forces a fresh NvAPI_Initialize on the next Start(), e.g. after a driver restart.
    public static void Reset() { ready = false; }

    public class Disp
    {
        public IntPtr Gpu; public uint DisplayId; public uint Flags; public int Conn;
        public bool Active { get { return ((Flags >> 2) & 1) != 0; } }
        public bool Connected { get { return ((Flags >> 6) & 1) != 0; } }
    }

    public static List<Disp> Displays()
    {
        var res = new List<Disp>();
        if (!ready) return res;
        var h = new IntPtr[64]; int n;
        if (EnumGpus(h, out n) != 0) return res;
        for (int g = 0; g < n; g++)
        {
            uint cnt = 0;
            if (ConnIds(h[g], IntPtr.Zero, ref cnt, 0) != 0 || cnt == 0) continue;
            const int sz = 16;
            IntPtr buf = Marshal.AllocHGlobal(sz * (int)cnt);
            try
            {
                for (int i = 0; i < cnt; i++)
                {
                    for (int b = 0; b < sz; b += 4) Marshal.WriteInt32(buf, i * sz + b, 0);
                    Marshal.WriteInt32(buf, i * sz, sz | (3 << 16));
                }
                if (ConnIds(h[g], buf, ref cnt, 0) == 0)
                    for (int i = 0; i < cnt; i++)
                        res.Add(new Disp
                        {
                            Gpu = h[g],
                            Conn = Marshal.ReadInt32(buf, i * sz + 4),
                            DisplayId = (uint)Marshal.ReadInt32(buf, i * sz + 8),
                            Flags = (uint)Marshal.ReadInt32(buf, i * sz + 12)
                        });
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        return res;
    }

    // displayId for an active Windows source like \\.\DISPLAY2, 0 if not an NVIDIA display.
    public static uint IdForGdiName(string name)
    {
        if (!ready) return 0;
        uint id;
        return IdByName(name, out id) == 0 ? id : 0;
    }

    static int DoI2C(I2CD fn, IntPtr gpu, uint displayId, byte[] reg, byte[] data)
    {
        IntPtr info = Marshal.AllocHGlobal(64);
        IntPtr pReg = IntPtr.Zero, pData = Marshal.AllocHGlobal(Math.Max(1, data.Length));
        try
        {
            for (int i = 0; i < 64; i += 4) Marshal.WriteInt32(info, i, 0);
            if (reg != null && reg.Length > 0) { pReg = Marshal.AllocHGlobal(reg.Length); Marshal.Copy(reg, 0, pReg, reg.Length); }
            Marshal.Copy(data, 0, pData, data.Length);
            Marshal.WriteInt32(info, 0, 64 | (3 << 16));   // NV_I2C_INFO_VER3
            Marshal.WriteInt32(info, 4, (int)displayId);
            Marshal.WriteByte(info, 8, 1);                 // bIsDDCPort
            Marshal.WriteByte(info, 9, 0x6E);              // DDC/CI address (shifted)
            Marshal.WriteIntPtr(info, 16, pReg);
            Marshal.WriteInt32(info, 24, reg == null ? 0 : reg.Length);
            Marshal.WriteIntPtr(info, 32, pData);
            Marshal.WriteInt32(info, 40, data.Length);
            Marshal.WriteInt32(info, 44, 0xFFFF);          // i2cSpeed (deprecated)
            Marshal.WriteInt32(info, 48, 0);               // default speed
            int r = fn(gpu, info);
            Marshal.Copy(pData, data, 0, data.Length);
            return r;
        }
        finally
        {
            Marshal.FreeHGlobal(info); Marshal.FreeHGlobal(pData);
            if (pReg != IntPtr.Zero) Marshal.FreeHGlobal(pReg);
        }
    }

    // Reads a VCP feature. Returns the current value, or -1 when the monitor gave no valid answer.
    public static int GetVcp(IntPtr gpu, uint displayId, byte code, int attempts = 2)
    {
        if (!ready) return -1;
        var req = Ddc.Request(code);                                         // 51 82 01 code chk
        var body = new byte[] { req[1], req[2], req[3], req[4] };            // NVAPI sends the 0x51 as register address
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            if (DoI2C(I2CWrite, gpu, displayId, new byte[] { req[0] }, body) != 0) { Thread.Sleep(40); continue; }
            Thread.Sleep(45);
            var rd = new byte[11];                                           // 6E 88 02 result code type maxH maxL curH curL chk
            if (DoI2C(I2CRead, gpu, displayId, null, rd) != 0) { Thread.Sleep(40); continue; }
            int v = rd[0] == 0x6E ? Ddc.ParseReply(rd, rd.Length, code) : -1;
            if (v >= 0) return v;
            Thread.Sleep(40);
        }
        return -1;
    }
}
