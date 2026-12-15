using System.Runtime.InteropServices;
using NvencProbe.D3D;
using NvencProbe.Nvenc;

namespace NvencProbe.Sources;

/// <summary>
/// 真实桌面来源：IDXGIOutput1::DuplicateOutput + AcquireNextFrame 拿到桌面纹理，
/// 直接把该 D3D11 纹理交给 NVENC（零拷贝路径）。
/// </summary>
internal sealed class DxgiSource : IFrameSource
{
    private int _w, _h;
    private IntPtr _device, _context, _adapter, _output, _output1, _dup;
    private IntPtr _currentResource, _currentTexture;
    private bool _frameAcquired;
    private NvBufferFormat _inputFormat = NvBufferFormat.Argb;

    public IntPtr Device => _device;
    public IntPtr DeviceContext => _context;
    public IntPtr Texture2D => _currentTexture;
    public NvBufferFormat InputFormat => _inputFormat;
    public int Width => _w;
    public int Height => _h;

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

        IntPtr vtbl = Marshal.ReadIntPtr(_adapter);
        var enumOutputs = Marshal.GetDelegateForFunctionPointer<EnumOutputsDelegate>(Marshal.ReadIntPtr(vtbl, 7 * IntPtr.Size));
        hr = enumOutputs(_adapter, 0, out _output);
        if (hr != 0) { error = $"EnumOutputs(0) 失败 HRESULT=0x{hr:X8}（无可用输出）"; return hr; }

        hr = QueryInterface(_output, in IidDxgiOutput1, out _output1);
        if (hr != 0) { error = $"QueryInterface(IDXGIOutput1) 失败 HRESULT=0x{hr:X8}"; return hr; }

        vtbl = Marshal.ReadIntPtr(_output1);
        var duplicate = Marshal.GetDelegateForFunctionPointer<DuplicateOutputDelegate>(Marshal.ReadIntPtr(vtbl, 22 * IntPtr.Size));
        hr = duplicate(_output1, _device, out _dup);
        if (hr != 0) { error = $"DuplicateOutput 失败 HRESULT=0x{hr:X8}（当前会话可能不支持桌面复制）"; return hr; }

        error = null;
        return 0;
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
