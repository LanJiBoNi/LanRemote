using System.Runtime.InteropServices;
using LanRemote.Shared;

namespace LanRemote.Agent.Audio;

/// <summary>
/// WASAPI loopback 采集默认渲染设备正在播放的声音。
/// shared 模式 + AUDCLNT_STREAMFLAGS_LOOPBACK，不装虚拟声卡；拿到的是设备混合格式，
/// 由上层重采样到 48kHz/16bit/2ch。枚举所有活动渲染端点，跳过混合格式被引擎拒绝的
/// 虚拟/独占型端点（个别驱动在默认端点上 GetMixFormat 返回 UNSUPPORTED_FORMAT）。
/// </summary>
public sealed class LoopbackCapture : IAudioCapture
{
    private const uint DEVICE_STATE_ACTIVE = 0x1;

    private object? _enumeratorObject;
    private object? _collectionObject;
    private WasapiInterop.IMMDevice? _device;
    private WasapiInterop.IAudioClient? _client;
    private WasapiInterop.IAudioCaptureClient? _capture;
    private IntPtr _mixFormatPtr;
    private WasapiInterop.WAVEFORMATEX _format;
    private bool _isFloat;
    private bool _disposed;

    public bool IsOpen { get; private set; }
    /// <summary>实际采集到的端点友好名（"扬声器 (Realtek…)"）；读不到就是空串。</summary>
    public string DeviceName { get; private set; } = string.Empty;
    /// <summary>赢家端点在候选表里的下标；0 表示命中默认端点。</summary>
    public int EndpointIndex { get; private set; } = -1;
    public int Channels => _format.nChannels;
    public int SampleRate => (int)_format.nSamplesPerSec;
    public int BitsPerSample => _format.wBitsPerSample;
    public bool IsFloat => _isFloat;
    public int BlockAlign => _format.nBlockAlign;

    public bool Open(out string error) => Open(null, out error);

