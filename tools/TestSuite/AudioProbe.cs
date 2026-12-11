using System.Runtime.InteropServices;

namespace LanRemote.TestSuite;

/// <summary>测试侧独立读取系统静音状态（与被控端实现无关，避免自证）。</summary>
public static class AudioProbe
{
    private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");

    private enum EDataFlow { eRender = 0 }

    private enum ERole { eMultimedia = 1 }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(EDataFlow dataFlow, int stateMask, out IntPtr devices);
        int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice device);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        int Activate(ref Guid iid, uint clsCtx, IntPtr activationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object instance);
    }

    [ComImport]
    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        int RegisterControlChangeNotify(IntPtr notify);
        int UnregisterControlChangeNotify(IntPtr notify);
        int GetChannelCount(out uint count);
        int SetMasterVolumeLevel(float level, ref Guid context);
        int SetMasterVolumeLevelScalar(float level, ref Guid context);
        int GetMasterVolumeLevel(out float level);
        int GetMasterVolumeLevelScalar(out float level);
        int SetChannelVolumeLevel(uint channel, float level, ref Guid context);
        int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid context);
        int GetChannelVolumeLevel(uint channel, out float level);
        int GetChannelVolumeLevelScalar(uint channel, out float level);
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    private static IAudioEndpointVolume? Open(out string error)
    {
        error = string.Empty;
        object? enumeratorObject = null;
        IMMDevice? device = null;

        try
        {
            var type = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
            if (type == null)
            {
                error = "未注册 MMDeviceEnumerator";
                return null;
            }

            enumeratorObject = Activator.CreateInstance(type);
            var enumerator = (IMMDeviceEnumerator)enumeratorObject!;

            int hr = enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out device);
            if (hr != 0 || device == null)
            {
                error = $"找不到默认播放设备（0x{hr:X8}）";
                return null;
            }

            var iid = typeof(IAudioEndpointVolume).GUID;
            hr = device.Activate(ref iid, 23, IntPtr.Zero, out object instance);
            if (hr != 0 || instance is not IAudioEndpointVolume volume)
            {
                error = $"激活音量接口失败（0x{hr:X8}）";
                return null;
            }

            return volume;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
        finally
        {
            if (device != null) Marshal.ReleaseComObject(device);
            if (enumeratorObject != null && Marshal.IsComObject(enumeratorObject))
            {
                Marshal.ReleaseComObject(enumeratorObject);
            }
        }
    }

    public static bool TryGetMute(out bool mute)
    {
        mute = false;
        var volume = Open(out _);
        if (volume == null) return false;

        try
        {
            return volume.GetMute(out mute) == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            Marshal.ReleaseComObject(volume);
        }
    }

    public static bool SetMute(bool mute)
    {
        var volume = Open(out _);
        if (volume == null) return false;

        try
        {
            var context = Guid.Empty;
            return volume.SetMute(mute, ref context) == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            Marshal.ReleaseComObject(volume);
        }
    }
}