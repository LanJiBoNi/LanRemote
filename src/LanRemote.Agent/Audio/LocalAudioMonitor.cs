using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using LanRemote.Shared;

namespace LanRemote.Agent.Audio;

/// <summary>
/// 被控端本地回放（"本机也要出声"）。
///
/// 背景：为了让"被控端端点静音也能把声音送到控制端"，默认输出被切到了虚拟音频设备，
/// 于是被控端本机静音了。用户要求本机照常发声——所以把采集到的同一份 PCM 再渲染回
/// <b>切换前的物理端点</b>（按设备 id 精确打开，不依赖"当前默认设备"是谁）。
///
/// 静音语义保持一致：
/// - 被控端端点被静音 / 音量归 0 → 往该端点写也没有声音（Windows 在端点末端衰减）；
/// - 控制端按静音（AudioStreamer.SetMuted）→ 采集循环直接不入队，本地也跟着停。
///
/// 只在与虚拟路由同时启用时才开：否则采集源就是物理端点，回放回去会形成自激回声。
/// 环境变量 LANREMOTE_AUDIO_MONITOR=0 可关掉本地回放。
/// </summary>
internal sealed class LocalAudioMonitor : IDisposable
{
    private const int SampleRate = AudioFormat.SampleRate;
    private const int Channels = AudioFormat.Channels;
    private const int BlockAlign = Channels * 2;             // 16bit
    private const int BytesPerSecond = SampleRate * BlockAlign;

    /// <summary>待播放缓冲上限 ~200ms：再多就是本机设备和采集节奏对不上，丢最旧。</summary>
    private const int MaxQueuedBytes = BytesPerSecond / 5;

    private readonly ConcurrentQueue<byte[]> _queue = new();
    private int _queuedBytes;
    private Thread? _thread;
    private volatile bool _running;
    private object? _clientObject;
    private object? _renderObject;

    public static bool Enabled =>
        !string.Equals(Environment.GetEnvironmentVariable("LANREMOTE_AUDIO_MONITOR"), "0",
            StringComparison.Ordinal);

    public bool IsOpen { get; private set; }

    public bool Open(string deviceId, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrEmpty(deviceId))
        {
            error = "没有可用的物理端点 id";
            return false;
        }

