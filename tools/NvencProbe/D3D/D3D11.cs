using System.Runtime.InteropServices;

namespace NvencProbe.D3D;

/// <summary>DXGI_FORMAT 常用值（d3d11/dxgiformat.h）。</summary>
internal static class DxgiFormat
{
    public const uint B8G8R8A8Unorm = 87;
    public const uint Nv12 = 103;
    public const uint Ayuv = 100; // DXGI_FORMAT_AYUV
}

/// <summary>D3D11 纹理 2D 描述（对应 D3D11_TEXTURE2D_DESC）。</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct D3D11Texture2DDesc
{
    public uint Width;
    public uint Height;
    public uint MipLevels;
    public uint ArraySize;
    public uint Format;
    public uint SampleCount;
    public uint SampleQuality;
    public uint Usage;
    public uint BindFlags;
    public uint CpuAccessFlags;
    public uint MiscFlags;
}

[StructLayout(LayoutKind.Sequential)]
internal struct D3D11MappedSubresource
{
    public IntPtr PData;
    public uint RowPitch;
    public uint DepthPitch;
}

internal static class D3D11Native
{
    public const uint D3D11SdkVersion = 7;
    public const uint D3DDriverTypeHardware = 1; // D3D_DRIVER_TYPE_HARDWARE（UNKNOWN=0）
    public const uint D3D11CreateDeviceBgrabSupport = 0x20;

    public const uint UsageDefault = 0;
    public const uint UsageStaging = 3; // D3D11_USAGE_STAGING（DEFAULT=0, IMMUTABLE=1, DYNAMIC=2）

    public const uint BindShaderResource = 0x8;
    public const uint BindRenderTarget = 0x2;

    public const uint CpuAccessRead = 0x20000;
    public const uint CpuAccessWrite = 0x10000;

    [DllImport("d3d11.dll", CharSet = CharSet.Unicode)]
    private static extern int D3D11CreateDevice(
        IntPtr pAdapter, uint driverType, IntPtr software, uint flags,
        IntPtr pFeatureLevels, uint featureLevels, uint sdkVersion,
        out IntPtr ppDevice, out uint pFeatureLevel, out IntPtr ppImmediateContext);

    /// <summary>
    /// 创建默认 D3D11 设备与即时上下文（pAdapter=NULL，由运行时选择硬件 GPU）。
    /// 实测：在本机枚举到的 IDXGIAdapter 显式传入 D3D11CreateDevice 会返回 E_INVALIDARG，
    /// 而传 NULL 时运行时正确选中 NVIDIA GPU（Feature Level 11_0），故这里不做适配器枚举。
    /// </summary>
    public static int CreateDevice(out IntPtr device, out IntPtr context, out IntPtr adapter,
        out uint featureLevel, out string error)
    {
        device = IntPtr.Zero; context = IntPtr.Zero; adapter = IntPtr.Zero; featureLevel = 0;
        error = null;
        int hr = D3D11CreateDevice(IntPtr.Zero, D3DDriverTypeHardware, IntPtr.Zero,
            D3D11CreateDeviceBgrabSupport, IntPtr.Zero, 0, D3D11SdkVersion,
            out device, out featureLevel, out context);
        if (hr != 0) { error = $"D3D11CreateDevice 失败 HRESULT=0x{hr:X8}"; }
        return hr;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateTexture2DDelegate(IntPtr device, IntPtr desc, IntPtr initialData, out IntPtr texture);

    /// <summary>在设备上创建 2D 纹理。initialData 可为 Zero。</summary>
    public static int CreateTexture2D(IntPtr device, in D3D11Texture2DDesc desc, out IntPtr texture)
    {
        IntPtr vtbl = Marshal.ReadIntPtr(device);
        // ID3D11Device vtable：3 CreateBuffer，4 CreateTexture1D，5 CreateTexture2D。
        IntPtr fn = Marshal.ReadIntPtr(vtbl, 5 * IntPtr.Size);
        IntPtr block = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(D3D11Texture2DDesc)));
        try
        {
            Marshal.StructureToPtr(desc, block, false);
            var del = Marshal.GetDelegateForFunctionPointer<CreateTexture2DDelegate>(fn);
            return del(device, block, IntPtr.Zero, out texture);
        }
        finally { Marshal.FreeHGlobal(block); }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int MapDelegate(IntPtr ctx, IntPtr resource, uint subresource, uint mapType, uint mapFlags, out D3D11MappedSubresource mapped);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void UnmapDelegate(IntPtr ctx, IntPtr resource, uint subresource);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void CopyResourceDelegate(IntPtr ctx, IntPtr dst, IntPtr src);

    public const uint MapRead = 1;
    public const uint MapWrite = 2;          // D3D11_MAP_WRITE
    public const uint MapWriteDiscard = 4;    // D3D11_MAP_WRITE_DISCARD
    public const uint MapWriteNoOverwrite = 5;

    public static int Map(IntPtr context, IntPtr resource, uint mapType, out D3D11MappedSubresource mapped)
    {
        IntPtr vtbl = Marshal.ReadIntPtr(context);
        var del = Marshal.GetDelegateForFunctionPointer<MapDelegate>(Marshal.ReadIntPtr(vtbl, 14 * IntPtr.Size));
        return del(context, resource, 0, mapType, 0, out mapped);
    }

    public static void Unmap(IntPtr context, IntPtr resource)
    {
        IntPtr vtbl = Marshal.ReadIntPtr(context);
        var del = Marshal.GetDelegateForFunctionPointer<UnmapDelegate>(Marshal.ReadIntPtr(vtbl, 15 * IntPtr.Size));
        del(context, resource, 0);
    }

    public static void CopyResource(IntPtr context, IntPtr dst, IntPtr src)
    {
        IntPtr vtbl = Marshal.ReadIntPtr(context);
        var del = Marshal.GetDelegateForFunctionPointer<CopyResourceDelegate>(Marshal.ReadIntPtr(vtbl, 47 * IntPtr.Size));
        del(context, dst, src);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetTexture2DDescDelegate(IntPtr texture, IntPtr desc);

    /// <summary>读取 ID3D11Texture2D 描述（vtable 槽位 10）。</summary>
    public static int GetTexture2DDesc(IntPtr texture, out D3D11Texture2DDesc desc)
    {
        IntPtr vtbl = Marshal.ReadIntPtr(texture);
        IntPtr block = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(D3D11Texture2DDesc)));
        try
        {
            for (int z = 0; z < Marshal.SizeOf(typeof(D3D11Texture2DDesc)); z++) Marshal.WriteByte(block, z, 0);
            var del = Marshal.GetDelegateForFunctionPointer<GetTexture2DDescDelegate>(Marshal.ReadIntPtr(vtbl, 10 * IntPtr.Size));
            // GetDesc 在原生接口中返回 void，不能用返回值判断成败；直接读取已写入的描述。
            del(texture, block);
            desc = Marshal.PtrToStructure<D3D11Texture2DDesc>(block);
            return 0;
        }
        finally { Marshal.FreeHGlobal(block); }
    }
}
