using System.Runtime.InteropServices;
using LanRemote.Shared;
using LanRemote.Shared.Audio;

namespace LanRemote.Client.Audio;

/// <summary>
/// WASAPI shared 模式渲染默认播放设备。输入固定 48kHz/16bit/2ch PCM，
/// 设备混合格式不同时由 <see cref="PcmResampler"/> 重采样并映射声道/位深。
/// </summary>
public sealed class RenderPlayback : IDisposable
{
    private object? _enumeratorObject;
    private object? _collectionObject;
    private WasapiInterop.IMMDevice? _device;
    private WasapiInterop.IAudioClient? _client;
    private WasapiInterop.IAudioRenderClient? _render;
    private IntPtr _mixFormatPtr;
    private WasapiInterop.WAVEFORMATEX _format;
    private bool _isFloat;
    private bool _open;
    private int _bufferFrames;
    private bool _disposed;

    private PcmResampler? _resampler;
    private readonly short[] _srcShort = new short[AudioFormat.SamplesPerFrame];
    private readonly short[] _mixShort = new short[8192];
    private readonly byte[] _mixBytes = new byte[32768];

    /// <summary>一阶高通状态（左右声道各一套），用于去掉直流/次声。</summary>
    private float _hpX1, _hpY1, _hpX2, _hpY2;

    /// <summary>被控端端点音效造成的频响倾斜补偿（见 <see cref="ToneEq"/>）。</summary>
    private ToneEq? _toneEq;

    /// <summary>一阶高通（约 20Hz）：y[n] = a·(y[n-1] + x[n] - x[n-1])。</summary>
    private static short HighPass(ref float x1, ref float y1, short sample)
    {
        const float a = 0.9973f;
        float x = sample;
        float y = a * (y1 + x - x1);
        x1 = x;
        y1 = y;
        if (y > short.MaxValue) return short.MaxValue;
        if (y < short.MinValue) return short.MinValue;
        return (short)y;
    }

    public bool IsOpen => _open;
    public int Channels => _format.nChannels;
    public int SampleRate => (int)_format.nSamplesPerSec;

    /// <summary>设备混合格式的位深与是否 float：用于确认写缓冲的转换路径没走错。</summary>
    public int BitsPerSample => _format.wBitsPerSample;
    public bool IsFloatFormat => _isFloat;

    /// <summary>实际打开的端点名（日志与排查用）。</summary>
    public string DeviceName { get; private set; } = string.Empty;

    /// <summary>实际打开的端点 ID，用于检测用户中途切换默认播放设备。</summary>
    public string DeviceId { get; private set; } = string.Empty;

    /// <summary>
    /// 设备缓冲里还压着多少毫秒。0 = 一放完就空（任何挂起都会断流）；
    /// -1 = 读不到（设备未开或查询失败），调用方按"不知道"处理，不要预充。
    /// </summary>
    public int QueuedMs
    {
        get
        {
            if (!_open || _client == null) return -1;
            if (_client.GetCurrentPadding(out int padding) != 0) return -1;
            int rate = (int)_format.nSamplesPerSec;
            if (rate <= 0) return -1;
            return (int)((long)padding * 1000 / rate);
        }
    }

