using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using LanRemote.Shared;

namespace LanRemote.Agent.Audio;

/// <summary>
/// 采集器统一接口：上层只关心"能不能读包 + 什么格式"，不关心走的是端点回环还是进程回环。
/// </summary>
public interface IAudioCapture : IDisposable
{
    bool IsOpen { get; }
    string DeviceName { get; }
    int EndpointIndex { get; }
    int Channels { get; }
    int SampleRate { get; }
    int BitsPerSample { get; }
    bool IsFloat { get; }
    bool Open(string? preferredDeviceId, out string error);
    int CopyNextPacket(byte[] dst, out bool silence);
}

/// <summary>
/// Windows 进程回环采集（Process Loopback，Windows 10 2004 / build 19041 起）。
///
/// 和端点回环（<see cref="LoopbackCapture"/>）的区别，正是这个项目一直被吐槽的三件事的根因：
/// 1) 它在**端点音量/静音之前**取数——被控端把系统静音了，这里照样有波形，控制端不受影响；
/// 2) 它在**端点音效链（APO）之前**取数——不会被"夜间模式/空间音效/厂商音效"那串压中频抬低频，音色不闷；
/// 3) 它拿的是**进程原始声道布局**——系统"单声道音频"辅助功能只作用于渲染端点，这里左右声道完整保留。
///
/// 因此不需要虚拟声卡、不需要切默认输出端点、也不需要把采到的 PCM 再回放给本机：
/// 被控端本机的声音原本就由各应用自己放，我们只是"旁听"，不动任何系统状态。
///
/// 实现要点：ActivateAudioInterfaceAsync("VAD\\Process_Loopback")，激活参数指定"排除本进程树"，
/// 得到"除本进程外全系统混音"。这条虚拟设备不支持 GetMixFormat（E_NOTIMPL），必须自带格式：
/// 48kHz / 2ch / 32bit float——正好等于协议格式，无需重采样。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ProcessLoopbackCapture : IAudioCapture
{
    private const int AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    private const int AUDCLNT_SHAREMODE_SHARED = 0;
    private const int ACT_TYPE_PROCESS_LOOPBACK = 1;
    private const int MODE_EXCLUDE_TARGET_PROCESS_TREE = 1;
    private const int VT_BLOB = 65;
    private const int AUDCLNT_BUFFERFLAGS_SILENT = 0x2;

    private static readonly int Rate = AudioFormat.SampleRate;
    private static readonly int ChannelsUsed = AudioFormat.Channels;
    private const int Bits = 32;

    private IntPtr _formatPtr;
    private WasapiInterop.IAudioClient? _client;
    private WasapiInterop.IAudioCaptureClient? _capture;
    private object? _clientObject;
    private object? _captureObject;
    private bool _disposed;

    public bool IsOpen { get; private set; }
    public string DeviceName { get; private set; } = string.Empty;
    public int EndpointIndex => 0;
    public int Channels => ChannelsUsed;
    public int SampleRate => Rate;
    public int BitsPerSample => Bits;
    public bool IsFloat => true;

    /// <summary>当前系统是否支持进程回环；不支持时上层回退到端点回环。</summary>
    public static bool IsSupported()
    {
        try
        {
            return OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 开始采集"除本进程外的全部应用声音"。preferredDeviceId 这里没有意义（进程回环与端点无关），
    /// 保留参数只为和 <see cref="IAudioCapture"/> 对齐。
    /// </summary>
    public bool Open(string? preferredDeviceId, out string error)
    {
        error = string.Empty;
        if (!IsSupported())
        {
            error = "系统版本低于 Windows 10 2004，不支持进程回环";
            return false;
        }

        try
        {
            ProcessLoopbackNative.CoInitializeEx(IntPtr.Zero, 0 /* COINIT_MULTITHREADED */);

            var handler = new ProcessLoopbackActivationHandler();

            // AUDIOCLIENT_ACTIVATION_PARAMS { ActivationType; ProcessLoopbackParams{ uint ProcessId; int Mode } }
            IntPtr blob = Marshal.AllocHGlobal(12);
            Marshal.WriteInt32(blob, 0, ACT_TYPE_PROCESS_LOOPBACK);
            Marshal.WriteInt32(blob, 4, Environment.ProcessId);
            Marshal.WriteInt32(blob, 8, MODE_EXCLUDE_TARGET_PROCESS_TREE);

            // PROPVARIANT（x64 布局）：vt@0、blob.cbSize@8、blob.pBlobData@16，总 24 字节
            IntPtr prop = Marshal.AllocHGlobal(24);
            for (int i = 0; i < 24; i++) Marshal.WriteByte(prop, i, 0);
            Marshal.WriteInt16(prop, 0, VT_BLOB);
            Marshal.WriteInt32(prop, 8, 12);
            Marshal.WriteIntPtr(prop, 16, blob);

            var iid = WasapiInterop.IID_IAudioClient;
            int hr = ProcessLoopbackNative.ActivateAudioInterfaceAsync(
                "VAD\\Process_Loopback", ref iid, prop, handler, out _);
            if (hr != 0)
            {
                error = $"进程回环激活失败 0x{hr:X8}";
                return false;
            }

            if (!handler.Done.Task.Wait(4000))
            {
                error = "进程回环激活超时";
                return false;
            }

            var client = handler.Done.Task.Result;
            if (client == null)
            {
                error = "进程回环激活被拒绝（可能被安全软件或隐私策略拦截）";
                return false;
            }

            _clientObject = client;
            _client = client;
            _formatPtr = BuildFloatFormat();
            var sessionGuid = Guid.Empty;
            hr = client.Initialize(AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_LOOPBACK,
                2_000_000 /* 200ms */, 0, _formatPtr, ref sessionGuid);
            if (hr != 0)
            {
                error = $"进程回环初始化失败 0x{hr:X8}";
                return false;
            }

            var capIid = WasapiInterop.IID_IAudioCaptureClient;
            hr = client.GetService(ref capIid, out object capObj);
            if (hr != 0 || capObj is not WasapiInterop.IAudioCaptureClient cap)
            {
                error = $"进程回环采集服务失败 0x{hr:X8}";
                return false;
            }

            _captureObject = capObj;
            _capture = cap;
            hr = client.Start();
            if (hr != 0)
            {
                error = $"进程回环启动失败 0x{hr:X8}";
                return false;
            }

            DeviceName = "全部应用（进程回环，端点静音与音效链之前）";
            IsOpen = true;
            return true;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    private static IntPtr BuildFloatFormat()
    {
        // WAVEFORMATEXTENSIBLE：48kHz / 2ch / 32bit float，FL|FR
        int blockAlign = ChannelsUsed * Bits / 8;
        IntPtr fmt = Marshal.AllocHGlobal(40);
        for (int i = 0; i < 40; i++) Marshal.WriteByte(fmt, i, 0);
        Marshal.WriteInt16(fmt, 0, unchecked((short)0xFFFE));
        Marshal.WriteInt16(fmt, 2, (short)ChannelsUsed);
        Marshal.WriteInt32(fmt, 4, Rate);
        Marshal.WriteInt32(fmt, 8, Rate * blockAlign);
        Marshal.WriteInt16(fmt, 12, (short)blockAlign);
        Marshal.WriteInt16(fmt, 14, (short)Bits);
        Marshal.WriteInt16(fmt, 16, 22);
        Marshal.WriteInt16(fmt, 18, (short)Bits);
        Marshal.WriteInt32(fmt, 20, 0x3);
        var sub = new byte[] { 0x03, 0, 0, 0, 0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71 };
        Marshal.Copy(sub, 0, IntPtr.Add(fmt, 24), 16);
        return fmt;
    }

    public int CopyNextPacket(byte[] dst, out bool silence)
    {
        silence = false;
        var cap = _capture;
        if (cap == null || !IsOpen) return 0;

        int hr = cap.GetNextPacketSize(out int packetFrames);
        if (hr != 0 || packetFrames == 0) return 0;

        hr = cap.GetBuffer(out IntPtr ptr, out int frames, out int flags, out _, out _);
        if (hr != 0 || frames == 0) return 0;

        try
        {
            silence = (flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0;
            int blockAlign = ChannelsUsed * Bits / 8;
            int bytes = frames * blockAlign;
            if (bytes > dst.Length) bytes = dst.Length;
            if (bytes > 0) Marshal.Copy(ptr, dst, 0, bytes);
            return bytes;
        }
        finally
        {
            cap.ReleaseBuffer(frames);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _client?.Stop(); } catch { /* 退出路径忽略异常 */ }

        Release(ref _captureObject);
        Release(ref _clientObject);
        _capture = null;
        _client = null;

        if (_formatPtr != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_formatPtr);
            _formatPtr = IntPtr.Zero;
        }

        IsOpen = false;
    }

    private static void Release(ref object? com)
    {
        if (com != null && Marshal.IsComObject(com))
        {
            try { Marshal.ReleaseComObject(com); } catch { /* 忽略 */ }
        }

        com = null;
    }
}

/// <summary>进程回环专用 interop：只有激活入口和完成回调，音频接口复用 <see cref="WasapiInterop"/>。</summary>
[SupportedOSPlatform("windows")]
internal static class ProcessLoopbackNative
{
    [DllImport("Mmdevapi.dll", ExactSpelling = true)]
    public static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        ref Guid riid,
        IntPtr activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation operation);

    [DllImport("ole32.dll", ExactSpelling = true)]
    public static extern int CoInitializeEx(IntPtr reserved, int coInit);

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IActivateAudioInterfaceCompletionHandler
    {
        [PreserveSig] int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation);
    }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IActivateAudioInterfaceAsyncOperation
    {
        [PreserveSig] int GetActivateResult(out int activateResult,
            [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
    }
}

/// <summary>激活完成回调的托管实现；COM 回调线程完成时把接口交回给等待方。</summary>
[SupportedOSPlatform("windows")]
internal sealed class ProcessLoopbackActivationHandler : ProcessLoopbackNative.IActivateAudioInterfaceCompletionHandler
{
    public readonly TaskCompletionSource<WasapiInterop.IAudioClient?> Done = new();

    public int ActivateCompleted(ProcessLoopbackNative.IActivateAudioInterfaceAsyncOperation operation)
    {
        int hr = operation.GetActivateResult(out int result, out object iface);
        Done.TrySetResult(hr == 0 && result == 0 ? iface as WasapiInterop.IAudioClient : null);
        return 0;
    }
}