using System;
using System.Runtime.InteropServices;

// D3D9Ex 探针：只验证"哪种表面能建、哪种能锁"，不做任何写入，避免把进程搞崩。
internal static unsafe class Probe
{
    [StructLayout(LayoutKind.Sequential)]
    private struct PP
    {
        public uint W, H; public int Fmt; public uint Count;
        public int Ms; public uint Msq; public int Swap;
        public IntPtr Hwnd; public int Windowed; public int ZEn; public int ZFmt;
        public uint Flags; public uint Rate; public uint Interval;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LR { public int Pitch; public IntPtr Bits; }

    [DllImport("d3d9.dll")] private static extern int Direct3DCreate9Ex(uint ver, out IntPtr d3d);
    [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();

    private static IntPtr Slot(IntPtr o, int i) => ((IntPtr*)*(IntPtr*)o)[i];

    private static void TryTexture(string label, IntPtr dev, uint w, uint h, uint usage, int fmt, int pool)
    {
        var create = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, uint, int, int, IntPtr*, IntPtr, int>)Slot(dev, 23);
        IntPtr tex;
        int hr = create(dev, w, h, 1, usage, fmt, pool, &tex, IntPtr.Zero);
        Console.Write($"{label,-44} Create=0x{hr:X8}");
        if (hr != 0) { Console.WriteLine(); return; }

        var getSurf = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(tex, 18);
        IntPtr surf;
        int hr2 = getSurf(tex, 0, &surf);
        int hr3 = -1, pitch = -1;
        if (hr2 == 0)
        {
            var lockRect = (delegate* unmanaged[Stdcall]<IntPtr, LR*, IntPtr, uint, int>)Slot(surf, 12);
            LR lr;
            hr3 = lockRect(surf, &lr, IntPtr.Zero, 0);
            if (hr3 == 0)
            {
                pitch = lr.Pitch;
                var unlock = (delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(surf, 13);
                unlock(surf);
            }
        }
        Console.WriteLine($"  GetLevel=0x{hr2:X8}  Lock=0x{hr3:X8}  pitch={pitch}");
    }

    private static void TryOffscreen(string label, IntPtr dev, uint w, uint h, int fmt, int pool)
    {
        var create = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, int, int, IntPtr*, IntPtr, int>)Slot(dev, 34);
        IntPtr surf;
        int hr = create(dev, w, h, fmt, pool, &surf, IntPtr.Zero);
        Console.Write($"{label,-44} Create=0x{hr:X8}");
        if (hr == 0)
        {
            var lockRect = (delegate* unmanaged[Stdcall]<IntPtr, LR*, IntPtr, uint, int>)Slot(surf, 12);
            LR lr;
            int hr3 = lockRect(surf, &lr, IntPtr.Zero, 0);
            Console.WriteLine($"  Lock=0x{hr3:X8}  pitch={(hr3 == 0 ? lr.Pitch : -1)}");
            if (hr3 == 0) { var u = (delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(surf, 13); u(surf); }
        }
        else Console.WriteLine();
    }

    private static void Main()
    {
        Console.WriteLine($"WPF Tier={System.Windows.Media.RenderCapability.Tier >> 16}");
        int hr = Direct3DCreate9Ex(32, out IntPtr d3d);
        Console.WriteLine($"Direct3DCreate9Ex=0x{hr:X8}");

        var pp = new PP { W = 1, H = 1, Fmt = 0, Count = 1, Swap = 1, Hwnd = GetDesktopWindow(), Windowed = 1, Interval = 0x80000000 };
        var createDevice = (delegate* unmanaged[Stdcall]<IntPtr, uint, int, IntPtr, uint, PP*, IntPtr, IntPtr*, int>)Slot(d3d, 20);
        IntPtr dev;
        hr = createDevice(d3d, 0, 1, GetDesktopWindow(), 0x2 | 0x4 | 0x40, &pp, IntPtr.Zero, &dev);
        Console.WriteLine($"CreateDeviceEx=0x{hr:X8}\n");
        if (hr != 0) return;

        TryTexture("RT      3440x1440 A8R8G8B8 default", dev, 3440, 1440, 0x1, 21, 0);
        TryTexture("SYSMEM  3440x1440 A8R8G8B8", dev, 3440, 1440, 0, 21, 1);
        TryTexture("SYSMEM  1920x1080 A8R8G8B8", dev, 1920, 1080, 0, 21, 1);
        TryTexture("MANAGED 3440x1440 A8R8G8B8", dev, 3440, 1440, 0, 21, 2);
        TryTexture("DYNAMIC 3440x1440 A8R8G8B8 default", dev, 3440, 1440, 0x20000, 21, 0);
        TryOffscreen("OFFSCREEN 3440x1440 A8R8G8B8 SYSMEM", dev, 3440, 1440, 21, 1);
        TryOffscreen("OFFSCREEN 1920x1080 A8R8G8B8 SYSMEM", dev, 1920, 1080, 21, 1);

        var getCaps = (delegate* unmanaged[Stdcall]<IntPtr, uint, void*, int>)Slot(dev, 7);
        byte* caps = stackalloc byte[1024];
        hr = getCaps(dev, 0, caps);
        Console.WriteLine($"\nGetDeviceCaps=0x{hr:X8}");
    }
}