        try
        {
            var enumType = Type.GetTypeFromCLSID(WasapiInterop.CLSID_MMDeviceEnumerator);
            if (enumType == null)
            {
                error = "系统未注册 MMDeviceEnumerator";
                return false;
            }

            var enumObject = Activator.CreateInstance(enumType)!;
            var enumerator = (WasapiInterop.IMMDeviceEnumerator)enumObject;

            WasapiInterop.IMMDevice? device = null;
            try
            {
                int hr = enumerator.GetDevice(deviceId, out device);
                if (hr != 0 || device == null)
                {
                    error = $"按 id 打开输出端点失败（0x{hr:X8}）";
                    return false;
                }

                var iid = WasapiInterop.IID_IAudioClient;
                if (device.Activate(ref iid, 23 /* CLSCTX_ALL */, IntPtr.Zero, out object clientObj) != 0
                    || clientObj is not WasapiInterop.IAudioClient client)
                {
                    error = "激活 IAudioClient 失败";
                    return false;
                }

                _clientObject = clientObj;

                // 共享模式 + 自动转换：我们固定 48k/2ch/16bit，系统负责对到混音格式。
                var wf = new WasapiInterop.WAVEFORMATEX
                {
                    wFormatTag = WasapiInterop.WAVE_FORMAT_PCM,
                    nChannels = Channels,
                    nSamplesPerSec = SampleRate,
                    wBitsPerSample = 16,
                    nBlockAlign = BlockAlign,
                    nAvgBytesPerSec = BytesPerSecond,
                    cbSize = 0,
                };

                IntPtr pFormat = Marshal.AllocHGlobal(Marshal.SizeOf<WasapiInterop.WAVEFORMATEX>());
                try
                {
                    Marshal.StructureToPtr(wf, pFormat, false);
                    var session = Guid.Empty;
                    int initHr = client.Initialize(
                        WasapiInterop.AUDCLNT_SHAREMODE_SHARED,
                        WasapiInterop.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM
                        | WasapiInterop.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY,
                        1_000_000 /* 100ms */, 0, pFormat, ref session);
                    if (initHr != 0)
                    {
                        error = $"渲染流初始化失败（0x{initHr:X8}）";
                        return false;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(pFormat);
                }

                var renderIid = WasapiInterop.IID_IAudioRenderClient;
                if (client.GetService(ref renderIid, out object renderObj) != 0
                    || renderObj is not WasapiInterop.IAudioRenderClient)
                {
                    error = "取 IAudioRenderClient 失败";
                    return false;
                }

                _renderObject = renderObj;
                if (client.GetBufferSize(out _bufferFrames) != 0 || _bufferFrames <= 0)
                {
                    error = "读渲染缓冲大小失败";
                    return false;
                }

                // 先塞 40ms 静音垫底：不先预填，Start 后第一块会因为欠载发出"哒"一声。
                FillSilence(Math.Min(_bufferFrames, BytesPerSecond * 40 / 1000 / BlockAlign));

                int startHr = client.Start();
                if (startHr != 0)
                {
                    error = $"渲染流启动失败（0x{startHr:X8}）";
                    return false;
                }

                IsOpen = true;
                _running = true;
                _thread = new Thread(RenderLoop) { IsBackground = true, Name = "audio-local-monitor" };
                _thread.Start();
                return true;
            }
            finally
            {
                if (device != null && Marshal.IsComObject(device)) Marshal.ReleaseComObject(device);
                if (Marshal.IsComObject(enumObject)) Marshal.ReleaseComObject(enumObject);
            }
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    private int _bufferFrames;

    /// <summary>采集循环把成帧后的 PCM 也交一份过来（20ms 一块）。</summary>
    public void Enqueue(byte[] pcm)
    {
        if (!IsOpen || pcm.Length == 0) return;
        _queue.Enqueue(pcm);
        int total = Interlocked.Add(ref _queuedBytes, pcm.Length);
        while (total > MaxQueuedBytes && _queue.TryDequeue(out var stale))
        {
            total = Interlocked.Add(ref _queuedBytes, -stale.Length);
        }
    }

    private void RenderLoop()
    {
        var client = (WasapiInterop.IAudioClient)_clientObject!;
        var render = (WasapiInterop.IAudioRenderClient)_renderObject!;
        var pending = new List<byte>(BytesPerSecond / 10);

        while (_running)
        {
            if (client.GetCurrentPadding(out int padding) != 0)
            {
                Thread.Sleep(10);
                continue;
            }

            int free = _bufferFrames - padding;
            if (free <= 0)
            {
                Thread.Sleep(3);
                continue;
            }

            // 把队列里的块拼到本次可写的帧数上
            pending.Clear();
            int need = free * BlockAlign;
            while (pending.Count < need && _queue.TryDequeue(out var block))
            {
                Interlocked.Add(ref _queuedBytes, -block.Length);
                pending.AddRange(block);
            }

            if (pending.Count == 0)
            {
                Thread.Sleep(3);
                continue;
            }

            int frames = Math.Min(free, pending.Count / BlockAlign);
            if (frames <= 0)
            {
                Thread.Sleep(3);
                continue;
            }

            if (render.GetBuffer(frames, out IntPtr dst) != 0 || dst == IntPtr.Zero)
            {
                Thread.Sleep(5);
                continue;
            }

            Marshal.Copy(pending.ToArray(), 0, dst, frames * BlockAlign);
            render.ReleaseBuffer(frames, 0);

            // 本次没用完的余量还回队首，别丢——丢了就是周期性咔哒
            int leftover = pending.Count - frames * BlockAlign;
            if (leftover > 0)
            {
                var rest = new byte[leftover];
                pending.CopyTo(frames * BlockAlign, rest, 0, leftover);
                _queue.Enqueue(rest);
                Interlocked.Add(ref _queuedBytes, leftover);
            }
        }

        try { client.Stop(); } catch { /* 退出路径 */ }
    }

    private void FillSilence(int frames)
    {
        try
        {
            if (_renderObject is not WasapiInterop.IAudioRenderClient render) return;
            if (render.GetBuffer(frames, out IntPtr dst) != 0 || dst == IntPtr.Zero) return;
            unsafe
            {
                new Span<byte>((void*)dst, frames * BlockAlign).Clear();
            }
            render.ReleaseBuffer(frames, 0);
        }
        catch
        {
            // 预填失败只是可能有一下轻微咔哒，不影响可用性
        }
    }

    public void Dispose()
    {
        _running = false;
        TryJoin(_thread);
        _thread = null;
        _queue.Clear();
        _queuedBytes = 0;

        try
        {
            if (_clientObject is WasapiInterop.IAudioClient client) client.Stop();
        }
        catch
        {
            // 忽略
        }

        try
        {
            if (_renderObject != null && Marshal.IsComObject(_renderObject)) Marshal.ReleaseComObject(_renderObject);
            if (_clientObject != null && Marshal.IsComObject(_clientObject)) Marshal.ReleaseComObject(_clientObject);
        }
        catch
        {
            // 忽略
        }
        finally
        {
            _renderObject = null;
            _clientObject = null;
            IsOpen = false;
        }
    }

    private static void TryJoin(Thread? thread)
    {
        try { thread?.Join(500); } catch { /* 忽略 */ }
    }
}