using System.Runtime.InteropServices;
using NvencProbe.D3D;
using NvencProbe.Nvenc;

namespace NvencProbe.Sources;

/// <summary>
/// 真实桌面来源：IDXGIOutput1::DuplicateOutput + AcquireNextFrame 拿到桌面纹理，
/// 直接把该 D3D11 纹理交给 NVENC（零拷贝路径）。
///
/// 【2026-12-15 修复 output 选择】
/// 原实现 EnumOutputs(adapter, 0) 把 output 序号硬编码成 0。本机装有 5 个虚拟显示驱动
/// （OrayIdd / MuMu / GameViewer / Virtual Display ×2），IddCx 虚拟屏会作为「宿主 adapter
/// 的额外 output」插进 EnumOutputs 序列，序号 0 未必是物理内屏。ddagrab 侧同一类问题的
/// 表现就是 output_idx=1 斜切条纹 / Generic error。
///
/// 实测（RTX 3060 Laptop / 驱动 610.74）：承载 D3D11 设备的 adapter 是
/// "NVIDIA GeForce RTX 3060 Laptop GPU"（VendorId=0x10DE），其 EnumOutputs 只有 1 个，
/// 即 \\.\DISPLAY1、attached=1、物理 2560x1600 —— 也就是说本机「序号 0 恰好就是内屏」纯属运气。
/// 修法：枚举全部 output、打印诊断表、按 DeviceName 匹配物理屏，不再用序号猜。
///
/// 注意：不要把 System.Windows.Forms.Screen 的 1280x800 当成「分辨率塌了」——
/// 那是 2560x1600 在 200% DPI 缩放下的逻辑尺寸，物理分辨率仍由 DXGI_OUTPUT_DESC 为准。
/// </summary>
internal sealed class DxgiSource : IFrameSource
{
    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    /// <summary>DXGI_ADAPTER_DESC（IDXGIAdapter::GetDesc）。</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiAdapterDesc
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public long AdapterLuid;
    }

    /// <summary>DXGI_OUTPUT_DESC。</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiOutputDesc
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        public DxgiRect DesktopCoordinates;
        public int AttachedToDesktop;
        public uint Rotation;
        public IntPtr Monitor;
    }

    private int _w, _h;
    private IntPtr _device, _context, _adapter, _output, _output1, _dup;
    private IntPtr _currentResource, _currentTexture;
    private bool _frameAcquired;
    private NvBufferFormat _inputFormat = NvBufferFormat.Argb;
    private string _chosenOutputName = "(未选)";
    private int _chosenOutputIndex = -1;

    public IntPtr Device => _device;
    public IntPtr DeviceContext => _context;
    public IntPtr Texture2D => _currentTexture;
    public NvBufferFormat InputFormat => _inputFormat;
    public int Width => _w;
    public int Height => _h;

    /// <summary>实际选中的 output（诊断用）。</summary>
    public string ChosenOutputName => _chosenOutputName;
    public int ChosenOutputIndex => _chosenOutputIndex;

    public DxgiSource(int w, int h)
    {
        _w = w; _h = h;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumOutputsDelegate(IntPtr adapter, uint index, out IntPtr output);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetAdapterDelegate(IntPtr dxgiDevice, out IntPtr adapter);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DuplicateOutputDelegate(IntPtr output1, IntPtr device, out IntPtr duplication);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int AcquireNextFrameDelegate(IntPtr dup, uint timeoutMs, IntPtr frameInfo, out IntPtr resource);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ReleaseFrameDelegate(IntPtr dup);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetOutputDescDelegate(IntPtr output, IntPtr desc);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetAdapterDescDelegate(IntPtr adapter, IntPtr desc);

    private static readonly Guid IidDxgiDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid IidDxgiOutput1 = new("00cddea8-939b-4b83-a340-a685226666cc");
    private static readonly Guid IidTexture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    private const int DxgiErrWaitTimeout = unchecked((int)0x887A0027);

    public int Create(out string error)
    {
        int hr = D3D11Native.CreateDevice(out _device, out _context, out _adapter, out uint fl, out error);
        if (hr != 0) return hr;

        // 经 IDXGIDevice::GetAdapter 从设备取适配器（设备创建时未显式传入适配器）。
        hr = QueryInterface(_device, in IidDxgiDevice, out IntPtr dxgiDevice);
        if (hr != 0) { error = $"QueryInterface(IDXGIDevice) 失败 HRESULT=0x{hr:X8}"; return hr; }
        try
        {
            IntPtr dxgiVtbl = Marshal.ReadIntPtr(dxgiDevice);
            var getAdapter = Marshal.GetDelegateForFunctionPointer<GetAdapterDelegate>(Marshal.ReadIntPtr(dxgiVtbl, 7 * IntPtr.Size));
            hr = getAdapter(dxgiDevice, out _adapter);
            if (hr != 0) { error = $"IDXGIDevice::GetAdapter 失败 HRESULT=0x{hr:X8}"; return hr; }
        }
        finally { Marshal.Release(dxgiDevice); }

        // 打印承载设备的 adapter，确认零拷贝确实落在 NVIDIA 上（而不是虚拟屏/核显）。
        if (TryGetAdapterDesc(_adapter, out var adesc))
        {
            Console.WriteLine($"[INFO] 编码设备所在适配器: \"{adesc.Description}\" " +
                              $"VendorId=0x{adesc.VendorId:X4} DeviceId=0x{adesc.DeviceId:X4} " +
                              $"LUID=0x{adesc.AdapterLuid:X16} 专用显存={adesc.DedicatedVideoMemory.ToUInt64() / (1024 * 1024)}MiB");
            if (adesc.VendorId != 0x10DE)
            {
                Console.WriteLine($"[WARN] 设备适配器 VendorId=0x{adesc.VendorId:X4} 不是 NVIDIA(0x10DE)，" +
                                  $"NVENC 大概率无法零拷贝");
            }
        }

        // 枚举全部 output 并打印诊断表——虚拟屏占位在这里一眼可见。
        string want = Environment.GetEnvironmentVariable("PROBE_OUTPUT");
        bool explicitWant = !string.IsNullOrWhiteSpace(want);
        if (!explicitWant) want = @"\\.\DISPLAY1";

        // IDXGIAdapter：IUnknown(0..2) + IDXGIObject(3..6) → EnumOutputs 在槽 7、GetDesc 在槽 8。
        IntPtr adapterVtbl = Marshal.ReadIntPtr(_adapter);
        var enumOutputs = Marshal.GetDelegateForFunctionPointer<EnumOutputsDelegate>(
            Marshal.ReadIntPtr(adapterVtbl, 7 * IntPtr.Size));

        IntPtr chosen = IntPtr.Zero;
        int chosenIdx = -1;
        string chosenName = null;
        int total = 0;

        Console.WriteLine($"[INFO] 枚举 adapter 的全部 output（目标 {want}{(explicitWant ? "，由 PROBE_OUTPUT 指定" : "，默认")}）:");
        for (uint i = 0; ; i++)
        {
            hr = enumOutputs(_adapter, i, out IntPtr probe);
            if (hr != 0)
            {
                if (i == 0) { error = $"EnumOutputs(0) 失败 HRESULT=0x{hr:X8}（该 adapter 无可用输出）"; return hr; }
                break; // 正常结束：没有更多 output
            }
            total++;
            var odesc = GetOutputDesc(probe);
            int ow = odesc.DesktopCoordinates.Right - odesc.DesktopCoordinates.Left;
            int oh = odesc.DesktopCoordinates.Bottom - odesc.DesktopCoordinates.Top;
            Console.WriteLine($"[OUTPUT] idx={i} name={odesc.DeviceName ?? "(null)"} " +
                              $"attached={odesc.AttachedToDesktop} rotation={odesc.Rotation} " +
                              $"coords=({odesc.DesktopCoordinates.Left},{odesc.DesktopCoordinates.Top}) " +
                              $"size={ow}x{oh}");

            if (chosen == IntPtr.Zero && string.Equals(odesc.DeviceName, want, StringComparison.OrdinalIgnoreCase))
            {
                chosen = probe;
                chosenIdx = (int)i;
                chosenName = odesc.DeviceName;
            }
            else
            {
                Marshal.Release(probe);
            }
        }

        if (chosen == IntPtr.Zero)
        {
            // 显式指定却没匹配上：不静默回落，直接报错，避免又测到假数据。
            error = $"未找到 DeviceName={want} 的 output（该 adapter 共 {total} 个 output，见上方 [OUTPUT] 表）。" +
                    $"如物理屏不在本 adapter 上，请用 PROBE_OUTPUT 指定正确的 DeviceName。";
            return unchecked((int)0x887A0004); // DXGI_ERROR_UNSUPPORTED
        }

        _output = chosen;
        _chosenOutputIndex = chosenIdx;
        _chosenOutputName = chosenName;
        Console.WriteLine($"[INFO] 选中 output idx={chosenIdx} name={chosenName}（共 {total} 个 output）");

        hr = QueryInterface(_output, in IidDxgiOutput1, out _output1);
        if (hr != 0) { error = $"QueryInterface(IDXGIOutput1) 失败 HRESULT=0x{hr:X8}"; return hr; }

        IntPtr vtbl = Marshal.ReadIntPtr(_output1);
        var duplicate = Marshal.GetDelegateForFunctionPointer<DuplicateOutputDelegate>(Marshal.ReadIntPtr(vtbl, 22 * IntPtr.Size));
        hr = duplicate(_output1, _device, out _dup);
        if (hr != 0) { error = $"DuplicateOutput 失败 HRESULT=0x{hr:X8}（当前会话可能不支持桌面复制，或被其它进程占用）"; return hr; }

        error = null;
        return 0;
    }

    private static bool TryGetAdapterDesc(IntPtr adapter, out DxgiAdapterDesc desc)
    {
        desc = default;
        if (adapter == IntPtr.Zero) return false;
        IntPtr vtbl = Marshal.ReadIntPtr(adapter);
        var getDesc = Marshal.GetDelegateForFunctionPointer<GetAdapterDescDelegate>(Marshal.ReadIntPtr(vtbl, 8 * IntPtr.Size));
        int size = Marshal.SizeOf(typeof(DxgiAdapterDesc));
        IntPtr block = Marshal.AllocHGlobal(size);
        try
        {
            for (int z = 0; z < size; z++) Marshal.WriteByte(block, z, 0);
            int hr = getDesc(adapter, block);
            if (hr != 0) return false;
            desc = Marshal.PtrToStructure<DxgiAdapterDesc>(block);
            return true;
        }
        finally { Marshal.FreeHGlobal(block); }
    }

    private static DxgiOutputDesc GetOutputDesc(IntPtr output)
    {
        IntPtr vtbl = Marshal.ReadIntPtr(output);
        // IDXGIOutput：IUnknown(0..2) + IDXGIObject(3..6) → GetDesc 在槽 7。
        var getDesc = Marshal.GetDelegateForFunctionPointer<GetOutputDescDelegate>(Marshal.ReadIntPtr(vtbl, 7 * IntPtr.Size));
        int size = Marshal.SizeOf(typeof(DxgiOutputDesc));
        IntPtr block = Marshal.AllocHGlobal(size);
        try
        {
            for (int z = 0; z < size; z++) Marshal.WriteByte(block, z, 0);
            int hr = getDesc(output, block);
            if (hr != 0) return default;
            return Marshal.PtrToStructure<DxgiOutputDesc>(block);
        }
        finally { Marshal.FreeHGlobal(block); }
    }

    public bool NextFrame(uint frameIdx, out string error)
    {
        error = null;
        ReleaseCurrent();

        IntPtr vtbl = Marshal.ReadIntPtr(_dup);
        var acquire = Marshal.GetDelegateForFunctionPointer<AcquireNextFrameDelegate>(Marshal.ReadIntPtr(vtbl, 8 * IntPtr.Size));

        IntPtr frameInfo = Marshal.AllocHGlobal(64);
        try
        {
            for (int z = 0; z < 64; z++) Marshal.WriteByte(frameInfo, z, 0);
            int hr = acquire(_dup, 500, frameInfo, out _currentResource);
            if (hr == DxgiErrWaitTimeout)
            {
                error = "WAIT_TIMEOUT：桌面暂无新帧";
                return false;
            }
            if (hr != 0) { error = $"AcquireNextFrame 失败 HRESULT=0x{hr:X8}"; return false; }
            _frameAcquired = true;

            hr = QueryInterface(_currentResource, in IidTexture2D, out _currentTexture);
            if (hr != 0) { error = $"资源 QI(ID3D11Texture2D) 失败 HRESULT=0x{hr:X8}"; return false; }
            D3D11Native.GetTexture2DDesc(_currentTexture, out var tdesc);
            _w = (int)tdesc.Width;
            _h = (int)tdesc.Height;
            // DXGI B8G8R8A8_UNORM(87) 内存序 B/G/R/A 与 NVENC ARGB(0x01000000) 一致；NV12(103) 直接对应。
            switch (tdesc.Format)
            {
                case DxgiFormat.B8G8R8A8Unorm: _inputFormat = NvBufferFormat.Argb; break;
                case DxgiFormat.Nv12: _inputFormat = NvBufferFormat.Nv12; break;
                default:
                    error = $"桌面纹理格式 0x{tdesc.Format:X} 暂未支持（预期 B8G8R8A8/NV12）";
                    return false;
            }
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(frameInfo);
        }
    }

    private void ReleaseCurrent()
    {
        if (_currentTexture != IntPtr.Zero) { Marshal.Release(_currentTexture); _currentTexture = IntPtr.Zero; }
        if (_frameAcquired)
        {
            if (_dup != IntPtr.Zero)
            {
                IntPtr vtbl = Marshal.ReadIntPtr(_dup);
                var release = Marshal.GetDelegateForFunctionPointer<ReleaseFrameDelegate>(Marshal.ReadIntPtr(vtbl, 14 * IntPtr.Size));
                release(_dup);
            }
            _frameAcquired = false;
        }
        if (_currentResource != IntPtr.Zero) { Marshal.Release(_currentResource); _currentResource = IntPtr.Zero; }
    }

    private static int QueryInterface(IntPtr comObj, in Guid riid, out IntPtr ppv)
    {
        IntPtr vtbl = Marshal.ReadIntPtr(comObj);
        var qi = Marshal.GetDelegateForFunctionPointer<QueryInterfaceDelegate>(Marshal.ReadIntPtr(vtbl, 0));
        return qi(comObj, in riid, out ppv);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QueryInterfaceDelegate(IntPtr comObj, in Guid riid, out IntPtr ppv);

    public void Dispose()
    {
        ReleaseCurrent();
        if (_dup != IntPtr.Zero) Marshal.Release(_dup);
        if (_output1 != IntPtr.Zero) Marshal.Release(_output1);
        if (_output != IntPtr.Zero) Marshal.Release(_output);
        if (_adapter != IntPtr.Zero) Marshal.Release(_adapter);
        if (_context != IntPtr.Zero) Marshal.Release(_context);
        if (_device != IntPtr.Zero) Marshal.Release(_device);
    }
}
