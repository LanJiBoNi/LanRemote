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
    private bool _disposed;

    private PcmResampler? _resampler;
    private readonly short[] _srcShort = new short[AudioFormat.SamplesPerFrame];
    private readonly short[] _mixShort = new short[8192];
    private readonly byte[] _mixBytes = new byte[32768];

    public bool IsOpen => _open;
    public int Channels => _format.nChannels;
    public int SampleRate => (int)_format.nSamplesPerSec;

    public bool Open(out string error)
    {
        error = string.Empty;
        object? enumeratorObject = null;
        object? collectionObject = null;
        WasapiInterop.IMMDevice? winnerDevice = null;
        WasapiInterop.IAudioClient? winnerClient = null;
        WasapiInterop.IAudioRenderClient? winnerRender = null;
        string lastError = "无活动渲染端点";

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
                WasapiInterop.EDataFlow.eRender, 0x1 /* DEVICE_STATE_ACTIVE */,
                out WasapiInterop.IMMDeviceCollection? collection);
            if (hr != 0 || collection == null)
            {
                error = $"枚举渲染端点失败（0x{hr:X8}）";
                return false;
            }

            collectionObject = collection;
            collection.GetCount(out int count);

            for (int i = 0; i < count; i++)
            {
                WasapiInterop.IMMDevice? device = null;
                WasapiInterop.IAudioClient? client = null;
                WasapiInterop.IAudioRenderClient? render = null;
                IntPtr mixPtr = IntPtr.Zero;

                try
                {
                    if (collection.Item(i, out device) != 0 || device == null) continue;

                    var iidClient = WasapiInterop.IID_IAudioClient;
                    hr = device.Activate(ref iidClient, 23, IntPtr.Zero, out object clientInstance);
                    if (hr != 0 || clientInstance is not WasapiInterop.IAudioClient activatedClient)
                    {
                        lastError = $"端点 {i} 激活失败（0x{hr:X8}）";
                        continue;
                    }

                    client = activatedClient;
                    hr = client.GetMixFormat(out mixPtr);
                    if (hr != 0 || mixPtr == IntPtr.Zero)
                    {
                        lastError = $"端点 {i} 混合格式不可用（mix=0x{hr:X8}）";
                        if (mixPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(mixPtr);
                        continue;
                    }

                    long bufferHns = 200 * 10_000;
                    var sessionGuid = Guid.Empty;
                    hr = client.Initialize(WasapiInterop.AUDCLNT_SHAREMODE_SHARED, 0, bufferHns, 0,
                        mixPtr, ref sessionGuid);
                    if (hr != 0)
                    {
                        lastError = $"端点 {i} 初始化失败（0x{hr:X8}）";
                        Marshal.FreeCoTaskMem(mixPtr);
                        continue;
                    }

                    var iidRender = WasapiInterop.IID_IAudioRenderClient;
                    hr = client.GetService(ref iidRender, out object renderInstance);
                    if (hr != 0 || renderInstance is not WasapiInterop.IAudioRenderClient activatedRender)
                    {
                        lastError = $"端点 {i} 渲染服务失败（0x{hr:X8}）";
                        continue;
                    }

                    render = activatedRender;
                    hr = client.Start();
                    if (hr != 0)
                    {
                        lastError = $"端点 {i} 启动播放失败（0x{hr:X8}）";
                        continue;
                    }

                    winnerDevice = device;
                    winnerClient = client;
                    winnerRender = render;
                    _mixFormatPtr = mixPtr;
                    _format = Marshal.PtrToStructure<WasapiInterop.WAVEFORMATEX>(mixPtr);
                    _isFloat = DetectFloat(mixPtr, _format.wFormatTag);
                    break;
                }
                catch (Exception ex)
                {
                    lastError = $"端点 {i} 异常：{ex.Message}";
                    Release(ref render);
                    Release(ref client);
                    Release(ref device);
                    if (mixPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(mixPtr);
                }
            }

            if (winnerClient == null)
            {
                error = lastError;
                return false;
            }

            _resampler = new PcmResampler(AudioFormat.SampleRate, AudioFormat.Channels, SampleRate);
            _enumeratorObject = enumeratorObject;
            _collectionObject = collectionObject;
            _device = winnerDevice;
            _client = winnerClient;
            _render = winnerRender;
            _open = true;
            return true;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            Release(ref winnerRender);
            Release(ref winnerClient);
            Release(ref winnerDevice);
            if (collectionObject != null && Marshal.IsComObject(collectionObject))
            {
                Marshal.ReleaseComObject(collectionObject);
            }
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
            int subFormatOffset = Marshal.SizeOf<WasapiInterop.WAVEFORMATEX>() + 6;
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

        int hr = _render.GetBuffer(stereoFrames, out IntPtr ptr);
        if (hr != 0) return;

        try
        {
            Marshal.Copy(_mixBytes, 0, ptr, frameBytes * stereoFrames);
            _render.ReleaseBuffer(stereoFrames, 0);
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
