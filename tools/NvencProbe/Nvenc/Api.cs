using System.Runtime.InteropServices;

namespace NvencProbe.Nvenc;

/// <summary>NV_ENC_CREATE_BITSTREAM_BUFFER</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NvEncCreateBitstreamBuffer
{
    public uint version;
    public uint size;
    public uint memoryHeap;
    public uint reserved;
    public IntPtr bitstreamBuffer;
    public IntPtr bitstreamBufferPtr;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 58)] public uint[] reserved1;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 64)] public IntPtr[] reserved2;
}

/// <summary>
/// 加载 nvEncodeAPI64.dll 并填充函数表。所有 NVENC 调用经此类取到的委托发出。
/// </summary>
internal sealed class NvencApi
{
    private const string DllName = "nvEncodeAPI64.dll";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibrary(string lpFileName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(IntPtr hModule);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate NvStatus CreateInstanceDelegate(ref NvEncodeApiFunctionList functionList);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate NvStatus GetMaxSupportedVersionDelegate(out uint version);

    public IntPtr DllHandle { get; private set; }
    public NvEncodeApiFunctionList Functions;
    public uint MaxSupportedVersion { get; private set; }

    /// <summary>主函数签名：(encoder, params) -> status。</summary>
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate NvStatus Fn(IntPtr encoder, IntPtr param);

    /// <summary>NvEncOpenEncodeSessionEx：(params, encoder**) -> status。</summary>
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate NvStatus OpenExDelegate(IntPtr openParams, out IntPtr encoder);

    public static void FreeLibraryPublic(IntPtr h) => FreeLibrary(h);

    public static bool IsAvailable(out string error)
    {
        error = null;
        var h = LoadLibrary(DllName);
        if (h == IntPtr.Zero)
        {
            error = $"LoadLibrary({DllName}) 失败，Win32={Marshal.GetLastWin32Error()}";
            return false;
        }
        FreeLibrary(h);
        return true;
    }

    public NvStatus Load()
    {
        DllHandle = LoadLibrary(DllName);
        if (DllHandle == IntPtr.Zero)
            return NvStatus.InvalidPtr;

        var pCreate = GetProcAddress(DllHandle, "NvEncodeAPICreateInstance");
        if (pCreate == IntPtr.Zero)
            return NvStatus.Unimplemented;

        var create = Marshal.GetDelegateForFunctionPointer<CreateInstanceDelegate>(pCreate);

        var list = default(NvEncodeApiFunctionList);
        list.version = NvVersion.StructVer(2); // NV_ENCODE_API_FUNCTION_LIST_VER
        NvStatus st = create(ref list);
        if (st != NvStatus.Success)
            return st;
        Functions = list;

        var pMax = GetProcAddress(DllHandle, "NvEncodeAPIGetMaxSupportedVersion");
        if (pMax != IntPtr.Zero)
        {
            var maxVer = Marshal.GetDelegateForFunctionPointer<GetMaxSupportedVersionDelegate>(pMax);
            maxVer(out uint v);
            MaxSupportedVersion = v;
        }
        return NvStatus.Success;
    }

    public T GetFn<T>(IntPtr slot) where T : Delegate =>
        slot == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<T>(slot);

    /// <summary>取通用 Fn 委托（两参数、返回 NvStatus）。</summary>
    public Fn GetFn(IntPtr slot) => slot == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<Fn>(slot);
}