    /// <summary>
    /// 打开 loopback 采集。<paramref name="preferredDeviceId"/> 非空时优先采该端点
    /// （虚拟音频路由把默认输出切过去之后，按 id 精确指定，别被"默认端点"的枚举顺序带偏）。
    /// </summary>
    public bool Open(string? preferredDeviceId, out string error)
    {
        error = string.Empty;
        object? enumeratorObject = null;
        object? collectionObject = null;
        WasapiInterop.IMMDevice? winnerDevice = null;
        WasapiInterop.IAudioClient? winnerClient = null;
        WasapiInterop.IAudioCaptureClient? winnerCapture = null;
        var failures = new List<string>();

        try
        {
            var type = Type.GetTypeFromCLSID(WasapiInterop.CLSID_MMDeviceEnumerator);
            if (type == null)
            {
                error = "系统未注册 MMDeviceEnumerator";
                return false;
            }

            enumeratorObject = Activator.CreateInstance(type);
            var enumerator = (WasapiInterop.IMMDeviceEnumerator)enumeratorObject!;

            int hr = enumerator.EnumAudioEndpoints(
                WasapiInterop.EDataFlow.eRender, DEVICE_STATE_ACTIVE,
                out WasapiInterop.IMMDeviceCollection? collection);
            if (hr != 0 || collection == null)
            {
                error = $"枚举渲染端点失败（0x{hr:X8}）";
                return false;
            }

            collectionObject = collection;
            collection.GetCount(out int count);

            // 候选顺序：默认多媒体渲染端点排第一，然后才是枚举出来的其余端点。
            // 这台被控机上装了一堆虚拟显示器/虚拟声卡（OrayIddDriver、MuMu、GameViewer…），
            // 按枚举顺序"第一个能开的"经常不是用户真正在听的那个，于是出现
            // "采集时长正常、发包正常，但抓的是静音虚拟端点"——控制端听起来就是没声音。
            var candidates = new List<WasapiInterop.IMMDevice>();
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 指定端点排最前：虚拟音频模式下默认输出已经切过去，这里按 id 精确锁定，
            // 避免"默认端点"取到的是另一个牌子的虚拟设备（这台机器上装了不止一个）。
            if (!string.IsNullOrEmpty(preferredDeviceId))
            {
                if (enumerator.GetDevice(preferredDeviceId!, out WasapiInterop.IMMDevice? wanted) == 0 && wanted != null)
                {
                    candidates.Add(wanted);
                    seenIds.Add(preferredDeviceId!);
                }
            }

            try
            {
                if (enumerator.GetDefaultAudioEndpoint(WasapiInterop.EDataFlow.eRender,
                        WasapiInterop.ERole.eMultimedia, out WasapiInterop.IMMDevice? def) == 0 && def != null)
                {
                    candidates.Add(def);
                    if (def.GetId(out string defId) == 0 && defId != null) seenIds.Add(defId);
                }
            }
            catch
            {
                // 取默认端点失败就退回纯枚举顺序，不影响后续逻辑
            }

            for (int i = 0; i < count; i++)
            {
                if (collection.Item(i, out WasapiInterop.IMMDevice? listed) != 0 || listed == null) continue;
                bool duplicate = false;
                try
                {
                    if (listed.GetId(out string listedId) == 0 && listedId != null && !seenIds.Add(listedId))
                    {
                        duplicate = true;
                    }
                }
                catch
                {
                    // 读不到 id 就当不重复
                }

                if (duplicate)
                {
                    var dup = listed;
                    ReleaseCom(ref dup);
                    continue;
                }

                candidates.Add(listed);
            }

            for (int i = 0; i < candidates.Count; i++)
            {
                WasapiInterop.IMMDevice? device = null;
                WasapiInterop.IAudioClient? client = null;
                WasapiInterop.IAudioCaptureClient? capture = null;
                IntPtr mixPtr = IntPtr.Zero;

                try
                {
                    device = candidates[i];
                    if (device == null) continue;

                    var iidClient = WasapiInterop.IID_IAudioClient;
                    hr = device.Activate(ref iidClient, 23 /* CLSCTX_ALL */, IntPtr.Zero,
                        out object clientInstance);
                    if (hr != 0 || clientInstance is not WasapiInterop.IAudioClient activatedClient)
                    {
                        failures.Add($"端点 {i} 激活 0x{hr:X8}");
                        continue;
                    }

                    client = activatedClient;
                    hr = client.GetMixFormat(out mixPtr);
                    if (hr != 0 || mixPtr == IntPtr.Zero)
                    {
                        failures.Add($"端点 {i} mix 0x{hr:X8}");
                        if (mixPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(mixPtr);
                        continue;
                    }

                    long bufferHns = 100 * 10_000;
                    var sessionGuid = Guid.Empty;
                    hr = client.Initialize(WasapiInterop.AUDCLNT_SHAREMODE_SHARED,
                        WasapiInterop.AUDCLNT_STREAMFLAGS_LOOPBACK, bufferHns, 0,
                        mixPtr, ref sessionGuid);
                    if (hr != 0)
                    {
                        failures.Add($"端点 {i} 初始化 0x{hr:X8}");
                        Marshal.FreeCoTaskMem(mixPtr);
                        continue;
                    }

                    var iidCapture = WasapiInterop.IID_IAudioCaptureClient;
                    hr = client.GetService(ref iidCapture, out object captureInstance);
                    if (hr != 0 || captureInstance is not WasapiInterop.IAudioCaptureClient activatedCapture)
                    {
                        failures.Add($"端点 {i} 采集服务 0x{hr:X8}");
                        continue;
                    }

                    capture = activatedCapture;
                    hr = client.Start();
                    if (hr != 0)
                    {
                        failures.Add($"端点 {i} 启动 0x{hr:X8}");
                        continue;
                    }

                    winnerDevice = device;
                    winnerClient = client;
                    winnerCapture = capture;
                    _mixFormatPtr = mixPtr;
                    _format = Marshal.PtrToStructure<WasapiInterop.WAVEFORMATEX>(mixPtr);
                    _isFloat = DetectFloat(mixPtr, _format.wFormatTag);
                    break;
                }
                catch (Exception ex)
                {
                    failures.Add($"端点 {i} 异常：{ex.Message}");
                    ReleaseCom(ref capture);
                    ReleaseCom(ref client);
                    ReleaseCom(ref device);
                    if (mixPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(mixPtr);
                }
            }

            if (winnerClient == null)
            {
                error = failures.Count > 0 ? string.Join("; ", failures) : "无活动渲染端点";
                return false;
            }

            _enumeratorObject = enumeratorObject;
            _collectionObject = collectionObject;
            _device = winnerDevice;
            _client = winnerClient;
            _capture = winnerCapture;
            DeviceName = WasapiInterop.FriendlyName(winnerDevice);
            EndpointIndex = Array.IndexOf(candidates.ToArray(), winnerDevice);

            // 没选中的候选设备要放掉引用，别把它们钉住到整场会话结束
            foreach (var candidate in candidates)
            {
                if (ReferenceEquals(candidate, winnerDevice)) continue;
                var loser = candidate;
                ReleaseCom(ref loser);
            }

            IsOpen = true;
            return true;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            ReleaseCom(ref winnerCapture);
            ReleaseCom(ref winnerClient);
            ReleaseCom(ref winnerDevice);
            if (enumeratorObject != null && Marshal.IsComObject(enumeratorObject))
            {
                Marshal.ReleaseComObject(enumeratorObject);
            }

            return false;
        }
    }

    private static bool DetectFloat(IntPtr formatPtr, ushort tag)
    {
        if (tag == WasapiInterop.WAVE_FORMAT_IEEE_FLOAT) return true;
        if (tag != WasapiInterop.WAVE_FORMAT_EXTENSIBLE) return false;

        try
        {
            // WAVEFORMATEXTENSIBLE：WAVEFORMATEX 在内存里恒为 18 字节。这里不能用 Marshal.SizeOf：
            // 它会按 4 字节对齐把结构体补到 20，偏移算成 26，读到的是垃圾 GUID，float 永远判 false，
            // 于是 32bit float 被当成 32bit int 截断，采到的是噪声、播出去的是静音。
            // 正确偏移 = 18 + wValidBitsPerSample(2) + dwChannelMask(4) = 24。
            const int subFormatOffset = 18 + 6;
            var subFormat = Marshal.PtrToStructure<Guid>(formatPtr + subFormatOffset);
            return subFormat == WasapiInterop.SUBFORMAT_IEEE_FLOAT;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 取下一个采集包。返回读到的字节数；0 表示当前没有缓存帧。
    /// silence=true 时内容是静音帧，调用方可以直接补零。
    /// </summary>
    public int CopyNextPacket(byte[] dst, out bool silence)
    {
        silence = false;
        if (_capture == null || !IsOpen) return 0;

        int hr = _capture.GetNextPacketSize(out int packetFrames);
        if (hr != 0 || packetFrames == 0) return 0;

        hr = _capture.GetBuffer(out IntPtr ptr, out int frames, out int flags, out _, out _);
        if (hr != 0 || frames == 0) return 0;

        try
        {
            silence = (flags & WasapiInterop.AUDCLNT_BUFFERFLAGS_SILENT) != 0;
            int bytes = frames * _format.nBlockAlign;
            if (bytes > dst.Length) bytes = dst.Length;
            if (bytes > 0) Marshal.Copy(ptr, dst, 0, bytes);
            return bytes;
        }
        finally
        {
            _capture.ReleaseBuffer(frames);
        }
    }

    private static void ReleaseCom<T>(ref T? comObject) where T : class
    {
        if (comObject != null && Marshal.IsComObject(comObject))
        {
            Marshal.ReleaseComObject(comObject);
        }

        comObject = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _client?.Stop(); } catch { /* 忽略 */ }
        ReleaseCom(ref _capture);
        ReleaseCom(ref _client);
        ReleaseCom(ref _device);
        ReleaseCom(ref _collectionObject);
        ReleaseCom(ref _enumeratorObject);

        if (_mixFormatPtr != IntPtr.Zero)
        {
            Marshal.FreeCoTaskMem(_mixFormatPtr);
            _mixFormatPtr = IntPtr.Zero;
        }

        IsOpen = false;
    }
}