    /// <summary>
    /// 打开默认播放设备。必须先取默认端点：多声卡机器上"枚举第一个"往往是
    /// 麦克风耳机口 / HDMI / 虚拟声卡，声音播进去用户一点也听不到。
    /// </summary>
    public bool Open(out string error)
    {
        error = string.Empty;
        string lastError = "无活动渲染端点";

        try
        {
            var type = Type.GetTypeFromCLSID(WasapiInterop.CLSID_MMDeviceEnumerator);
            if (type == null)
            {
                error = "系统未注册 MMDeviceEnumerator";
                return false;
            }

            object? enumeratorObject = Activator.CreateInstance(type);
            if (enumeratorObject is not WasapiInterop.IMMDeviceEnumerator enumerator)
            {
                error = "MMDeviceEnumerator 类型不匹配";
                return false;
            }

            // 1) 默认播放设备优先：多媒体角色（浏览器/播放器/游戏）→ 控制台角色（旧接口/系统音效）
            foreach (var role in new[] { WasapiInterop.ERole.eMultimedia, WasapiInterop.ERole.eConsole })
            {
                WasapiInterop.IMMDevice? device = null;
                try
                {
                    if (enumerator.GetDefaultAudioEndpoint(WasapiInterop.EDataFlow.eRender, role, out device) != 0
                        || device == null)
                    {
                        continue;
                    }

                    if (TryBind(device))
                    {
                        _enumeratorObject = enumeratorObject;
                        Finish(device);
                        return true;
                    }

                    lastError = $"默认设备（{role}）不可用";
                    Release(ref device);
                }
                catch (Exception ex)
                {
                    lastError = $"默认设备（{role}）异常：{ex.Message}";
                    Release(ref device);
                }
            }

            // 2) 兜底：枚举所有活动端点
            int hr = enumerator.EnumAudioEndpoints(
                WasapiInterop.EDataFlow.eRender, 0x1 /* DEVICE_STATE_ACTIVE */,
                out WasapiInterop.IMMDeviceCollection? collection);
            if (hr != 0 || collection == null)
            {
                error = $"{lastError}；枚举渲染端点失败（0x{hr:X8}）";
                return false;
            }

            try
            {
                collection.GetCount(out int count);
                for (int i = 0; i < count; i++)
                {
                    WasapiInterop.IMMDevice? device = null;
                    try
                    {
                        if (collection.Item(i, out device) != 0 || device == null) continue;
                        if (TryBind(device))
                        {
                            _enumeratorObject = enumeratorObject;
                            _collectionObject = collection;
                            Finish(device);
                            return true;
                        }

                        lastError = $"端点 {i} 不可用";
                        Release(ref device);
                    }
                    catch (Exception ex)
                    {
                        lastError = $"端点 {i} 异常：{ex.Message}";
                        Release(ref device);
                    }
                }
            }
            finally
            {
                if (_collectionObject == null && Marshal.IsComObject(collection))
                {
                    Marshal.ReleaseComObject(collection);
                }
            }

            error = lastError;
            if (enumeratorObject != null && Marshal.IsComObject(enumeratorObject))
            {
                Marshal.ReleaseComObject(enumeratorObject);
            }

            return false;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    private void Finish(WasapiInterop.IMMDevice device)
    {
        DeviceName = WasapiInterop.FriendlyName(device) ?? "未知设备";
        DeviceId = WasapiInterop.DeviceId(device) ?? string.Empty;
        _device = device;
        _open = true;

        // 音色补偿按设备混合采样率建系数；重开设备（换默认端点）时会重建，状态不串。
        _toneEq = ToneEq.Enabled && !ToneEq.SourceIsClean ? new ToneEq(SampleRate) : null;
        _hpX1 = _hpY1 = _hpX2 = _hpY2 = 0;   // 换端点后旧滤波状态没意义，清零避免爆音
    }

    /// <summary>把一个端点初始化成可用的共享模式渲染客户端；失败时自行释放，不污染字段。</summary>
    private bool TryBind(WasapiInterop.IMMDevice device)
    {
        WasapiInterop.IAudioClient? client = null;
        WasapiInterop.IAudioRenderClient? render = null;
        IntPtr mixPtr = IntPtr.Zero;
        bool ok = false;

        try
        {
            var iidClient = WasapiInterop.IID_IAudioClient;
            if (device.Activate(ref iidClient, 23, IntPtr.Zero, out object clientInstance) != 0
                || clientInstance is not WasapiInterop.IAudioClient activatedClient)
            {
                return false;
            }

            client = activatedClient;

            if (client.GetMixFormat(out mixPtr) != 0 || mixPtr == IntPtr.Zero) return false;

            long bufferHns = 200 * 10_000;
            var sessionGuid = Guid.Empty;
            if (client.Initialize(WasapiInterop.AUDCLNT_SHAREMODE_SHARED, 0, bufferHns, 0,
                    mixPtr, ref sessionGuid) != 0)
            {
                return false;
            }

            var iidRender = WasapiInterop.IID_IAudioRenderClient;
            if (client.GetService(ref iidRender, out object renderInstance) != 0
                || renderInstance is not WasapiInterop.IAudioRenderClient activatedRender)
            {
                return false;
            }

            render = activatedRender;

            if (client.Start() != 0) return false;

            if (client.GetBufferSize(out int bufferFrames) == 0) _bufferFrames = bufferFrames;

            _client = client;
            _render = render;
            _mixFormatPtr = mixPtr;
            _format = Marshal.PtrToStructure<WasapiInterop.WAVEFORMATEX>(mixPtr);
            _isFloat = DetectFloat(mixPtr, _format.wFormatTag);
            _resampler = new PcmResampler(AudioFormat.SampleRate, AudioFormat.Channels, (int)_format.nSamplesPerSec);
            ok = true;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (!ok)
            {
                Release(ref render);
                Release(ref client);
                if (mixPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(mixPtr);
            }
        }
    }

    /// <summary>用户中途把默认播放设备换掉时返回 true，交由调用方重开。</summary>
    public bool DefaultDeviceChanged()
    {
        if (!_open || string.IsNullOrEmpty(DeviceId)
            || _enumeratorObject is not WasapiInterop.IMMDeviceEnumerator enumerator)
        {
            return false;
        }

        WasapiInterop.IMMDevice? device = null;
        try
        {
            if (enumerator.GetDefaultAudioEndpoint(WasapiInterop.EDataFlow.eRender,
                    WasapiInterop.ERole.eMultimedia, out device) != 0 || device == null)
            {
                return false;
            }

            string? id = WasapiInterop.DeviceId(device);
            return id != null && !string.Equals(id, DeviceId, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
        finally
        {
            Release(ref device);
        }
    }

    private static bool DetectFloat(IntPtr formatPtr, ushort tag)
    {
        if (tag == WasapiInterop.WAVE_FORMAT_IEEE_FLOAT) return true;
        if (tag != WasapiInterop.WAVE_FORMAT_EXTENSIBLE) return false;

        try
        {
            // WAVEFORMATEX 在内存里恒为 18 字节，不能用 Marshal.SizeOf（会补到 20，偏移算成 26，
            // 读到垃圾 GUID，float 判 false，于是把 int 当 float 写进设备缓冲 → 出去的是静音）。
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

    /// <summary>喂一帧 48kHz/16bit/2ch PCM。格式不符或设备未开时静默忽略。</summary>
    public void FeedFrame(ReadOnlySpan<byte> pcm)
    {
        if (!_open || _resampler == null || _render == null) return;
        if (pcm.Length < AudioFormat.BytesPerFrame) return;

        for (int i = 0; i < AudioFormat.SamplesPerFrame; i++)
        {
            _srcShort[i] = BitConverter.ToInt16(pcm.Slice(i * 2, 2));
        }

        int mixShorts = _resampler.Process(_srcShort, _mixShort);
        int stereoFrames = mixShorts / AudioFormat.Channels;
        if (stereoFrames == 0) return;

        int ch = _format.nChannels;
        int bytesPerSample = _format.wBitsPerSample / 8;
        if (ch < 1) ch = 1;
        if (bytesPerSample is not (2 or 4)) return;

        int frameBytes = ch * bytesPerSample;
        if (frameBytes * stereoFrames > _mixBytes.Length) stereoFrames = _mixBytes.Length / frameBytes;
        if (stereoFrames == 0) return;

        for (int f = 0; f < stereoFrames; f++)
        {
            short l = _mixShort[f * 2];
            short r = _mixShort[f * 2 + 1];

            // 远程音频里常带次声/直流（游戏低频、采集端点音量后的偏移）。这类能量占满峰值余量，
            // 但人耳几乎听不到，主观上就是"闷"、还容易让功放/耳机发出嗡嗡声，先做一级 20Hz 高通。
            l = HighPass(ref _hpX1, ref _hpY1, l);
            r = HighPass(ref _hpX2, ref _hpY2, r);

            // 再补一级音色补偿：被控端端点音效把中频压掉约 8dB，不补回来永远是"闷"的。
            _toneEq?.Process(ref l, ref r);

            for (int c = 0; c < ch; c++)
            {
                short s = ch == 1 ? (short)((l + r) / 2) : c == 0 ? l : r;
                int off = (f * ch + c) * bytesPerSample;
                switch (bytesPerSample)
                {
                    case 2:
                        BitConverter.TryWriteBytes(_mixBytes.AsSpan(off, 2), s);
                        break;
                    case 4 when _isFloat:
                        BitConverter.TryWriteBytes(_mixBytes.AsSpan(off, 4), s / 32768f);
                        break;
                    default:
                        BitConverter.TryWriteBytes(_mixBytes.AsSpan(off, 4), s << 16);
                        break;
                }
            }
        }

        int frames = stereoFrames;

        // 设备缓冲剩余空间不足时按"能写多少写多少"处理：直接要整帧会被拒（GetBuffer 返回非 0），
        // 那一帧就整段丢掉，听感就是周期性爆音。
        if (_client != null && _bufferFrames > 0 && _client.GetCurrentPadding(out int padding) == 0)
        {
            int available = _bufferFrames - padding;
            if (available <= 0) return;
            if (frames > available) frames = available;
        }

        int hr = _render.GetBuffer(frames, out IntPtr ptr);
        if (hr != 0) return;

        try
        {
            Marshal.Copy(_mixBytes, 0, ptr, frameBytes * frames);
            _render.ReleaseBuffer(frames, 0);
        }
        catch
        {
            // 渲染路径上的偶发异常不能把播放线程打死
        }
    }

    private static void Release<T>(ref T? comObject) where T : class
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
        Release(ref _render);
        Release(ref _client);
        Release(ref _device);
        Release(ref _collectionObject);
        Release(ref _enumeratorObject);

        if (_mixFormatPtr != IntPtr.Zero)
        {
            Marshal.FreeCoTaskMem(_mixFormatPtr);
            _mixFormatPtr = IntPtr.Zero;
        }

        _open = false;
    }
}
