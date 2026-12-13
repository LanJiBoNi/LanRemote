using System.Runtime.InteropServices;

namespace LanRemote.Agent.SystemTools;

/// <summary>
/// 系统音量静音开关。走 CoreAudio（IAudioEndpointVolume），比模拟音量键更可靠：
/// 它能明确设置"静音 / 取消静音"，也能读回当前状态，方便控制端显示真实状态。
/// </summary>
public static class AudioControl
{
    private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");

    private enum EDataFlow
    {
        eRender = 0,
        eCapture = 1,
        eAll = 2,
    }

    private enum ERole
    {
        eConsole = 0,
        eMultimedia = 1,
        eCommunications = 2,
    }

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

    private static IAudioEndpointVolume? OpenEndpoint(out string error)
    {
        error = string.Empty;
        object? enumeratorObject = null;
        IMMDevice? device = null;

        try
        {
            var type = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
            if (type == null)
            {
                error = "系统未注册 MMDeviceEnumerator";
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
            hr = device.Activate(ref iid, 23 /* CLSCTX_ALL */, IntPtr.Zero, out object instance);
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

    public static bool SetMute(bool mute, out string detail)
    {
        var volume = OpenEndpoint(out string error);
        if (volume == null)
        {
            detail = error;
            return false;
        }

        try
        {
            var context = Guid.Empty;
            int hr = volume.SetMute(mute, ref context);
            if (hr != 0)
            {
                detail = $"SetMute 返回 0x{hr:X8}";
                return false;
            }

            detail = mute ? "系统已静音" : "系统已取消静音";
            return true;
        }
        catch (Exception ex)
        {
            detail = ex.Message;
            return false;
        }
        finally
        {
            Marshal.ReleaseComObject(volume);
        }
    }

    public static bool TryGetMute(out bool mute)
        => TryGetMuteAndVolume(out mute, out _);

    /// <summary>
    /// 一次读回"默认播放端点"的静音与主音量。被控端本地回放要靠它判断
    /// "用户是不是主动按了静音/把音量拖到 0"——是的话本地不出声，但采集照旧上行。
    /// </summary>
    public static bool TryGetMuteAndVolume(out bool mute, out float volumeScalar)
    {
        mute = false;
        volumeScalar = 1f;
        var volume = OpenEndpoint(out _);
        if (volume == null) return false;

        try
        {
            int hr = volume.GetMute(out mute);
            if (hr != 0) return false;
            int hr2 = volume.GetMasterVolumeLevelScalar(out volumeScalar);
            return hr2 == 0;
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