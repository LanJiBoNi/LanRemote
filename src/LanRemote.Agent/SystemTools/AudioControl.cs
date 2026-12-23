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
        int OpenPropertyStore(uint stgmAccess, out IntPtr properties);
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    /// <summary>IAudioEndpointVolume 的默认端点唯一标识，用来发现"默认播放设备被切换"。</summary>
    public static bool TryGetDefaultEndpointId(out string endpointId)
    {
        endpointId = string.Empty;
        object? enumeratorObject = null;
        IMMDevice? device = null;
        try
        {
            var type = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
            if (type == null) return false;
            enumeratorObject = Activator.CreateInstance(type);
            var enumerator = (IMMDeviceEnumerator)enumeratorObject!;
            if (enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out device) != 0 || device == null)
                return false;
            if (device.GetId(out string? id) != 0 || string.IsNullOrEmpty(id)) return false;
            endpointId = id;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (device != null && Marshal.IsComObject(device)) Marshal.ReleaseComObject(device);
            if (enumeratorObject != null && Marshal.IsComObject(enumeratorObject)) Marshal.ReleaseComObject(enumeratorObject);
        }
    }

    [ComImport]
    [Guid("657804FA-D6AD-4496-8A60-352752AF4F89")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAudioEndpointVolumeCallback
    {
        void OnNotify(IntPtr notifyData);
    }

    /// <summary>传给 COM 的回调对象：CoreAudio 在端点静音/音量/设备变化时立即回调 OnNotify。</summary>
    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    public sealed class EndpointVolumeCallback : IAudioEndpointVolumeCallback
    {
        private readonly Action<bool, float> _handler;

        public EndpointVolumeCallback(Action<bool, float> handler)
        {
            _handler = handler;
        }

        public void OnNotify(IntPtr notifyData)
        {
            if (notifyData == IntPtr.Zero) return;
            try
            {
                // AUDIO_VOLUME_NOTIFICATION_DATA：GUID(16) 后是 BOOL bMuted（4 字节）、float fMasterVolume（4 字节）
                bool muted = Marshal.ReadInt32(notifyData, 16) != 0;
                float volume = BitConverter.Int32BitsToSingle(Marshal.ReadInt32(notifyData, 20));
                _handler(muted, volume);
            }
            catch
            {
                // 回调异常绝不能传回音频引擎
            }
        }
    }

    [ComImport]
    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        int RegisterControlChangeNotify(
            [MarshalAs(UnmanagedType.Interface)] IAudioEndpointVolumeCallback notify);
        int UnregisterControlChangeNotify(
            [MarshalAs(UnmanagedType.Interface)] IAudioEndpointVolumeCallback notify);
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

    /// <summary>
    /// 绑住一次默认播放端点的音量会话：RegisterControlChangeNotify 事件回调 + 直接读写静音/主音量。
    /// 静音锁靠它在"音量键取消静音"的同一瞬间把静音和主音量压回 0，不再等 25ms 轮询，
    /// 避免音量开到很大时漏出一小段声音。
    /// </summary>
    public sealed class EndpointVolumeSession : IDisposable
    {
        private IAudioEndpointVolume? _volume;
        private EndpointVolumeCallback? _callback;
        private bool _registered;

        public string EndpointId { get; private set; } = string.Empty;
        public bool IsOpen => _volume != null;

        public bool Open(Action<bool, float>? onChanged, out string error)
        {
            error = string.Empty;
            try
            {
                var volume = OpenEndpoint(out error, out string endpointId);
                if (volume == null) return false;
                EndpointId = endpointId;

                if (onChanged != null)
                {
                    var callback = new EndpointVolumeCallback(onChanged);
                    int hr = volume.RegisterControlChangeNotify(callback);
                    if (hr == 0)
                    {
                        _callback = callback;
                        _registered = true;
                    }
                    else
                    {
                        error = $"RegisterControlChangeNotify 返回 0x{hr:X8}";
                        // 事件回调注册失败不致命：调用方仍可用短间隔轮询兜底
                    }
                }

                _volume = volume;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Dispose();
                return false;
            }
        }

        public bool GetState(out bool muted, out float volumeScalar)
        {
            muted = false;
            volumeScalar = 1f;
            var volume = _volume;
            if (volume == null) return false;
            try
            {
                if (volume.GetMute(out muted) != 0) return false;
                if (volume.GetMasterVolumeLevelScalar(out volumeScalar) != 0) return false;
                return true;
            }
            catch
            {
                return false;
            }
        }

        public bool SetMute(bool mute)
        {
            var volume = _volume;
            if (volume == null) return false;
            try
            {
                var ctx = Guid.Empty;
                return volume.SetMute(mute, ref ctx) == 0;
            }
            catch
            {
                return false;
            }
        }

        public bool SetVolumeScalar(float scalar)
        {
            var volume = _volume;
            if (volume == null) return false;
            try
            {
                var ctx = Guid.Empty;
                return volume.SetMasterVolumeLevelScalar(Math.Clamp(scalar, 0f, 1f), ref ctx) == 0;
            }
            catch
            {
                return false;
            }
        }

        public void Dispose()
        {
            var volume = _volume;
            _volume = null;
            if (volume != null)
            {
                if (_registered && _callback != null)
                {
                    try { volume.UnregisterControlChangeNotify(_callback); } catch { }
                }

                try { Marshal.ReleaseComObject(volume); } catch { }
            }

            _registered = false;
            _callback = null;
        }
    }

    private static IAudioEndpointVolume? OpenEndpoint(out string error)
        => OpenEndpoint(out error, out _);

    private static IAudioEndpointVolume? OpenEndpoint(out string error, out string endpointId)
    {
        error = string.Empty;
        endpointId = string.Empty;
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

            if (device.GetId(out string? id) == 0 && !string.IsNullOrEmpty(id)) endpointId = id;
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
