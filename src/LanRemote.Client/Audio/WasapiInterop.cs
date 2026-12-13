using System.Runtime.InteropServices;

namespace LanRemote.Client.Audio;

/// <summary>
/// WASAPI / CoreAudio 手写 COM 互操作（不依赖 NAudio 等第三方包）。
/// 接口封套写法与本仓库既有 <see cref="SystemTools.AudioControl"/> 一致：
/// 枚举器返回设备直接走接口 out；跨接口激活走 <c>out object</c> + IUnknown 封送，
/// 再用 <c>is</c> 收窄。只声明本链路用到的 vtable 槽位，顺序必须与原生接口一致。
/// </summary>
internal static class WasapiInterop
{
    public static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    public static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    public static readonly Guid IID_IAudioRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");

    public const int AUDCLNT_SHAREMODE_SHARED = 0;
    public const int AUDCLNT_BUFFERFLAGS_SILENT = 0x1;

    public const ushort WAVE_FORMAT_PCM = 1;
    public const ushort WAVE_FORMAT_IEEE_FLOAT = 3;
    public const ushort WAVE_FORMAT_EXTENSIBLE = 0xFFFE;

    public static readonly Guid SUBFORMAT_PCM = new("00000001-0000-0010-8000-00AA00389B71");
    public static readonly Guid SUBFORMAT_IEEE_FLOAT = new("00000003-0000-0010-8000-00AA00389B71");

    /// <summary>PKEY_Device_FriendlyName：端点显示名，日志里一眼看出播到了哪个设备。</summary>
    public static readonly PROPERTYKEY PKEY_Device_FriendlyName = new()
    {
        fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        pid = 14,
    };

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT pvar);

    /// <summary>读端点友好名；失败返回 null。</summary>
    public static string? FriendlyName(IMMDevice? device)
    {
        if (device == null) return null;

        IPropertyStore? store = null;
        try
        {
            if (device.OpenPropertyStore(0 /* STGM_READ */, out store) != 0 || store == null) return null;

            var key = PKEY_Device_FriendlyName;
            if (store.GetValue(ref key, out PROPVARIANT value) != 0) return null;

            try
            {
                return value.pointerValue == IntPtr.Zero ? null : Marshal.PtrToStringUni(value.pointerValue);
            }
            finally
            {
                PropVariantClear(ref value);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            if (store != null && Marshal.IsComObject(store)) Marshal.ReleaseComObject(store);
        }
    }

    /// <summary>读端点 ID；失败返回 null。</summary>
    public static string? DeviceId(IMMDevice? device)
    {
        if (device == null) return null;

        try
        {
            if (device.GetId(out IntPtr id) != 0 || id == IntPtr.Zero) return null;

            try
            {
                return Marshal.PtrToStringUni(id);
            }
            finally
            {
                Marshal.FreeCoTaskMem(id);
            }
        }
        catch
        {
            return null;
        }
    }

    internal enum EDataFlow
    {
        eRender = 0,
        eCapture = 1,
        eAll = 2,
    }

    internal enum ERole
    {
        eConsole = 0,
        eMultimedia = 1,
        eCommunications = 2,
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [ComImport]
    [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int Item(int index, out IMMDevice device);
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(EDataFlow dataFlow, uint stateMask, out IMMDeviceCollection collection);
        [PreserveSig] int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice device);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, uint clsCtx, IntPtr activationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object instance);

        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
        [PreserveSig] int GetId(out IntPtr id);
        [PreserveSig] int GetState(out int state);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PROPERTYKEY
    {
        public Guid fmtid;
        public int pid;
    }

    [StructLayout(LayoutKind.Explicit)]
    internal struct PROPVARIANT
    {
        [FieldOffset(0)] public short vt;
        [FieldOffset(8)] public IntPtr pointerValue;
    }

    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPropertyStore
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetAt(int index, out PROPERTYKEY key);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT value);
    }

    [ComImport]
    [Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, int streamFlags, long hnsBufferDuration, long hnsPeriod,
            IntPtr format, ref Guid sessionGuid);
        [PreserveSig] int GetBufferSize(out int numFrames);
        [PreserveSig] int GetStreamLatency(out long hnsLatency);
        [PreserveSig] int GetCurrentPadding(out int paddingFrames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long hnsDefault, out long hnsMinimum);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig]
        int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
    }

    [ComImport]
    [Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioRenderClient
    {
        [PreserveSig] int GetBuffer(int numFramesRequested, out IntPtr dataPointer);
        [PreserveSig] int ReleaseBuffer(int numFramesWritten, int flags);
    }
}
