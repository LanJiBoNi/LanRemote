using System.Runtime.InteropServices;
using LanRemote.Shared;

namespace LanRemote.Agent.Audio;

/// <summary>
/// 虚拟音频路由：把系统默认输出临时切到虚拟音频设备，再从该设备做 loopback 采集。
///
/// 为什么必须这么做（MENGYAN 实测，别再绕别的路）：
/// 1. 物理端点被静音（IAudioEndpointVolume::SetMute）或主音量置 0 时，loopback 采集到的
///    数据是**纯 0**（rms=0）——静音发生在端点混音末端，软件层拿不到。想在"被控端静音"
///    时仍然把声音送到控制端，唯一不装驱动的办法是让音频根本不走物理端点。
/// 2. 把默认输出切到虚拟音频设备后，对**虚拟设备**做 loopback：未静音 rms=0.0885，
///    端点被静音后 rms=0.0888 —— 静音不影响虚拟设备的 loopback。虚拟设备没有物理扬声器，
///    本地本来就不出声，正好等价于"本地静音但声音照传"。
/// 3. 附带好处：虚拟设备不挂 MSAPO 音效链（Senary Audio 那串会压中频、抬低频，听起来发闷），
///    所以音色是干净的，控制端不需要做任何补偿均衡。
///
/// 会话结束必须恢复原默认端点（用户规则：退出时一切恢复原状）。
/// 环境变量 LANREMOTE_AUDIO_VIRTUAL=0 可整体关闭本机制，退回物理端点 loopback。
/// </summary>
internal sealed class VirtualAudioRouter : IDisposable
{
    private static readonly string[] NameKeywords =
    {
        "虚拟音频", "虚拟声卡", "Virtual Audio", "CABLE Input", "VoiceMeeter Input",
    };

    private readonly List<(int Role, string Id)> _saved = new();
    private object? _enumeratorObject;
    private bool _disposed;

    public bool Active { get; private set; }
    public string DeviceId { get; private set; } = string.Empty;
    public string DeviceName { get; private set; } = string.Empty;

    public static bool Enabled =>
        !string.Equals(Environment.GetEnvironmentVariable("LANREMOTE_AUDIO_VIRTUAL"), "0",
            StringComparison.Ordinal);

    public bool TryPrepare(out string error)
    {
        error = string.Empty;
        try
        {
            var type = Type.GetTypeFromCLSID(WasapiInterop.CLSID_MMDeviceEnumerator);
            if (type == null)
            {
                error = "系统未注册 MMDeviceEnumerator";
                return false;
            }

            _enumeratorObject = Activator.CreateInstance(type);
            var enumerator = (WasapiInterop.IMMDeviceEnumerator)_enumeratorObject!;

            int hr = enumerator.EnumAudioEndpoints(WasapiInterop.EDataFlow.eRender, 0x1,
                out WasapiInterop.IMMDeviceCollection? collection);
            if (hr != 0 || collection == null)
            {
                error = $"枚举渲染端点失败（0x{hr:X8}）";
                return false;
            }

            try
            {
                collection.GetCount(out int count);
                for (int i = 0; i < count; i++)
                {
                    if (collection.Item(i, out WasapiInterop.IMMDevice? device) != 0 || device == null) continue;
                    try
                    {
                        string name = WasapiInterop.FriendlyName(device);
                        if (string.IsNullOrEmpty(name)) continue;
                        if (!NameKeywords.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase))) continue;
                        if (device.GetId(out string id) != 0 || string.IsNullOrEmpty(id)) continue;

                        DeviceId = id;
                        DeviceName = name;
                        break;
                    }
                    finally
                    {
                        if (Marshal.IsComObject(device)) Marshal.ReleaseComObject(device);
                    }
                }
            }
            finally
            {
                if (Marshal.IsComObject(collection)) Marshal.ReleaseComObject(collection);
            }

            if (string.IsNullOrEmpty(DeviceId))
            {
                error = "未安装虚拟音频设备";
                return false;
            }

            // 记住三个 role 的当前默认端点，退出时逐个还原
            foreach (var role in new[]
                     {
                         WasapiInterop.ERole.eConsole, WasapiInterop.ERole.eMultimedia,
                         WasapiInterop.ERole.eCommunications,
                     })
            {
                if (enumerator.GetDefaultAudioEndpoint(WasapiInterop.EDataFlow.eRender, role,
                        out WasapiInterop.IMMDevice? current) != 0 || current == null)
                {
                    continue;
                }

                try
                {
                    if (current.GetId(out string currentId) == 0 && !string.IsNullOrEmpty(currentId))
                    {
                        _saved.Add(((int)role, currentId));
                    }
                }
                finally
                {
                    if (Marshal.IsComObject(current)) Marshal.ReleaseComObject(current);
                }
            }

            // 切默认端点。三个 role 都要切：多媒体播放走 eMultimedia，部分程序走 eConsole/通信。
            var policyType = Type.GetTypeFromCLSID(WasapiInterop.CLSID_PolicyConfigClient);
            if (policyType == null)
            {
                error = "系统未注册 PolicyConfigClient，无法切换默认输出";
                return false;
            }

            var policy = (WasapiInterop.IPolicyConfig)Activator.CreateInstance(policyType)!;
            var failures = new List<string>();
            foreach (var role in new[]
                     {
                         WasapiInterop.ERole.eConsole, WasapiInterop.ERole.eMultimedia,
                         WasapiInterop.ERole.eCommunications,
                     })
            {
                int setHr = policy.SetDefaultEndpoint(DeviceId, (int)role);
                if (setHr != 0) failures.Add($"{role} 0x{setHr:X8}");
            }

            Marshal.ReleaseComObject(policy);

            if (failures.Count > 0)
            {
                error = "切换默认输出失败：" + string.Join("; ", failures);
                Restore();
                return false;
            }

            Active = true;
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            Restore();
            return false;
        }
    }

    public void Restore()
    {
        if (_saved.Count == 0) return;
        try
        {
            var policyType = Type.GetTypeFromCLSID(WasapiInterop.CLSID_PolicyConfigClient);
            if (policyType == null) return;
            var policy = (WasapiInterop.IPolicyConfig)Activator.CreateInstance(policyType)!;
            foreach (var (role, id) in _saved)
            {
                // 尽量都还原；单条失败不影响其余 —— 但这是"退出恢复原状"的硬要求，失败要留日志。
                int hr = policy.SetDefaultEndpoint(id, role);
                if (hr != 0)
                {
                    Log.Warn($"音频：恢复默认端点 role={role} 失败（0x{hr:X8}）");
                }
            }

            Marshal.ReleaseComObject(policy);
        }
        catch (Exception ex)
        {
            Log.Warn($"音频：恢复默认端点异常：{ex.Message}");
        }
        finally
        {
            _saved.Clear();
            Active = false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            Restore();
        }
        finally
        {
            if (_enumeratorObject != null && Marshal.IsComObject(_enumeratorObject))
            {
                Marshal.ReleaseComObject(_enumeratorObject);
            }

            _enumeratorObject = null;
        }
    }
}